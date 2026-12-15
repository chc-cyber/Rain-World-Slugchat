using System.Collections.Generic;
using HUD;
using Menu;
using Menu.Remix.MixedUI;
using UnityEngine;

namespace Slugchat
{
    internal sealed partial class UnifiedChatHud
    {
        private const string InputName = "slugchat-spectator-input";
        private const float Left = 18f, Pad = 10f, InputHeight = 30f;

        private readonly FContainer artwork = new FContainer();
        private readonly DyeableRect inputFrame;
        private readonly FLabel inputLabel, noticeLabel, identity;
        private readonly FSprite cursor, avatar;
        private string draft = "";
        private bool opening, composing, quick;
        private int scrollLines, lastCompositionFrame = -2;
        private float noticeUntil;
        private IMECompositionMode previousIme;
        private GUIStyle keyboard;
        private readonly Row[] rows = new Row[10], choices = new Row[4];
        private readonly List<Line> lines = new List<Line>();
        private long revision = -1, lastMessageAt;
        private float lineWidth;
        private Speech[] history = new Speech[0];
        private int selected, target, padFrame = -1, previousX, previousY;
        private readonly int[] recipients = new int[4];
        private int recipientCount, humanMask, occupied;
        private static readonly string[] Phrases = { "跟我来", "等一下", "回来" };
        internal int Speaker { get; private set; }

        internal UnifiedChatHud()
        {
            inputFrame = CreateFrame();
            for (int i = 0; i < rows.Length; i++) rows[i] = new Row(this);
            for (int i = 0; i < choices.Length; i++) choices[i] = new Row(this);
            avatar = new FSprite(Futile.atlasManager.DoesContainElementWithName("Kill_Slugcat")
                ? "Kill_Slugcat" : "pixel");
            avatar.width = avatar.height = 16f;
            artwork.AddChild(avatar);
            identity = CreateLabel();
            inputLabel = CreateLabel();
            inputLabel.anchorY = 0.5f;
            noticeLabel = CreateLabel();
            cursor = new FSprite("modInputCursor") { color = MenuColorEffect.rgbWhite };
            artwork.AddChild(cursor);
        }

        internal bool Typing { get { return opening || composing || quick; } }

        private DyeableRect CreateFrame()
        {
            return new DyeableRect(artwork, Vector2.zero, new Vector2(40f, InputHeight), true)
            { colorEdge = MenuColorEffect.rgbMediumGrey, colorFill = MenuColorEffect.rgbBlack, fillAlpha = 0.74f };
        }

        private FLabel CreateLabel()
        {
            var label = new FLabel(LabelTest.GetFont(false), "") { color = MenuColorEffect.rgbWhite };
            label.SetAnchor(0f, 1f);
            artwork.AddChild(label);
            return label;
        }

        internal void Hide()
        {
            EndTyping();
            artwork.RemoveFromContainer();
            noticeUntil = 0f;
        }

        internal void EndTyping()
        {
            if (ClearEditor()) Input.imeCompositionMode = previousIme;
        }

        // Cancellation never runs Confirm, even on the IME composition/commit frame.
        internal bool ClearEditor()
        {
            bool restoreIme = composing;
            opening = composing = quick = false;
            selected = target = 0;
            previousX = previousY = 0;
            draft = "";
            scrollLines = 0;
            lastCompositionFrame = -2;
            return restoreIme;
        }

        // Keep the IME and keyboard editing path. Futile draws the entire visible field.
        private int ReadText(Event evt, Rect bounds)
        {
            if (keyboard == null) keyboard = new GUIStyle(GUI.skin.textField);
            GUI.SetNextControlName(InputName);
            var previousColor = GUI.color;
            GUI.color = Color.clear;
            try { draft = GUI.TextField(bounds, draft, 160, keyboard); }
            finally { GUI.color = previousColor; }
            if (evt.type == EventType.Layout || evt.type == EventType.Repaint) GUI.FocusControl(InputName);
            if (GUI.GetNameOfFocusedControl() != InputName || GUIUtility.keyboardControl == 0) return draft.Length;
            var editor = (TextEditor)GUIUtility.GetStateObject(typeof(TextEditor), GUIUtility.keyboardControl);
            return Mathf.Clamp(editor.cursorIndex, 0, draft.Length);
        }

        private void DrawDraft(float y, float width, int caret)
        {
            string before = draft.Substring(0, caret);
            string composition = Input.compositionString ?? "";
            float available = width - Pad * 2f - 8f;
            while (before.Length > 0 && LabelTest.GetWidth(before + composition, false) > available)
                before = before.Substring(char.IsSurrogatePair(before, 0) ? 2 : 1);
            string active = before + composition;
            inputLabel.text = LabelTest.TrimText(active + draft.Substring(caret), available, false, false);
            inputLabel.SetPosition(Left + 90 + Pad, y + InputHeight * 0.5f);
            cursor.SetPosition(Left + 90 + Pad + Mathf.Min(available, LabelTest.GetWidth(active, false)) + 2f,
                y + InputHeight * 0.5f);
        }

        private static void DrawFrame(DyeableRect frame, bool visible, float y, float width, float height)
        {
            if (!visible) { frame.Hide(); return; }
            frame.Show();
            frame.pos = new Vector2(Left, y);
            frame.size = new Vector2(width, height);
            frame.Update();
            frame.GrafUpdate(1f);
        }

        private Rect GuiRect(float x, float y, float width, float height)
        {
            Vector2 low = artwork.LocalToScreen(new Vector2(x, y)), high = artwork.LocalToScreen(new Vector2(x + width, y + height));
            float sx = Screen.width / (float)Futile.screen.pixelWidth, sy = Screen.height / (float)Futile.screen.pixelHeight;
            return Rect.MinMaxRect(low.x * sx, Screen.height - high.y * sy, high.x * sx, Screen.height - low.y * sy);
        }

        private static float AboveMeters(HUD.HUD hud, float right)
        {
            float top = 102f;
            if (hud.karmaMeter != null) top = Mathf.Max(top, hud.karmaMeter.DrawPos(1f).y + hud.karmaMeter.Radius);
            if (hud.rainMeter != null && hud.rainMeter.circles != null)
                foreach (var circle in hud.rainMeter.circles) top = MeterTop(top, circle, right);
            if (hud.foodMeter != null)
                foreach (var marker in hud.foodMeter.circles)
                {
                    top = MeterTop(top, marker.backCircle, right);
                    if (marker.circles != null) foreach (var circle in marker.circles) top = MeterTop(top, circle, right);
                }
            if (hud.breathMeter != null && hud.breathMeter.circles != null)
                foreach (var circle in hud.breathMeter.circles) top = MeterTop(top, circle, right);
            return top + 20f;
        }

        private static float MeterTop(float top, HUDCircle circle, float right)
        {
            return circle != null && circle.pos.x < right && circle.pos.y < Futile.screen.pixelHeight * 0.35f ?
                Mathf.Max(top, circle.pos.y + Mathf.Max(circle.rad, circle.snapRad)) : top;
        }
    }

}
