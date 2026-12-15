using System;
using System.IO;
using System.IO.Compression;
using UnityEngine;

namespace Slugchat
{
    internal sealed class ChatBubbleHud : IDisposable
    {
        internal const int ScreenMargin = 4;
        private const int MinimumWidth = 78, MaximumWidth = 300;
        private const int PaddingX = 8, PaddingY = 4, TagGap = 7;
        private const int EarsHeight = 8, TailHeight = 5, TailX = 33, ActorGap = 18, BubbleGap = 2;
        // All non-stretching details stay in the atlas edges.
        private static readonly int[] sourceX = { 0, 42, 118, ChatBubbleArt.TileWidth };
        private static readonly int[] sourceY = { 0, 14, 27, ChatBubbleArt.TileHeight };
        private static readonly Color32[] tagColors = {
            new Color32(203, 184, 228, 255), new Color32(142, 215, 232, 255),
            new Color32(241, 166, 172, 255), new Color32(235, 193, 120, 255)
        };
        private Texture2D atlas;
        private GUIStyle textStyle, tagStyle;

        internal Rect? Draw(Font font, int slot, string message, Vector2 anchor, Rect viewport, Rect? previous)
        {
            if (slot < 1 || slot > ChatBubbleArt.SlotCount || viewport.width < MinimumWidth ||
                viewport.height < ChatBubbleArt.TileHeight) return null;
            if (textStyle == null)
            {
                textStyle = new GUIStyle { font = font, fontSize = 16, wordWrap = true,
                    alignment = TextAnchor.UpperLeft, clipping = TextClipping.Clip };
                textStyle.normal.textColor = new Color32(244, 239, 245, 255);
                tagStyle = new GUIStyle(textStyle) { fontSize = 14, fontStyle = FontStyle.Bold, wordWrap = false };
            }

            var tag = new GUIContent("P" + slot);
            var text = new GUIContent(message ?? "");
            float tagWidth = Mathf.Ceil(tagStyle.CalcSize(tag).x);
            float fixedWidth = 2 * PaddingX + tagWidth + TagGap;
            float maxWidth = Mathf.Min(viewport.width, MaximumWidth);
            float width = Mathf.Min(maxWidth,
                Mathf.Max(MinimumWidth, Mathf.Ceil(fixedWidth + textStyle.CalcSize(text).x)));
            float textWidth = width - fixedWidth;
            float textHeight = Mathf.Ceil(textStyle.CalcHeight(text, textWidth));
            float tagHeight = Mathf.Ceil(tagStyle.CalcSize(tag).y);
            float height = FrameHeight(Mathf.Max(textHeight, tagHeight), viewport.height);
            Rect bounds = Place(anchor, width, height, viewport, previous);
            var textBounds = new Rect(bounds.x + PaddingX + tagWidth + TagGap, bounds.y + EarsHeight + PaddingY,
                textWidth, bounds.height - EarsHeight - TailHeight - 2 * PaddingY);
            float tagOffset = Mathf.Max(0, Mathf.Round((textStyle.lineHeight - tagHeight) / 2));
            var tagBounds = new Rect(bounds.x + PaddingX, textBounds.y + tagOffset, tagWidth, tagHeight);

            Color previousColor = GUI.color;
            try
            {
                GUI.color = Color.white;
                PaintFrame(bounds, slot - 1);
                tagStyle.normal.textColor = tagColors[slot - 1];
                GUI.Label(tagBounds, tag, tagStyle);
                GUI.Label(textBounds, text, textStyle);
            }
            finally { GUI.color = previousColor; }
            return bounds;
        }

        internal static float FrameHeight(float measuredTextHeight, float maxHeight)
        {
            return Mathf.Min(maxHeight, Mathf.Max(ChatBubbleArt.TileHeight,
                Mathf.Ceil(measuredTextHeight) + EarsHeight + TailHeight + 2 * PaddingY));
        }

