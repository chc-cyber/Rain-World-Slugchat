using System.Collections.Generic;
using UnityEngine;

namespace Slugchat
{
    public sealed partial class Plugin
    {
        private bool routeDebugEnabled;
        private readonly DebugRouteHud debugRouteHud = new DebugRouteHud();

        private void DrawDebugRoute()
        {
            if (!routeDebugEnabled || Event.current.type != EventType.Repaint || statusGame == null ||
                statusGame.cameras == null || statusGame.cameras.Length == 0) return;
            RoomCamera camera = statusGame.cameras[0];
            for (int slot = 1; slot <= 4; slot++)
            {
                var role = Role(slot);
                if (role != null) debugRouteHud.Draw(camera, role.control, role.actor);
            }
        }
    }

    internal sealed class DebugRouteHud
    {
        private static readonly Color[] slotColors = {
            new Color32(224, 199, 255, 255), new Color32(134, 229, 240, 255),
            new Color32(250, 213, 129, 255), new Color32(181, 231, 157, 255)
        };
        private static readonly Color strokeShadow = new Color32(10, 13, 20, 220);
        private static readonly Color labelBackground = new Color32(16, 20, 30, 235);
        private readonly List<Vector2> visibleRuns = new List<Vector2>();
        private GUIStyle labelStyle;

        internal bool Draw(RoomCamera camera, Control source, Player actor)
        {
            if (camera == null || camera.room == null || source == null || actor == null ||
                actor.playerState == null || actor.room != camera.room || actor.inShortcut ||
                Futile.screen == null || Futile.screen.pixelWidth <= 0 || Futile.screen.pixelHeight <= 0 ||
                Screen.width <= 8 || Screen.height <= 8) return false;

            DebugDecision decision;
            DebugAgent[] agents;
            Observation state = source.ReadDebugState(out decision, out agents);
            if (decision != null && !decision.nativePlan && !source.HasOwner) return false;
            string roomName = camera.room.abstractRoom.name;
            if (!IsCurrent(state, decision, roomName, actor.playerState.playerNumber + 1)) return false;

            var worldView = Rect.MinMaxRect(state.viewLeft.Value, state.viewBottom.Value,
                state.viewRight.Value, state.viewTop.Value);
            var screen = new Rect(4, 4, Screen.width - 8, Screen.height - 8);
            FContainer layer = camera.ReturnFContainer("Midground");
            if (layer == null) return false;
            var scale = new Vector2(Screen.width / (float)Futile.screen.pixelWidth,
                Screen.height / (float)Futile.screen.pixelHeight);
            Color color = slotColors[state.slot - 1];
            DebugRoute route = decision.route;
            for (int segmentIndex = 0; segmentIndex < route.segments.Length; segmentIndex++)
            {
                DebugRouteSegment segment = route.segments[segmentIndex];
                int style = SegmentStyle(segment.kind);
                if (style < 0) continue;
                bool current = decision.nativePlan && segmentIndex == route.stepIndex;
                Color segmentColor = decision.nativePlan ? PrimitiveColor(segment.kind, current) : color;
                CollectVisibleRuns(segment.points, worldView, visibleRuns);
                for (int i = 0; i < visibleRuns.Count; i += 2)
                {
                    Vector2 start = Project(layer, camera.pos, visibleRuns[i], scale);
                    Vector2 end = Project(layer, camera.pos, visibleRuns[i + 1], scale);
                    if (ClipLine(screen, ref start, ref end)) DrawSegment(start, end, style, segmentColor);
                }
                Vector2 at;
                if (current && TryMarkerPoint(segment.points[segment.points.Length - 1], worldView, layer, camera.pos,
                    scale, screen, out at))
                { DrawMarker(at, segmentColor); Label(segmentIndex + " " + segment.kind, at + new Vector2(9, 8), screen, segmentColor); }
            }

            Vector2 labelAt;
            string message = "P" + state.slot + "  " + route.label;
            if (!string.IsNullOrEmpty(route.target)) message += "  ·  " + route.target;
            if (TryMarkerPoint(route.destination, worldView, layer, camera.pos, scale, screen, out labelAt))
            {
                DrawMarker(labelAt, color);
                Label(message, labelAt + new Vector2(11, -23), screen, color);
            }
            else if (route.destination == null &&
                TryMarkerPoint(new DebugRoutePoint { x = state.x, y = state.y },
                    worldView, layer, camera.pos, scale, screen, out labelAt))
            {
                Label(message, labelAt + new Vector2(11, 12), screen, color);
            }
            return true;
        }

