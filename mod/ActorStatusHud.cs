using System;
using System.IO;
using System.IO.Compression;
using UnityEngine;

namespace Slugchat
{
    internal sealed class ActorStatusHud : IDisposable
    {
        internal delegate ActorStatusVisual ReadStatus(int slot, out double phaseSeconds);
        internal delegate bool ReadThinking(int slot, out double phaseSeconds);

        private const int Link = ActorStatusArt.LinkCount - 1;
        private const int FirstThinking = ActorStatusArt.LinkCount;
        private const int IconGap = 4;
        private const int HeadGap = 6;
        private const int ScreenMargin = 4;
        private const int Slots = ActorStatus.SlotCount;
        private readonly Rect?[] occupied = new Rect?[Slots * 3];
        private Texture2D atlas;

        internal void Draw(RoomCamera camera, ReadStatus readStatus, ReadThinking readThinking, Rect?[] bubbles)
        {
            Draw(camera, readStatus, readThinking, bubbles, null, null);
        }

        internal void Draw(RoomCamera camera, ReadStatus readStatus, ReadThinking readThinking,
            Rect? p1Bubble, Rect? p2Bubble)
        {
            Draw(camera, readStatus, readThinking, null, p1Bubble, p2Bubble);
        }

        private void Draw(RoomCamera camera, ReadStatus readStatus, ReadThinking readThinking,
            Rect?[] bubbles, Rect? p1Bubble, Rect? p2Bubble)
        {
            if (Event.current.type != EventType.Repaint || camera == null || camera.room == null ||
                camera.game.Players == null || Futile.screen.pixelWidth <= 0 || Futile.screen.pixelHeight <= 0)
                return;

            Array.Clear(occupied, 0, occupied.Length);
            if (bubbles != null) Array.Copy(bubbles, occupied, Math.Min(Slots, bubbles.Length));
            else { occupied[0] = p1Bubble; occupied[1] = p2Bubble; }
            foreach (var creature in camera.game.Players)
            {
                if (creature == null) continue;
                Player player = creature.realizedCreature as Player;
                if (player == null || player.isNPC || player.playerState == null ||
                    player.room != camera.room || player.inShortcut || player.slatedForDeletetion)
                    continue;
                int number = player.playerState.playerNumber;
                if (number >= 0 && number < Slots)
                    occupied[Slots + number] = ProjectHead(camera, player);
            }

            Rect screen = new Rect(ScreenMargin, ScreenMargin,
                Screen.width - ScreenMargin * 2, Screen.height - ScreenMargin * 2);
            for (int number = 0; number < Slots; number++)
            {
                Rect? head = occupied[Slots + number];
                if (!head.HasValue) continue;
                int slot = number + 1;
                double phase;
                ActorStatusVisual status = readStatus(slot, out phase);
                int frame = FrameFor(status, phase);
                if (frame < 0) continue;
                int thinkingFrame = -1;
                if ((status == ActorStatusVisual.Connecting || status == ActorStatusVisual.Connected) &&
                    readThinking(slot, out phase))
                    thinkingFrame = FrameFor(ActorStatusVisual.Thinking, phase);

                int size = SizeOf(frame);
                Rect bounds;
                if (!TryPlace(head.Value, screen, size, thinkingFrame >= 0, out bounds)) continue;
                occupied[2 * Slots + number] = bounds;
                Paint(frame, new Rect(bounds.x, bounds.y, size, size));
                if (thinkingFrame >= 0)
                    Paint(thinkingFrame, new Rect(bounds.x + size + IconGap,
                        bounds.y + (size - ActorStatusArt.ThinkingSize) / 2,
                        ActorStatusArt.ThinkingSize, ActorStatusArt.ThinkingSize));
            }
        }

        internal static int FrameFor(ActorStatusVisual status, double phaseSeconds)
        {
            phaseSeconds = Math.Max(0, phaseSeconds);
            switch (status)
            {
                case ActorStatusVisual.Disconnected: return 0;
                case ActorStatusVisual.Connecting:
                    if (phaseSeconds >= ActorStatus.Transition) return Link;
                    // The approved preview samples the first 23-frame interval at 50 Hz.
                    int sample = (int)Math.Floor(phaseSeconds * 50);
                    return (sample * 23 + 12) / 25;
                case ActorStatusVisual.Connected: return Link;
                case ActorStatusVisual.Thinking:
                    return FirstThinking + (int)(Math.Floor(phaseSeconds * ActorStatusArt.ThinkingFps) %
                        ActorStatusArt.ThinkingCount);
                default: return -1;
            }
        }

        private static int SizeOf(int frame)
        {
            return frame < FirstThinking ? ActorStatusArt.LinkSize : ActorStatusArt.ThinkingSize;
        }

        private static Rect? ProjectHead(RoomCamera camera, Player player)
        {
            PlayerGraphics graphics = player.graphicsModule as PlayerGraphics;
            Vector2 head = graphics != null && graphics.head != null
                ? graphics.head.pos
                : player.mainBodyChunk.pos + Vector2.up * 5f;
            Vector2 point = camera.ReturnFContainer("Midground").LocalToScreen(head - camera.pos);
            point.x *= Screen.width / (float)Futile.screen.pixelWidth;
            point.y = Screen.height - point.y * (Screen.height / (float)Futile.screen.pixelHeight);
            if (point.x < 0 || point.x >= Screen.width || point.y < 0 || point.y >= Screen.height)
                return null;
            return new Rect(point.x - 10, point.y - 10, 20, 19);
        }

