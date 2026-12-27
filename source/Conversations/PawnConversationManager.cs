using RimWorld;
using SimpleJSON;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Verse;

namespace EchoColony.Conversations
{
    /// <summary>
    /// Orchestrates AI-generated pawn conversations:
    ///   1. Validates the pawn pair (cooldown, settings, distance).
    ///   2. Builds the prompt via PawnConversationPromptBuilder.
    ///   3. Calls the AI via GeminiAPI (same backend as colonist chat).
    ///   4. Parses the JSON response into lines.
    ///   5. Hands lines to BubbleSequencer for timed display.
    ///   6. Writes a memory note back to ColonistMemoryManager.
    /// </summary>
    public static class PawnConversationManager
    {
        // Max distance for two pawns to "converse" (tiles)
        private const float MaxConversationDistance = 20f;

        // Pairs currently being processed — prevents double-fire when cooldown = 0
        // Key: sorted "ThingID|ThingID" same as CooldownTracker
        private static readonly HashSet<string> _inProgress = new HashSet<string>();

        private static string PairKey(Pawn a, Pawn b)
        {
            string idA = a.ThingID, idB = b.ThingID;
            return string.CompareOrdinal(idA, idB) <= 0 ? idA + "|" + idB : idB + "|" + idA;
        }

        private struct PendingConversation
        {
            public Pawn Initiator;
            public Pawn Recipient;
            public InteractionDef InteractionDef;
            public bool IsImportant;
            public string PairKey;
        }

        private static readonly Queue<PendingConversation> _pendingQueue = new Queue<PendingConversation>();
        private static readonly HashSet<string> _queuedPairKeys = new HashSet<string>();
        private static bool _dispatchLoopRunning = false;
        private static float _nextAllowedSendTime = 0f;

        private const int MaxConcurrentRequests = 3;
        private const float MinSendSpacingSeconds = 2.0f; // Delay escalonado entre llamadas HTTP
        private const int MaxQueueSize = 15;              // Tope de seguridad ante avalanchas de eventos

        public static void OnGameLoaded()
        {
            _pendingQueue.Clear();
            _queuedPairKeys.Clear();
            _inProgress.Clear();
            _dispatchLoopRunning = false;
            _nextAllowedSendTime = 0f;
        }

        private static bool CanStartNewRequestNow()
        {
            return _inProgress.Count < MaxConcurrentRequests &&
                   Time.realtimeSinceStartup >= _nextAllowedSendTime;
        }

        // ── Entry point ───────────────────────────────────────────────────────────

        public static void TryStartConversation(Pawn initiator, Pawn recipient, InteractionDef interactionDef)
        {
            // ── Guards ────────────────────────────────────────────────────────────
            if (!IsConversationEnabled()) return;
            if (initiator == null || recipient == null) return;
            if (!initiator.RaceProps.Humanlike) return;          // Only humanlike initiators for now
            if (initiator.Dead || recipient.Dead) return;
            if (!initiator.Spawned || !recipient.Spawned) return;
            if (initiator.Map != recipient.Map) return;
            if (initiator.Position.DistanceTo(recipient.Position) > MaxConversationDistance) return;

            var settings = MyMod.Settings;
            bool isImportant = interactionDef != null &&
                               settings.importantInteractionDefNames != null &&
                               settings.importantInteractionDefNames.Contains(interactionDef.defName);

            // ── Filtro de modo de envío ───────────────────────────────────────────
            if (settings.spontaneousInteractionMode == SpontaneousInteractionMode.ImportantOnly)
            {
                // Solo enviar las marcadas como importantes
                if (!isImportant) return;
                // Las importantes se envían siempre (saltamos CanConverse)
            }
            else
            {
                // Comportamiento actual: seguir todas las reglas de cooldown
                if (!isImportant && !ConversationCooldownTracker.CanConverse(initiator, recipient)) return;
            }

            // Per-pawn eligibility (guests, prisoners, slaves filters)
            if (!settings.IsPawnEligibleForConversation(initiator)) return;
            if (!settings.IsPawnEligibleForConversation(recipient)) return;

            // ── Guard: skip if this pair already has a conversation in flight ─────
            string pairKey = PairKey(initiator, recipient);
            bool pairInFlight = _inProgress.Contains(pairKey);

            MyMod.LogDebug($"Conv filter mode={settings.spontaneousInteractionMode}, def={interactionDef?.defName ?? "null"}, important={isImportant}, pair={pairKey}");

            // ── Reglas de simultaneidad y envío escalonado ────────────────────────
            if (!settings.conversationAllowSimultaneous && pairInFlight)
            {
                // Si simultáneo está desactivado y la pareja ya está en curso:
                // - Irrelevante -> ignorar
                if (!isImportant) {
                    MyMod.LogDebug($"Skipped conv (ImportantOnly={settings.spontaneousInteractionMode == SpontaneousInteractionMode.ImportantOnly}, pairInFlight={pairInFlight}, important={isImportant}) pair={pairKey}");
                    return; }

                // - Importante -> encolar para cuando termine la actual
                EnqueuePending(initiator, recipient, interactionDef, true, pairKey);
                MyMod.LogDebug($"Enqueued important conversation for pair {pairKey} (already in progress)");
                return;
            }

            if (!CanStartNewRequestNow())
            {
                EnqueuePending(initiator, recipient, interactionDef, isImportant, pairKey);
                MyMod.LogDebug($"Enqueued conversation for pair {pairKey} (max concurrent or spacing)");
                return;
            }

            StartConversationNow(initiator, recipient, interactionDef, pairKey);
        }

