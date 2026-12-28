using System;
using System.Collections.Generic;
using Menu.Remix.MixedUI;
using UnityEngine;

namespace Slugchat
{
    // Layout uses HUD units with y increasing downwards. Only the status HUD
    // receives physical screen pixels. Never advance the game's story dialog.
    internal sealed class ChatBubbleHud : IDisposable
    {
        private const float Tail = 6, Gap = 4, Icon = 16, Inset = 12;
        private FContainer layer;
        private readonly Panel[] panels = new Panel[4];
        private readonly Rect?[] placed = new Rect?[4], pixels = new Rect?[4];
        private readonly Dictionary<long, Pages> pending = new Dictionary<long, Pages>();
        private readonly List<long> expired = new List<long>();
        private long newest;
        private float previousTime;
        private int frame = -1;

        internal static string[] Paginate(string wrapped)
        {
            var lines = wrapped.Replace("\r", "").Split('\n');
            var pages = new string[(lines.Length + 2) / 3];
            for (int i = 0; i < pages.Length; i++)
                pages[i] = string.Join("\n", lines, i * 3, Math.Min(3, lines.Length - i * 3));
            return pages;
        }

        internal static float Seconds(string page)
        {
            int count = page.Replace("\n", "").Length;
            return page.IndexOf('\n') >= 0 || count > 16 ? Mathf.Clamp(3f + count * .065f, 4, 6)
                : Mathf.Min(3, 2 + count * .07f);
        }

        internal sealed class Pages
        {
            private readonly string[] text;
            private int page;
            private float elapsed;
            internal string Current { get { return text[page]; } }
            internal int seenFrame;
            internal Pages(string wrapped) { text = Paginate(wrapped); }
            internal bool Advance(float visibleSeconds)
            {
                elapsed += visibleSeconds;
                if (elapsed < Seconds(Current)) return false;
                elapsed = 0;
                return ++page == text.Length;
            }
        }

        // The same rounded sprites and translucent black fill as HUD.DialogBox.
        private sealed class Panel
        {
            internal readonly FContainer root = new FContainer();
            private readonly DyeableRect box;
            private readonly FSprite avatar;
            private readonly FLabel label;
            private readonly FSprite[] tip = new FSprite[(int)Tail * 2];
            internal Panel(FContainer parent)
            {
                parent.AddChild(root);
                box = new DyeableRect(root, Vector2.zero, new Vector2(80,36), true)
                    { colorEdge = Color.white, colorFill = Color.black, fillAlpha = .75f };
                avatar = new FSprite(Futile.atlasManager.DoesContainElementWithName("Kill_Slugcat")
                    ? "Kill_Slugcat" : "pixel");
                avatar.width = avatar.height = Icon;
                root.AddChild(avatar);
                label = new FLabel(RWCustom.Custom.GetFont(), "") { alignment = FLabelAlignment.Center };
                label.SetAnchor(.5f,.5f);
                root.AddChild(label);
                for (int i = 0; i < tip.Length; i++)
                {
                    tip[i] = new FSprite("pixel") { height = 1, color = i % 2 == 0 ? Color.white : Color.black };
                    root.AddChild(tip[i]);
                }
            }

            internal Vector2 Measure(string text)
            {
                if (label.text != text) label.text = text;
                var rect = label.textRect;
                return new Vector2(Mathf.Ceil(rect.width + Icon + 6 + Inset * 2),
                    Mathf.Ceil(Mathf.Max(Icon,rect.height) + 18));
            }

            internal void Show(Rect bounds, Vector2 anchor, Color tint)
            {
                root.isVisible = true;
                root.SetPosition(bounds.x, -bounds.yMax);
                box.pos = Vector2.zero;
                box.size = bounds.size;
                box.Show();
                box.Update();
                box.GrafUpdate(1f);
                avatar.color = tint;
                avatar.SetPosition(Inset + Icon / 2, bounds.height / 2);
                label.SetPosition((bounds.width + Icon + 6) / 2, bounds.height / 2);
                bool above = anchor.y >= bounds.center.y;
                float x = Mathf.Clamp(anchor.x - bounds.x, 13, bounds.width - 13);
                for (int i = 0; i < Tail; i++)
                {
                    float w = 2 * (Tail - i) - 1;
                    float y = above ? -i - .5f : bounds.height + i + .5f;
                    var edge = tip[i*2];
                    var fill = tip[i*2+1];
                    edge.width = w;
                    edge.SetPosition(x,y);
                    fill.isVisible = w > 2;
                    if (fill.isVisible) { fill.width = w - 2; fill.SetPosition(x,y); }
                }
            }
        }

