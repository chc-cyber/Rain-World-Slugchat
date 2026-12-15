using System;
using System.Globalization;
using UnityEngine;

namespace Slugchat
{
    // Display-only projection, carried by the existing scoped executor heartbeat.
    public sealed class ExecutorIntentDisplay
    {
        public string intentKind, target, goalStatus, reason;
        internal static ExecutorIntentDisplay Clean(ExecutorIntentDisplay value)
        {
            return value == null ? null : new ExecutorIntentDisplay {
                intentKind = RuntimeDebugHud.Text(value.intentKind, 32), target = RuntimeDebugHud.Text(value.target, 96),
                goalStatus = RuntimeDebugHud.Text(value.goalStatus, 32), reason = RuntimeDebugHud.Text(value.reason, 96) };
        }
    }

    internal sealed partial class Control
    {
        internal Observation ReadRuntimeDebug(out ExecutorIntentDisplay intent, out string presence)
        {
            lock (gate)
            {
                bool fresh = latest != null && latest.slot == executorSlot && latest.storySession == executorStory &&
                    latest.epoch == executorEpoch && latest.tick >= executorPresenceTick &&
                    ActorStatus.Now - executorSeenAt < 3 && actorStatus.Connected(latest.slot, ActorStatus.Now);
                intent = fresh ? executorIntent : null;
                presence = fresh ? executorState : "no_executor_heartbeat";
                return latest;
            }
        }
    }

    public sealed partial class Plugin
    {
        private readonly RuntimeDebugHud runtimeDebugHud = new RuntimeDebugHud();
        private float runtimeDebugRefresh;

        private void Update()
        {
            runtimeDebugHud.Update(Time.frameCount, Time.realtimeSinceStartup, Time.unscaledDeltaTime,
                Input.GetKeyDown(KeyCode.Equals), composing);
            if (!runtimeDebugHud.Enabled || Time.unscaledTime < runtimeDebugRefresh) return;
            runtimeDebugRefresh = Time.unscaledTime + .1f;
            var role = RuntimeDebugRole();
            ExecutorIntentDisplay intent; string presence;
            if (role != null)
                runtimeDebugHud.Read(role.control.ReadRuntimeDebug(out intent, out presence), intent, presence);
        }

        private RoleSlot RuntimeDebugRole()
        {
            var cameras = statusGame == null ? null : statusGame.cameras;
            var followed = cameras == null || cameras.Length == 0 || cameras[0] == null ? null : cameras[0].followAbstractCreature;
            var focus = followed == null ? null : RoleFor(followed.realizedCreature as Player);
            if (focus != null && IsActorAssigned(focus.number, focus.control)) return focus;
            for (int slot = 1; slot <= 4; slot++)
            {
                var role = Role(slot);
                if (role != null && role.actor != null && IsActorAssigned(slot, role.control)) return role;
            }
            return focus ?? Role(1);
        }

        private void DrawRuntimeDebug()
        {
            if (runtimeDebugHud.Enabled && Event.current.type == EventType.Repaint)
                runtimeDebugHud.Draw(Screen.width, Screen.height);
        }
    }

    internal sealed class RuntimeDebugHud
    {
        internal readonly FrameTiming Timing = new FrameTiming();
        internal bool Enabled { get; private set; }
        internal readonly string[] Lines = new string[8];
        private GUIStyle style, titleStyle;
        private readonly GUIContent content = new GUIContent();
        private int toggleFrame = -1;

        internal void Update(int frame, double now, double seconds, bool equalsDown, bool typing)
        {
            Timing.Sample(frame, now, seconds);
            if (equalsDown && !typing && toggleFrame != frame) { Enabled = !Enabled; toggleFrame = frame; }
        }

        internal static string Text(string value, int limit = 64)
        {
            if (String.IsNullOrEmpty(value)) return "—";
            value = value.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
            return value.Length <= limit ? value : value.Substring(0, limit - 1) + "…";
        }