        // ── Coroutine ─────────────────────────────────────────────────────────────
        private static void EnqueuePending(Pawn initiator, Pawn recipient, InteractionDef interactionDef, bool isImportant, string pairKey)
        {
            if (_queuedPairKeys.Contains(pairKey) && !isImportant) return;
            if (_pendingQueue.Count >= MaxQueueSize && !isImportant) return;

            _queuedPairKeys.Add(pairKey);
            _pendingQueue.Enqueue(new PendingConversation
            {
                Initiator = initiator,
                Recipient = recipient,
                InteractionDef = interactionDef,
                IsImportant = isImportant,
                PairKey = pairKey
            });

            MyMod.LogDebug($"Queued conv pair={pairKey}, important={isImportant}, queueSize={_pendingQueue.Count}, inFlight={_inProgress.Count}");

            EnsureDispatchLoop();
        }

        private static void EnsureDispatchLoop()
        {
            if (_dispatchLoopRunning) return;
            var host = MyStoryModComponent.Instance;
            if (host == null) return;
            host.StartCoroutine(DispatchQueueCoroutine());
        }

        private static System.Collections.IEnumerator DispatchQueueCoroutine()
        {
            _dispatchLoopRunning = true;
            try
            {
                while (_pendingQueue.Count > 0)
                {
                    // Esperar si ya hay 3 en vuelo o si no ha pasado el micro-escalonado
                    while (!CanStartNewRequestNow())
                    {
                        yield return new UnityEngine.WaitForSecondsRealtime(0.25f);
                    }

                    if (_pendingQueue.Count == 0) break;

                    var item = _pendingQueue.Dequeue();
                    _queuedPairKeys.Remove(item.PairKey);

                    // Revalidar que siguen vivos y en el mapa
                    if (item.Initiator == null || item.Recipient == null ||
                        item.Initiator.Dead || item.Recipient.Dead ||
                        !item.Initiator.Spawned || !item.Recipient.Spawned)
                    {
                        continue;
                    }

                    // Si simultáneo está desactivado y la pareja sigue en curso:
                    if (!MyMod.Settings.conversationAllowSimultaneous && _inProgress.Contains(item.PairKey))
                    {
                        if (item.IsImportant)
                        {
                            _queuedPairKeys.Add(item.PairKey);
                            _pendingQueue.Enqueue(item);
                            MyMod.LogDebug($"Re-queued busy important conv pair={item.PairKey}, queueSize={_pendingQueue.Count}");
                            yield return new UnityEngine.WaitForSecondsRealtime(0.5f);
                        }
                        continue;
                    }

                    StartConversationNow(item.Initiator, item.Recipient, item.InteractionDef, item.PairKey);
                    yield return new UnityEngine.WaitForSecondsRealtime(MinSendSpacingSeconds);
                }
            }
            finally
            {
                _dispatchLoopRunning = false;
            }
        }

        private static void StartConversationNow(Pawn initiator, Pawn recipient, InteractionDef interactionDef, string pairKey)
        {
            _inProgress.Add(pairKey);
            _nextAllowedSendTime = Time.realtimeSinceStartup + MinSendSpacingSeconds;

            ConversationCooldownTracker.RecordConversation(initiator, recipient);
            MyStoryModComponent.Instance?.StartCoroutine(
                GenerateConversationCoroutine(initiator, recipient, interactionDef));
            MyMod.LogDebug($"Dispatching conv pair={pairKey}, def={interactionDef?.defName ?? "null"}, inFlight={_inProgress.Count}/{MaxConcurrentRequests}");
        }

