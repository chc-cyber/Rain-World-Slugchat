using System.Diagnostics;
using Menu;
using Menu.Remix.MixedUI;
using UnityEngine;

namespace Slugchat
{
    internal sealed partial class UnifiedChatHud
    {
        private struct Line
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

        private void DrawHistory(Conversation hub, Event evt, float bottom, float width, float height)
        {
            var snapshot = hub.Transcript(ref revision);
            if (snapshot != null || width != lineWidth)
            {
                if (snapshot != null) history = snapshot;
                lineWidth = width;
                int previous = lines.Count;
                lines.Clear();
                foreach (var msg in history)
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
                    lastMessageAt = msg.receivedAt;
                }
                if (scrollLines > 0) scrollLines += lines.Count - previous;
            }
            float age = (Stopwatch.GetTimestamp() - lastMessageAt) / (float)Stopwatch.Frequency;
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