        internal static bool IsCurrent(Observation state, DebugDecision decision, string room, int slot)
        {
            return state != null && decision != null && decision.route != null &&
                state.debugRouteEnabled && ActorStatus.ValidSlot(slot) && state.slot == slot &&
                state.status == "ready" && state.room == room && state.viewRoom == room &&
                decision.room == room && state.epoch == decision.epoch &&
                decision.applied && !decision.ended && decision.id != 0 &&
                (decision.nativePlan || state.lastApplied == decision.id && !state.defenseActive) &&
                decision.tick <= state.tick &&
                state.viewLeft.HasValue && state.viewRight.HasValue && state.viewBottom.HasValue && state.viewTop.HasValue &&
                state.viewLeft.Value < state.viewRight.Value && state.viewBottom.Value < state.viewTop.Value &&
                decision.route.segments != null && !string.IsNullOrEmpty(decision.route.label);
        }

        internal static int SegmentStyle(string kind)
        {
            switch (kind)
            {
                case "native": return 0;
                case "Walk": case "ClimbBeam": case "CrawlCorridor": return 0;
                case "planned": return 1;
                case "JumpTo": case "PounceTo": case "DropFromBeam": return 1;
                case "tunnel": return 2;
                case "EnterPipe": return 2;
                default: return -1;
            }
        }

        internal static Color PrimitiveColor(string kind, bool current)
        {
            if (current) return new Color32(255, 239, 100, 255);
            int style = SegmentStyle(kind);
            return style == 1 ? new Color32(255, 157, 99, 230) : style == 2 ?
                new Color32(209, 153, 255, 230) : new Color32(102, 222, 210, 215);
        }

        private static Vector2 Project(FContainer layer, Vector2 camera, Vector2 world, Vector2 scale)
        {
            Vector2 point = layer.LocalToScreen(world - camera);
            return new Vector2(point.x * scale.x, Screen.height - point.y * scale.y);
        }

        private static bool TryMarkerPoint(DebugRoutePoint marker, Rect worldView, FContainer layer,
            Vector2 camera, Vector2 scale, Rect screen, out Vector2 at)
        {
            at = Vector2.zero;
            if (marker == null || !worldView.Contains(new Vector2(marker.x, marker.y))) return false;
            at = Project(layer, camera, new Vector2(marker.x, marker.y), scale);
            return screen.Contains(at);
        }

        // Call once per supplied segment. Keep bends, reversals, and the breaks between segments.
        internal static void CollectVisibleRuns(DebugRoutePoint[] points, Rect clip, List<Vector2> output)
        {
            output.Clear();
            if (points == null || points.Length < 2) return;
            Vector2 start = new Vector2(points[0].x, points[0].y);
            Vector2 end = start;
            for (int i = 1; i < points.Length; i++)
            {
                Vector2 next = new Vector2(points[i].x, points[i].y);
                Vector2 tail = next - end;
                if (tail.x == 0 && tail.y == 0) continue;
                Vector2 run = end - start;
                if (run.x * tail.y != run.y * tail.x || Vector2.Dot(run, tail) < 0)
                {
                    AddVisibleRun(clip, start, end, output);
                    start = end;
                }
                end = next;
            }
            AddVisibleRun(clip, start, end, output);
        }

        private static void AddVisibleRun(Rect clip, Vector2 start, Vector2 end, List<Vector2> output)
        {
            if (!ClipLine(clip, ref start, ref end) || (start.x == end.x && start.y == end.y)) return;
            output.Add(start);
            output.Add(end);
        }

        // Liang–Barsky clipping keeps only the visible portion of a supplied segment.
        internal static bool ClipLine(Rect clip, ref Vector2 start, ref Vector2 end)
        {
            if (clip.Contains(start) && clip.Contains(end)) return true;
            Vector2 delta = end - start;
            float enter = 0, leave = 1;
            if (!ClipEdge(-delta.x, start.x - clip.xMin, ref enter, ref leave) ||
                !ClipEdge(delta.x, clip.xMax - start.x, ref enter, ref leave) ||
                !ClipEdge(-delta.y, start.y - clip.yMin, ref enter, ref leave) ||
                !ClipEdge(delta.y, clip.yMax - start.y, ref enter, ref leave)) return false;
            end = start + delta * leave;
            start += delta * enter;
            return true;
        }