        private static IEnumerator GenerateConversationCoroutine(
            Pawn initiator, Pawn recipient, InteractionDef interactionDef)
        {
            string pairKey = PairKey(initiator, recipient);
            try
            {
            int linesPerPawn = GetLinesPerPawn();

            // Build prompt
            var promptResult = PawnConversationPromptBuilder.Build(initiator, recipient, interactionDef, linesPerPawn);
            if (!promptResult.HasValue) yield break;

            ConversationPromptResult promptData = promptResult.Value;
            string fullPrompt = $"{promptData.SystemPrompt}\n\n{promptData.UserPrompt}";

            // Call AI — dispatch to the active backend (mirrors ColonistChatWindow pattern)
            string aiResponse = null;

            // Formatear participantes limpiando caracteres no válidos para archivos
            string safeInitiator = GeminiAPI.CleanNameForFileName(initiator?.LabelShort);
            string safeRecipient = GeminiAPI.CleanNameForFileName(recipient?.LabelShort);
            string debugParticipants = $"{safeInitiator}_{safeRecipient}";

            yield return SendConversationRequest(fullPrompt, r => aiResponse = r, debugParticipants);

            if (string.IsNullOrWhiteSpace(aiResponse) || aiResponse.StartsWith("⚠") || aiResponse.StartsWith("❌"))
            {
                Log.Warning($"[EchoColony] Conversation AI error for {initiator.LabelShort}↔{recipient.LabelShort}: {aiResponse}");
                yield break;
            }

            // Parse JSON lines
            var lines = ParseConversationLines(aiResponse, initiator, recipient);
            if (lines == null || lines.Count == 0)
            {
                Log.Warning($"[EchoColony] Conversation: could not parse AI response.");
                yield break;
            }

            // Deliver to BubbleSequencer
            var sequencer = initiator.Map?.GetComponent<BubbleSequencerComponent>()?.Sequencer;
            if (sequencer == null)
            {
                Log.Warning("[EchoColony] Conversation: BubbleSequencerComponent not found on map.");
                yield break;
            }

            float delay = GetBubbleDelay();
            sequencer.Enqueue(lines, delay);

            // Feed into chat log overlay (separator first, then lines)
            ConversationChatLogFeeder.PushSeparator();
            foreach (var (speaker, text) in lines)
                ConversationChatLogFeeder.PushLine(speaker, text);

            bool isImportant = interactionDef != null &&
                    MyMod.Settings.importantInteractionDefNames != null &&
                    MyMod.Settings.importantInteractionDefNames.Contains(interactionDef.defName);

            WriteConversationMemory(initiator, recipient, lines, isImportant, interactionDef);
            } // end try
            finally { _inProgress.Remove(pairKey); }
        }

        // ── Response parsing ──────────────────────────────────────────────────────

        /// <summary>
        /// Parses the AI JSON response into (speaker, text) pairs.
        /// Handles both clean JSON and JSON embedded in prose.
        /// </summary>
        private static List<(Pawn speaker, string text)> ParseConversationLines(
            string response, Pawn initiator, Pawn recipient)
        {
            // Strip possible markdown fences
            string clean = response.Trim();
            if (clean.StartsWith("```"))
            {
                int first = clean.IndexOf('\n');
                int last  = clean.LastIndexOf("```");
                if (first >= 0 && last > first)
                    clean = clean.Substring(first + 1, last - first - 1).Trim();
                else if (first >= 0)
                    clean = clean.Substring(first + 1).Trim(); // unterminated fence
            }

            var lines = TryParseJsonLines(clean, initiator, recipient);

            // Fallback: some local models answer "Name: text" per line instead of JSON
            if (lines == null || lines.Count == 0)
                lines = ParsePlainTextLines(clean, initiator, recipient);

            if (lines == null || lines.Count == 0) return null;
            return FixSingleSpeaker(lines, initiator, recipient);
        }

        /// <summary>
        /// A conversation is between two pawns. If every line ended up with the same speaker
        /// (the model wrote one name for all of them, or a name could not be told apart), the
        /// pawn would look like it talks to itself: alternate them, starting with the initiator.
        /// </summary>
        private static List<(Pawn speaker, string text)> FixSingleSpeaker(
            List<(Pawn speaker, string text)> lines, Pawn initiator, Pawn recipient)
        {
            if (lines.Count < 2 || lines.Any(l => l.speaker != lines[0].speaker)) return lines;

            return lines
                .Select((l, i) => (i % 2 == 0 ? initiator : recipient, l.text))
                .ToList();
        }

