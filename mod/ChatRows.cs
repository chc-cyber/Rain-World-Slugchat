using System;
using System.Collections.Generic;
using System.Diagnostics;
using Menu;
using Menu.Remix.MixedUI;
using UnityEngine;

namespace Slugchat
{
    internal sealed partial class UnifiedChatHud
    {
        internal struct Line
        {
            internal int slot;
            internal float indent;
            internal string name, text;
        }

        internal static Color Readable(Color tint)
        {
            float h, s, v;
            Color.RGBToHSV(tint, out h, out s, out v);
            return Color.HSVToRGB(h, Mathf.Min(s, .68f), Mathf.Max(.78f, v));
        }

        internal static float BodyIndent(int slot, float nameWidth)
        {
            return nameWidth + (slot == 0 ? 0 : 22f);
        }

        private readonly Color[] colors = new Color[5];

        private sealed class Row
        {
            private readonly FLabel name, body;
            private Color tintCache;
            private int slotCache = -1;
            private readonly FSprite head, backing;
            internal Row(UnifiedChatHud hud)
            {
                backing = new FSprite("pixel") { color = Color.black };
                backing.SetAnchor(0f, 1f);
                hud.artwork.AddChild(backing);
                head = new FSprite(Futile.atlasManager.DoesContainElementWithName("Kill_Slugcat")
                    ? "Kill_Slugcat" : "pixel");
                head.width = head.height = 16f;
                hud.artwork.AddChild(head);
                name = hud.CreateLabel();
                body = hud.CreateLabel();
                Hide();
            }

            internal void Hide() { head.isVisible = name.isVisible = body.isVisible = backing.isVisible = false; }

            internal void Show(Line row, Color tint, float y, float width, float height, float alpha)
            {
                backing.isVisible = body.isVisible = true;
                backing.SetPosition(Left, y);
                backing.width = width;
                backing.height = height;
                backing.alpha = alpha * .68f;
                name.isVisible = row.name != null;
                head.isVisible = name.isVisible && row.slot > 0;
                if (slotCache != row.slot || tintCache != tint)
                {
                    slotCache = row.slot;
                    tintCache = tint;
                    head.color = tint;
                    name.color = row.slot == 0 ? new Color(1f,.85f,.55f) : Readable(tint);
                }
                head.SetPosition(Left + Pad + 8f, y - height * .5f);
                name.SetPosition(Left + Pad + (row.slot == 0 ? 0 : 22), y);
                body.SetPosition(Left + Pad + row.indent, y);
                if (name.text != (row.name ?? "")) name.text = row.name ?? "";
                if (body.text != row.text) body.text = row.text;
                head.alpha = name.alpha = body.alpha = alpha;
            }
        }

        internal sealed class HistoryLayout
        {
            internal readonly List<Line> lines = new List<Line>();
            internal long lastMessageAt;
            private long revision = -1;
            private int count;
            private float lineWidth;
            private Speech tail;
            private Conversation source;

            internal void Sync(Conversation hub, float width, ref int scroll, Action<Speech, float, List<Line>> append)
            {
                bool changedHub = source != hub;
                bool reflow = changedHub || width != lineWidth;
                long next = reflow ? -1 : revision;
                bool reset;
                var snapshot = hub.Transcript(ref next, count, tail, out reset, reflow);
                if (snapshot == null) return;
                if (changedHub || reset) scroll = 0;
                int previous = lines.Count;
                if (reflow || reset)
                {
                    lines.Clear();
                    count = 0;
                    tail = null;
                    lastMessageAt = 0;
                }
                foreach (var msg in snapshot)
                {
                    append(msg, width, lines);
                    count++;
                    tail = msg;
                    lastMessageAt = msg.receivedAt;
                }
                if (scroll > 0) scroll = Math.Max(0, scroll + lines.Count - previous);
                lineWidth = width;
                source = hub;
                revision = next;
            }
        }

        private static readonly Action<Speech, float, List<Line>> WrapHistory = AppendSpeech;
        private static void AppendSpeech(Speech msg, float width, List<Line> lines)
        {
            var name = LabelTest.TrimText(msg.speakerName, width * .32f, true, false)
                + (msg.speakerDead ? " [死亡]" : "") + "：";
            var line = new Line { name = name, slot = msg.speaker,
                indent = BodyIndent(msg.speaker, LabelTest.GetWidth(name, false)) };
            foreach (string text in LabelTest.WrapText(msg.text, false,
                Mathf.Max(40f, width - Pad * 2 - line.indent), true).Split('\n'))
            {
                line.text = text;
                lines.Add(line);
                line.name = null;
            }
        }

        private void DrawHistory(Conversation hub, Event evt, float bottom, float width, float height)
        {
            history.Sync(hub, width, ref scrollLines, WrapHistory);
            var lines = history.lines;
            float age = (Stopwatch.GetTimestamp() - history.lastMessageAt) / (float)Stopwatch.Frequency;
            float alpha = Typing ? 1f : Mathf.Clamp01(8f - age);
            int visible = Mathf.Clamp((int)((Futile.screen.pixelHeight - bottom - Pad) / height), 0, Typing ? 10 : 4);
            if (composing && !Picking && evt.type == EventType.ScrollWheel)
            {
                scrollLines -= (int)Mathf.Sign(evt.delta.y);
                evt.Use();
            }
            scrollLines = Mathf.Clamp(scrollLines, 0, Mathf.Max(0, lines.Count - visible));
            for (int i = 0; i < rows.Length; i++)
            {
                int index = lines.Count - 1 - scrollLines - i;
                if (alpha == 0 || i >= visible || index < 0) { rows[i].Hide(); continue; }
                var line = lines[index];
                rows[i].Show(line, colors[line.slot], bottom + (i + 1) * height, width, height, alpha);
            }
        }
    }
}
