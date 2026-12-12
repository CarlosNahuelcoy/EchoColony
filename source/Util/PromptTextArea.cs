using UnityEngine;
using Verse;

namespace EchoColony
{
    /// <summary>
    /// Multiline text areas for prompts. Stops Enter / Shift+Enter from reaching the
    /// host window's "accept" handler (which closes the window or the mod settings dialog),
    /// so the key inserts a new line instead.
    /// </summary>
    public static class PromptTextArea
    {
        /// <summary>Maximum length of a message typed in any chat window.</summary>
        public const int MaxChatInputLength = 2000;

        public static string Draw(Rect rect, string text, string controlName)
        {
            GUI.SetNextControlName(controlName);
            string result = Widgets.TextArea(rect, text ?? "");
            SwallowEnterIfFocused(controlName);
            return result;
        }

        public static void SwallowEnterIfFocused(string controlName)
        {
            Event e = Event.current;
            if (e.type != EventType.KeyDown) return;
            if (e.keyCode != KeyCode.Return && e.keyCode != KeyCode.KeypadEnter) return;
            if (GUI.GetNameOfFocusedControl() != controlName) return;

            // The text area inserts the newline from the character event; this only
            // consumes the key event so the window doesn't treat it as "accept".
            e.Use();
        }

        /// <summary>
        /// Draws a chat input TextArea inside a vertical ScrollView that only shows a
        /// scrollbar when the wrapped text exceeds the visible box height, and auto-scrolls
        /// down as new lines are typed.
        /// </summary>
        public static string DrawScrollableChatInput(
            Rect outerRect,
            string text,
            string controlName,
            ref Vector2 scrollPos,
            ref float lastContentHeight,
            bool focusControl = false)
        {
            var textStyle = new GUIStyle(GUI.skin.textArea)
            {
                wordWrap = true,
                fontSize = 14,
                padding = new RectOffset(6, 6, 6, 6)
            };

            string safeText = text ?? "";
            float scrollTextWidth = outerRect.width - 16f;
            float textHeight = textStyle.CalcHeight(new GUIContent(safeText), scrollTextWidth);
            bool needsScroll = (textHeight + 10f) > outerRect.height;
            float viewWidth = needsScroll ? scrollTextWidth : outerRect.width;
            float contentHeight = needsScroll ? textHeight + 10f : outerRect.height;

            if (contentHeight > lastContentHeight && lastContentHeight > 0f)
            {
                scrollPos.y = Mathf.Max(0f, contentHeight - outerRect.height);
            }
            lastContentHeight = contentHeight;

            Rect viewRect = new Rect(0f, 0f, viewWidth, contentHeight);
            Widgets.BeginScrollView(outerRect, ref scrollPos, viewRect);

            GUI.SetNextControlName(controlName);
            if (focusControl)
            {
                GUI.FocusControl(controlName);
            }

            string result = GUI.TextArea(new Rect(0f, 0f, viewWidth, contentHeight), safeText, MaxChatInputLength, textStyle);
            Widgets.EndScrollView();

            return result;
        }
    }
}