        internal static Rect Place(Vector2 anchor, float width, float height, Rect viewport, Rect? previous)
        {
            Rect result;
            TryPlace(anchor, new Vector2(width,height), viewport, new[]{previous}, out result);
            return result;
        }

        internal static bool TryPlace(Vector2 anchor, Vector2 size, Rect view, Rect?[] obstacles, out Rect result)
        {
            result = new Rect();
            if (size.x > view.width || size.y > view.height) return false;
            float x = Mathf.Clamp(Mathf.Round(anchor.x - size.x/2), view.xMin, view.xMax - size.x);
            // Stack above the speaker first, then below when near the top edge.
            foreach (int side in directions)
            {
                float y = side < 0 ? anchor.y - 24 - size.y : anchor.y + 24;
                for (int pass = 0; pass <= obstacles.Length; pass++)
                {
                    var r = new Rect(x,Mathf.Round(y),size.x,size.y);
                    if (r.yMin < view.yMin || r.yMax > view.yMax) break;
                    bool free = true;
                    foreach (var obstacle in obstacles)
                    {
                        if (!obstacle.HasValue) continue;
                        Rect b = obstacle.Value;
                        b.yMin -= Tail + Gap;
                        b.yMax += Tail + Gap;
                        if (!r.Overlaps(b)) continue;
                        y = side < 0 ? b.yMin - size.y : b.yMax;
                        free = false;
                        break;
                    }
                    if (free) { result = r; return true; }
                }
            }
            return false;
        }
        private static readonly int[] directions = { -1, 1 };

        internal void Hide()
        {
            if (layer != null && layer.container != null) layer.RemoveFromContainer();
            previousTime = 0;
            frame = -1;
        }

        internal void Begin(FContainer parent)
        {
            if (layer == null) layer = new FContainer();
            if (layer.container != parent) parent.AddChild(layer);
            Array.Clear(placed,0,4);
            Array.Clear(pixels,0,4);
            foreach (var panel in panels) if (panel != null) panel.root.isVisible = false;
        }

        internal void Offer(Speech msg, Vector2 screenPoint, Color color, long tick)
        {
            int index = msg.speaker - 1;
            Pages pages;
            if (!pending.TryGetValue(msg.id,out pages))
            {
                if (msg.id <= newest || tick - msg.tick > 180 || tick < msg.tick) return;
                newest = msg.id;
                string wrapped = LabelTest.WrapText(msg.text, false, Mathf.Min(280, Futile.screen.pixelWidth - 72), true);
                pages = new Pages(wrapped);
                pending.Add(msg.id,pages);
            }
            pages.seenFrame = Time.frameCount;
            if (placed[index].HasValue) return;
            var panel = panels[index] ?? (panels[index] = new Panel(layer));
            Vector2 anchor = layer.ScreenToLocal(screenPoint);
            anchor.y = -anchor.y;
            Vector2 lo = layer.ScreenToLocal(Vector2.zero);
            Vector2 hi = layer.ScreenToLocal(new Vector2(Futile.screen.pixelWidth,Futile.screen.pixelHeight));
            var viewport = Rect.MinMaxRect(lo.x+8,-hi.y+8,hi.x-8,-lo.y-8);
            Rect r;
            if (!TryPlace(anchor,panel.Measure(pages.Current),viewport,placed,out r)) return;
            placed[index] = r;
            panel.Show(r,anchor,color);
            Vector2 tl = layer.LocalToScreen(new Vector2(r.xMin,-r.yMin + Tail));
            Vector2 br = layer.LocalToScreen(new Vector2(r.xMax,-r.yMax - Tail));
            float sx = Screen.width/(float)Futile.screen.pixelWidth, sy = Screen.height/(float)Futile.screen.pixelHeight;
            pixels[index] = Rect.MinMaxRect(tl.x*sx,Screen.height-tl.y*sy,br.x*sx,Screen.height-br.y*sy);
            if (frame != Time.frameCount && previousTime > 0 &&
                pages.Advance(Mathf.Min(.25f,Time.unscaledTime-previousTime))) pending.Remove(msg.id);
        }

        internal Rect?[] End()
        {
            frame = Time.frameCount;
            previousTime = Time.unscaledTime;
            expired.Clear();
            foreach (var pair in pending) if (pair.Value.seenFrame != frame) expired.Add(pair.Key);
            foreach (long id in expired) pending.Remove(id);
            return pixels;
        }

        public void Dispose() { Hide(); pending.Clear(); newest = 0; }
    }
}