        internal void Read(Observation state, ExecutorIntentDisplay intent, string presence)
        {
            Lines[0] = String.Format(CultureInfo.InvariantCulture, "{0:F1} FPS    maxMs {1:F1}  ·  最近 1 秒", Timing.Fps, Timing.MaxMs);
            Lines[1] = state == null || String.IsNullOrEmpty(state.room) ? "ROOM  —  / 等待角色观测" :
                "ROOM  " + Text(state.room, 28) + "  (" + (int)Math.Floor(state.x / 20) + ", " +
                (int)Math.Floor(state.y / 20) + ")  P" + state.slot;
            Lines[2] = state == null ? "POSE  —" : "POSE  " + Text(state.bodyMode, 28) + " / " + Text(state.animation, 32);
            Lines[3] = "L1  " + (intent == null ? Text(presence) : Text(intent.intentKind, 32) + " → " + Text(intent.target, 48));
            Lines[4] = intent == null ? "      —" : "      " + Text(intent.goalStatus, 32) + " / " + Text(intent.reason);
            var nav = state == null ? null : state.primitiveNavigation;
            bool current = nav != null && nav.slot == state.slot && nav.storySession == state.storySession &&
                nav.epoch == state.epoch && nav.room == state.room && nav.generation == state.dangerGeneration &&
                nav.actionRevision == state.actionRevision && nav.tick <= state.tick;
            Lines[5] = current ? "L0  " + Text(nav.kind, 24) + " #" + nav.stepIndex + " · " + Text(nav.phase, 32) : "L0  idle";
            Lines[6] = current ? "      " + Text(nav.status, 24) + " / " + Text(nav.reason) : "      —";
            var escape = state == null ? null : state.escape;
            Lines[7] = "DEF  " + (state != null && state.defenseActive ? "ON" : "off") + " / " +
                Text(state == null ? null : state.behavior, 24) + " / " + Text(escape == null ? null : escape.phase, 32) +
                "\n      " + Text(escape == null ? null : escape.authorityReason);
        }

        internal static Rect Bounds(float width, float height)
        {
            float w = Math.Max(0, Math.Min(440, width - 24));
            return new Rect(Math.Max(0, width - w - 12), Math.Min(12, Math.Max(0, height - 266)), w, Math.Min(254, Math.Max(0, height - 24)));
        }

        internal void Draw(float width, float height)
        {
            if (style == null)
            {
                var font = Font.CreateDynamicFontFromOSFont(new[] { "Microsoft YaHei", "SimHei", "Arial" }, 13);
                style = new GUIStyle(GUI.skin.label) { font = font, fontSize = 13, richText = false,
                    wordWrap = true, clipping = TextClipping.Clip, padding = new RectOffset(0, 0, 0, 0) };
                titleStyle = new GUIStyle(style) { fontStyle = FontStyle.Bold, fontSize = 14 };
                style.normal.textColor = new Color32(224, 233, 241, 255);
                titleStyle.normal.textColor = new Color32(138, 227, 227, 255);
            }
            Rect panel = Bounds(width, height);
            Color saved = GUI.color;
            try
            {
                GUI.color = new Color32(13, 20, 29, 222);
                GUI.DrawTexture(panel, Texture2D.whiteTexture);
                GUI.color = Color.white;
                GUI.Label(new Rect(panel.x + 12, panel.y + 10, panel.width - 24, 22), "SLUGCHAT · 实时调试                       [=]", titleStyle);
                float y = panel.y + 36;
                for (int i = 0; i < Lines.Length; i++)
                {
                    content.text = Lines[i] ?? "—";
                    float rowHeight = i == 4 || i == 6 ? 30 : i == 7 ? 38 : 20;
                    GUI.Label(new Rect(panel.x + 12, y, panel.width - 24, rowHeight), content, style);
                    y += rowHeight;
                }
            }
            finally { GUI.color = saved; }
        }
    }
}