        private static bool ClipEdge(float rate, float distance, ref float enter, ref float leave)
        {
            if (rate == 0) return distance >= 0;
            float at = distance / rate;
            if (rate < 0) enter = Mathf.Max(enter, at);
            else leave = Mathf.Min(leave, at);
            return enter <= leave;
        }

        private static void DrawSegment(Vector2 start, Vector2 end, int style, Color color)
        {
            if (style == 0)
            {
                Stroke(start, end, color, 2);
                return;
            }
            Vector2 vector = end - start;
            float length = vector.magnitude;
            if (length < 0.5f) return;
            Vector2 direction = vector / length;
            float dash = style == 1 ? 8 : 3;
            float period = style == 1 ? 13 : 8;
            for (float at = 0; at < length; at += period)
                Stroke(start + direction * at, start + direction * Mathf.Min(at + dash, length), color, 2);
        }

        private static void DrawMarker(Vector2 position, Color color)
        {
            Vector2 up = position + Vector2.up * 6;
            Vector2 right = position + Vector2.right * 6;
            Vector2 down = position + Vector2.down * 6;
            Vector2 left = position + Vector2.left * 6;
            Stroke(up, right, color, 2);
            Stroke(right, down, color, 2);
            Stroke(down, left, color, 2);
            Stroke(left, up, color, 2);
        }

        private static void Stroke(Vector2 start, Vector2 end, Color color, float width)
        {
            Vector2 delta = end - start;
            if (delta.y == 0 || delta.x == 0)
            {
                if (Mathf.Abs(delta.x) + Mathf.Abs(delta.y) < 0.5f) return;
                float half = width / 2;
                Rect bar = delta.y == 0
                    ? new Rect(Mathf.Min(start.x, end.x), start.y - half, Mathf.Abs(delta.x), width)
                    : new Rect(start.x - half, Mathf.Min(start.y, end.y), width, Mathf.Abs(delta.y));
                DrawBar(bar, color);
                return;
            }
            float length = delta.magnitude;
            if (length < 0.5f) return;
            Matrix4x4 matrix = GUI.matrix;
            try
            {
                GUIUtility.RotateAroundPivot(Mathf.Atan2(delta.y, delta.x) * Mathf.Rad2Deg, start);
                DrawBar(new Rect(start.x, start.y - width / 2, length, width), color);
            }
            finally { GUI.matrix = matrix; }
        }

        private static void DrawBar(Rect bounds, Color color)
        {
            Color saved = GUI.color;
            try
            {
                GUI.color = strokeShadow;
                GUI.DrawTexture(new Rect(bounds.x - 1, bounds.y - 1, bounds.width + 2, bounds.height + 2),
                    Texture2D.whiteTexture);
                GUI.color = color;
                GUI.DrawTexture(bounds, Texture2D.whiteTexture);
            }
            finally { GUI.color = saved; }
        }

        private void Label(string text, Vector2 position, Rect screen, Color color)
        {
            if (labelStyle == null)
            {
                var font = Font.CreateDynamicFontFromOSFont(new[] { "Microsoft YaHei", "SimHei", "Arial" }, 14);
                labelStyle = new GUIStyle(GUI.skin.label) { font = font, fontSize = 14,
                    clipping = TextClipping.Clip, richText = false };
            }
            var content = new GUIContent(text);
            Vector2 size = labelStyle.CalcSize(content);
            float width = Mathf.Min(screen.width, Mathf.Min(size.x + 10, 360));
            float height = Mathf.Min(screen.height, size.y + 4);
            if (width <= 10 || height <= 4) return;
            var frame = new Rect(Mathf.Clamp(position.x, screen.xMin, screen.xMax - width),
                Mathf.Clamp(position.y, screen.yMin, screen.yMax - height), width, height);
            Color saved = GUI.color;
            try
            {
                GUI.color = labelBackground;
                GUI.DrawTexture(frame, Texture2D.whiteTexture);
                GUI.color = Color.white;
                labelStyle.normal.textColor = color;
                GUI.Label(new Rect(frame.x + 5, frame.y + 2, frame.width - 10, frame.height - 4), content, labelStyle);
            }
            finally { GUI.color = saved; }
        }
    }
}