        internal static Rect Place(Vector2 anchor, float width, float height, Rect viewport, Rect? previous)
        {
            var desired = new Rect(
                Mathf.Clamp(Mathf.Round(anchor.x - TailX), viewport.xMin, viewport.xMax - width),
                Mathf.Clamp(Mathf.Round(anchor.y - ActorGap - height), viewport.yMin, viewport.yMax - height),
                width, height);
            if (!previous.HasValue || !desired.Overlaps(previous.Value)) return desired;

            Rect blocker = previous.Value;
            Rect best = desired;
            float distance = float.PositiveInfinity;
            Consider(new Vector2(desired.x, blocker.yMin - height - BubbleGap), desired, viewport, ref best, ref distance);
            Consider(new Vector2(desired.x, blocker.yMax + BubbleGap), desired, viewport, ref best, ref distance);
            Consider(new Vector2(blocker.xMin - width - BubbleGap, desired.y), desired, viewport, ref best, ref distance);
            Consider(new Vector2(blocker.xMax + BubbleGap, desired.y), desired, viewport, ref best, ref distance);
            return best;
        }

        private static void Consider(Vector2 position, Rect desired, Rect viewport, ref Rect best, ref float distance)
        {
            if (position.x < viewport.xMin || position.y < viewport.yMin ||
                position.x + desired.width > viewport.xMax || position.y + desired.height > viewport.yMax) return;
            float candidate = (position - desired.position).sqrMagnitude;
            if (candidate >= distance) return;
            distance = candidate;
            best = new Rect(position.x, position.y, desired.width, desired.height);
        }

        private void PaintFrame(Rect bounds, int index)
        {
            if (atlas == null) atlas = CreateAtlas();
            float[] x = { bounds.x, bounds.x + sourceX[1],
                bounds.xMax - (ChatBubbleArt.TileWidth - sourceX[2]), bounds.xMax };
            float[] y = { bounds.y, bounds.y + sourceY[1],
                bounds.yMax - (ChatBubbleArt.TileHeight - sourceY[2]), bounds.yMax };
            int tileTop = index * ChatBubbleArt.SlotStride + ChatBubbleArt.Gutter;
            for (int row = 0; row < 3; row++)
                for (int col = 0; col < 3; col++)
                {
                    var destination = new Rect(x[col], y[row], x[col + 1] - x[col], y[row + 1] - y[row]);
                    var uv = new Rect((ChatBubbleArt.Gutter + sourceX[col]) / (float)ChatBubbleArt.AtlasWidth,
                        (ChatBubbleArt.AtlasHeight - tileTop - sourceY[row + 1]) / (float)ChatBubbleArt.AtlasHeight,
                        (sourceX[col + 1] - sourceX[col]) / (float)ChatBubbleArt.AtlasWidth,
                        (sourceY[row + 1] - sourceY[row]) / (float)ChatBubbleArt.AtlasHeight);
                    GUI.DrawTextureWithTexCoords(destination, atlas, uv, true);
                }
        }

        private static Texture2D CreateAtlas()
        {
            var pixels = new byte[ChatBubbleArt.AtlasWidth * ChatBubbleArt.AtlasHeight * 4];
            using (var encoded = new MemoryStream(Convert.FromBase64String(ChatBubbleArt.CompressedRgba)))
            using (var gzip = new GZipStream(encoded, CompressionMode.Decompress))
            {
                int offset = 0;
                while (offset < pixels.Length)
                {
                    int count = gzip.Read(pixels, offset, pixels.Length - offset);
                    if (count == 0) throw new InvalidDataException("Incomplete Slugchat dialogue bubble atlas");
                    offset += count;
                }
            }
            var texture = new Texture2D(ChatBubbleArt.AtlasWidth, ChatBubbleArt.AtlasHeight, TextureFormat.RGBA32, false);
            texture.name = "Slugchat Dialogue Bubbles";
            texture.filterMode = FilterMode.Point;
            texture.wrapMode = TextureWrapMode.Clamp;
            texture.LoadRawTextureData(pixels);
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
