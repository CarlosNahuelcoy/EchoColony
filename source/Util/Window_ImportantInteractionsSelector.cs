using RimWorld;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Verse;

namespace EchoColony
{
    public class Window_ImportantInteractionsSelector : Window
    {
        private string searchFilter = "";
        private Vector2 scrollPos = Vector2.zero;
        private List<InteractionDef> allDefs;

        public override Vector2 InitialSize => new Vector2(540f, 620f);

        public Window_ImportantInteractionsSelector()
        {
            doCloseX = true;
            closeOnClickedOutside = false;
            absorbInputAroundWindow = true;

            allDefs = DefDatabase<InteractionDef>.AllDefsListForReading
                .Where(IsTwoPawnInteraction)
                .OrderBy(d => d.modContentPack?.Name ?? "Core")
                .ThenBy(d => d.LabelCap.RawText)
                .ToList();
        }

        private static bool IsTwoPawnInteraction(InteractionDef def)
        {
            if (def == null) return false;

            string defName = def.defName ?? "";

            // Excluir discursos de líder / rituales / sermones típicos
            if (defName.IndexOf("Speech", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                defName.IndexOf("Sermon", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                defName.IndexOf("Ritual", System.StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            return true;
        }

        public override void DoWindowContents(Rect inRect)
        {
            Text.Font = GameFont.Medium;
            Widgets.Label(new Rect(0f, 0f, inRect.width, 32f), "EchoColony.ImportantInteractionsTitle".Translate());
            Text.Font = GameFont.Small;

            // Buscador
            Rect searchRect = new Rect(0f, 38f, inRect.width - 110f, 28f);
            searchFilter = Widgets.TextField(searchRect, searchFilter);

            // Botón restaurar por defecto
            if (Widgets.ButtonText(new Rect(inRect.width - 102f, 38f, 102f, 28f), "EchoColony.ResetDefaultsBtn".Translate()))
            {
                MyMod.Settings.importantInteractionDefNames = new HashSet<string>
                {
                    "RomanceAttempt", "MarriageProposal", "Breakup",
                    "Insult", "Slight", "DeepTalk",
                    "RecruitAttempt", "ConvertIdeoAttempt"
                };
            }

            // Lista filtrada
            var filtered = string.IsNullOrWhiteSpace(searchFilter)
                ? allDefs
                : allDefs.Where(d =>
                    d.LabelCap.RawText.IndexOf(searchFilter, System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                    d.defName.IndexOf(searchFilter, System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                    (d.modContentPack?.Name?.IndexOf(searchFilter, System.StringComparison.OrdinalIgnoreCase) ?? -1) >= 0
                ).ToList();

            Rect listOutRect = new Rect(0f, 76f, inRect.width, inRect.height - 120f);
            Rect listViewRect = new Rect(0f, 0f, listOutRect.width - 20f, filtered.Count * 28f);

            Widgets.BeginScrollView(listOutRect, ref scrollPos, listViewRect);
            float y = 0f;
            var set = MyMod.Settings.importantInteractionDefNames;

            foreach (var def in filtered)
            {
                bool isChecked = set.Contains(def.defName);
                bool prev = isChecked;

                string modTag = def.modContentPack != null ? $" [{def.modContentPack.Name}]" : "";
                string label = $"{def.LabelCap}{modTag}";

                Rect rowRect = new Rect(0f, y, listViewRect.width, 26f);
                Widgets.CheckboxLabeled(rowRect, label, ref isChecked);
                TooltipHandler.TipRegion(rowRect, def.defName);

                if (isChecked != prev)
                {
                    if (isChecked) set.Add(def.defName);
                    else set.Remove(def.defName);
                }

                y += 28f;
            }
            Widgets.EndScrollView();

            if (Widgets.ButtonText(new Rect((inRect.width - 140f) / 2f, inRect.height - 34f, 140f, 30f), "Close".Translate()))
            {
                Close();
            }
        }
    }
}