        private static List<(Pawn speaker, string text)> TryParseJsonLines(
            string clean, Pawn initiator, Pawn recipient)
        {
            try
            {
                int arrayStart = clean.IndexOf('[');
                if (arrayStart < 0) return null;

                int arrayEnd = clean.LastIndexOf(']');
                string json = arrayEnd > arrayStart
                    ? clean.Substring(arrayStart, arrayEnd - arrayStart + 1)
                    : RepairTruncatedArray(clean.Substring(arrayStart));
                if (json == null) return null;

                // Trailing commas before a closing bracket/brace are a common local-model slip
                json = System.Text.RegularExpressions.Regex.Replace(json, @",\s*([\]}])", "$1");

                var parsed = JSON.Parse(json);
                if (parsed == null || parsed.AsArray == null) return null;

                var lines = new List<(Pawn, string)>();
                foreach (JSONNode node in parsed.AsArray)
                {
                    string speakerName = node["speaker"]?.Value?.Trim() ?? "";
                    string text        = node["text"]?.Value?.Trim()    ?? "";
                    if (string.IsNullOrWhiteSpace(text)) continue;

                    // Match speaker name to pawn (case-insensitive partial match)
                    Pawn speaker = MatchSpeaker(speakerName, initiator, recipient);
                    if (speaker == null) continue;

                    lines.Add((speaker, text));
                }

                return lines;
            }
            catch (Exception ex)
            {
                Log.Warning($"[EchoColony] Conversation JSON parse error, trying plain-text fallback: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Closes an array the model forgot to terminate: keeps everything up to the
        /// last complete object ("}") and appends "]".
        /// </summary>
        private static string RepairTruncatedArray(string partial)
        {
            int lastObjEnd = partial.LastIndexOf('}');
            if (lastObjEnd < 0) return null;
            return partial.Substring(0, lastObjEnd + 1) + "]";
        }

        private static List<(Pawn speaker, string text)> ParsePlainTextLines(
            string clean, Pawn initiator, Pawn recipient)
        {
            var lines = new List<(Pawn, string)>();
            foreach (string raw in clean.Split('\n'))
            {
                string line = raw.Trim().TrimStart('-', '*', '•').Trim();
                int colon = line.IndexOf(':');
                if (colon <= 0 || colon > 40) continue;

                string speakerName = line.Substring(0, colon).Trim().Trim('*', '"');
                string text        = line.Substring(colon + 1).Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(text)) continue;

                Pawn speaker = MatchSpeaker(speakerName, initiator, recipient);
                if (speaker == null) continue;

                lines.Add((speaker, text));
            }
            return lines;
        }

        private static Pawn MatchSpeaker(string name, Pawn a, Pawn b)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            string lower = name.Trim().ToLowerInvariant();
            string nameA = a.LabelShort.ToLowerInvariant();
            string nameB = b.LabelShort.ToLowerInvariant();

            // 1. Exact name first: with "Ann" and "Anna", "Anna" must not match Ann
            if (lower == nameA) return a;
            if (lower == nameB) return b;

            // 2. Partial match ("Captain Ann", full names...). If both names fit, the longer
            //    (more specific) one wins.
            bool fitsA = nameA.Contains(lower) || lower.Contains(nameA);
            bool fitsB = nameB.Contains(lower) || lower.Contains(nameB);

            if (fitsA && fitsB) return nameA.Length >= nameB.Length ? a : b;
            if (fitsA) return a;
            if (fitsB) return b;

            return null;
        }

        // ── Memory write-back ─────────────────────────────────────────────────────
        //*furel - new memory, Changed the lines to save, now saves the beginning of the conversation, instead of the beginning and the end, giving a better idea of what the conversation was about, and not just the end of it.
        /// <summary>
        /// Saves a one-line summary of this conversation into each pawn's memory,
        /// so future player chats and storyteller entries know it happened.
        /// </summary>
        private static void WriteConversationMemory(
            Pawn initiator, Pawn recipient, List<(Pawn speaker, string text)> lines, bool isImportant, InteractionDef interactionDef)
        {
            var settings = MyMod.Settings;
            if (settings == null) return;

            // Regla maestra: si los mensajes espontáneos están en ImportantOnly, anulamos All
            var effectiveMode = (settings.spontaneousInteractionMode == SpontaneousInteractionMode.ImportantOnly &&
                                 settings.smallTalkMemoryMode == SmallTalkMemoryMode.All)
                ? SmallTalkMemoryMode.ImportantOnly
                : settings.smallTalkMemoryMode;

            if (effectiveMode == SmallTalkMemoryMode.None)
            {
                MyMod.LogDebug($"Memory skipped (SmallTalkMemoryMode=None) for {initiator?.LabelShort} and {recipient?.LabelShort}");
                return;
            }

            if (effectiveMode == SmallTalkMemoryMode.ImportantOnly && !isImportant)
            {
                MyMod.LogDebug($"Memory skipped (ImportantOnly, not important) for {initiator?.LabelShort} and {recipient?.LabelShort}");
                return;
            }

            try
            {
                if (lines == null || lines.Count == 0) return;
                if (!ColonistMemoryManager.IsMemorySystemEnabled) return;

                var manager = ColonistMemoryManager.GetOrCreate();
                if (manager == null) return;

                // Unir todo el flujo del diálogo incluyendo quién dice cada frase
                string fullDialogue = string.Join(" | ", lines.Select(l => $"{l.speaker?.LabelShort ?? "Unknown"}: {l.text}"));

                // Si son 2 líneas o menos, se guarda entero; si son 3+, limitamos a 260 caracteres
                string cleanText = (lines.Count <= 2 || fullDialogue.Length <= 260)
                    ? fullDialogue
                    : fullDialogue.Substring(0, 257) + "...";

                string interactionLabel = interactionDef != null
                ? (!string.IsNullOrWhiteSpace(interactionDef.label) ? interactionDef.LabelCap.ToString() : interactionDef.defName)
                : "";

                manager.GetTrackerFor(initiator)?.RecordSmallTalkInteraction(cleanText, recipient.LabelShort, isImportant, interactionLabel);
                manager.GetTrackerFor(recipient)?.RecordSmallTalkInteraction(cleanText, initiator.LabelShort, isImportant, interactionLabel);

                MyMod.LogDebug($"Memory saved (mode={effectiveMode}, important={isImportant}) for {initiator?.LabelShort} and {recipient?.LabelShort}");
            }
            catch (Exception ex)
            {
                Log.Warning($"[EchoColony] Conversation memory write error: {ex.Message}");
            }
        }

        // ── Backend dispatch ─────────────────────────────────────────────────────

        /// <summary>
        /// Routes the conversation prompt to the active AI backend.
        /// Always uses the "pre-built prompt" path — the full context is already
        /// in the prompt, no pawn-specific Player2 session needed.
        /// Mirrors the dispatch logic in ColonistChatWindow.SendMessage().
        /// </summary>
        private static IEnumerator SendConversationRequest(string prompt, Action<string> onResponse, string debugParticipants = "")
        {
            if (MyMod.Settings == null)
            {
                onResponse?.Invoke("⚠ ERROR: Settings not loaded");
                yield break;
            }

            switch (MyMod.Settings.modelSource)
            {
                case ModelSource.Player2:
                    yield return GeminiAPI.SendRequestToPlayer2WithPrompt(prompt, onResponse, $"CONVERSATION_{debugParticipants}");
                    break;

                case ModelSource.Local:
                    yield return GeminiAPI.SendRequestToLocalModel(prompt, onResponse);
                    break;

                case ModelSource.OpenRouter:
                    yield return GeminiAPI.SendRequestToOpenRouter(prompt, onResponse);
                    break;

                case ModelSource.Custom:
                    yield return GeminiAPI.SendRequestToCustomProvider(prompt, onResponse);
                    break;

                case ModelSource.Gemini:
                default:
                    yield return GeminiAPI.SendRequestToGemini(prompt, onResponse);
                    break;
            }
        }
        // ── Settings helpers ──────────────────────────────────────────────────────

        private static bool IsConversationEnabled()
        {
            // ArePawnConversationsActive checks master switch + colony size + speed limit
            return MyMod.Settings?.ArePawnConversationsActive() ?? false;
        }

        private static int GetLinesPerPawn()
        {
            return System.Math.Max(1, System.Math.Min(3, MyMod.Settings?.conversationLinesPerPawn ?? 3));
        }

        private static float GetBubbleDelay()
        {
            return MyMod.Settings?.conversationBubbleDelay ?? 1.5f;
        }

    }
}