        private bool TryPlace(Rect head, Rect screen, int size, bool withThinking, out Rect bounds)
        {
            int width = size + (withThinking ? IconGap + ActorStatusArt.ThinkingSize : 0);
            if (width > screen.width || size > screen.height)
            {
                bounds = new Rect();
                return false;
            }
            float centerX = head.center.x - size / 2f;
            float x = Mathf.Clamp(Mathf.Round(centerX), screen.xMin, screen.xMax - width);
            float y = Mathf.Round(head.yMin - HeadGap - size);
            if (TryAt(x, y, width, size, screen, out bounds)) return true;
            float right = Mathf.Ceil(head.xMax + IconGap);
            float left = Mathf.Floor(head.xMin - IconGap - width);
            if (TryAt(right, y, width, size, screen, out bounds) ||
                TryAt(left, y, width, size, screen, out bounds)) return true;

            // Try immediately above a blocking bubble or another player's status.
            foreach (Rect? obstacle in occupied)
            {
                if (!obstacle.HasValue || obstacle.Value.yMin > y + size || obstacle.Value.yMax <= y) continue;
                float above = Mathf.Floor(obstacle.Value.yMin - IconGap - size);
                if (TryAt(x, above, width, size, screen, out bounds)) return true;
            }

            y = Mathf.Clamp(Mathf.Round(head.center.y - size / 2f), screen.yMin, screen.yMax - size);
            if (TryAt(right, y, width, size, screen, out bounds) ||
                TryAt(left, y, width, size, screen, out bounds)) return true;

            // A bubble clamped to the top edge can cover both side positions.
            // Stay beside this head, just below the bubble, never below a distant label.
            for (int i = 0; i < Slots; i++)
            {
                if (!occupied[i].HasValue) continue;
                Rect bubble = occupied[i].Value;
                if (bubble.yMax <= y || bubble.yMin >= y + size || bubble.yMax > head.yMax + HeadGap) continue;
                float below = Mathf.Ceil(bubble.yMax + IconGap);
                if (TryAt(right, below, width, size, screen, out bounds) ||
                    TryAt(left, below, width, size, screen, out bounds)) return true;
            }
            return false;
        }

        private bool TryAt(float x, float y, int width, int size, Rect screen, out Rect bounds)
        {
            bounds = new Rect(x, y, width, size);
            if (bounds.xMin < screen.xMin || bounds.xMax > screen.xMax ||
                bounds.yMin < screen.yMin || bounds.yMax > screen.yMax) return false;
            foreach (Rect? obstacle in occupied)
                if (obstacle.HasValue && bounds.Overlaps(obstacle.Value)) return false;
            return true;
        }

        private void Paint(int frame, Rect bounds)
        {
            if (atlas == null) atlas = CreateAtlas();
            int size = SizeOf(frame);
            bool isLink = frame < FirstThinking;
            int index = isLink ? frame : frame - FirstThinking;
            int columns = isLink ? ActorStatusArt.LinkColumns : ActorStatusArt.ThinkingColumns;
            int stride = isLink ? ActorStatusArt.LinkStride : ActorStatusArt.ThinkingStride;
            int left = ActorStatusArt.Gutter + index % columns * stride;
            int top = (isLink ? ActorStatusArt.Gutter : ActorStatusArt.ThinkingTop) + index / columns * stride;
            var uv = new Rect(left / (float)ActorStatusArt.AtlasWidth,
                (ActorStatusArt.AtlasHeight - top - size) / (float)ActorStatusArt.AtlasHeight,
                size / (float)ActorStatusArt.AtlasWidth, size / (float)ActorStatusArt.AtlasHeight);
            Color previous = GUI.color;
            try
            {
                GUI.color = Color.white;
                GUI.DrawTextureWithTexCoords(bounds, atlas, uv, true);
            }
            finally { GUI.color = previous; }
        }

        private static Texture2D CreateAtlas()
        {
            byte[] rgba = new byte[ActorStatusArt.AtlasWidth * ActorStatusArt.AtlasHeight * 4];
            using (var encoded = new MemoryStream(Convert.FromBase64String(ActorStatusArt.CompressedRgba)))
            using (var gzip = new GZipStream(encoded, CompressionMode.Decompress))
            {
                int offset = 0;
                while (offset < rgba.Length)
                {
                    int count = gzip.Read(rgba, offset, rgba.Length - offset);
                    if (count == 0) throw new InvalidDataException("Incomplete actor status atlas");
                    offset += count;
                }
            }
            var texture = new Texture2D(ActorStatusArt.AtlasWidth, ActorStatusArt.AtlasHeight, TextureFormat.RGBA32, false);
            texture.name = "Slugchat Actor Status";
            texture.filterMode = FilterMode.Point;
            texture.wrapMode = TextureWrapMode.Clamp;
            texture.LoadRawTextureData(rgba);
            texture.Apply(false, true);
            return texture;
        }

        public void Dispose()
        {
            if (atlas != null) UnityEngine.Object.Destroy(atlas);
            atlas = null;
        }
    }
}
