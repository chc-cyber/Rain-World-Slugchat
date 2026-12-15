using System.Collections.Generic;
using UnityEngine;

namespace Slugchat
{
    public sealed partial class Plugin
    {
        private Speech[] chatBubbles = new Speech[0];
        private long historyCursor;
        private Font bubbleFont;
        private UnifiedChatHud chatHud;
        private bool composing { get { return chatHud != null && chatHud.Typing; } }
        private bool decisionDebugAvailable, decisionDebugEnabled;
        private GUIStyle decisionTitle, decisionLine;
        private Vector2 decisionScroll;
        private readonly ActorStatusHud actorStatusHud = new ActorStatusHud();
        private readonly ChatBubbleHud chatBubbleHud = new ChatBubbleHud();

        private void CloseChat()
        {
            if (chatHud != null) chatHud.Hide();
        }

        private void RefreshChat()
        {
            long revision = control.ChatRevision;
            if (revision != historyCursor) chatBubbles = control.ReadChatBubbles();
            historyCursor = revision;
        }

        private void OnGUI()
        {
            ReadChatEscape(Event.current);
            DrawRuntimeDebug();
            DrawDebugRoute();
            DrawDebugDecision();
            if (statusGame == null || statusGame.cameras == null || statusGame.cameras.Length == 0)
            {
                CloseChat();
                DrawActorStatusHud(null);
                return;
            }
            Event e = Event.current;
            var camera = statusGame.cameras[0];
            var hud = camera == null ? null : camera.hud;
            if (hud != null && hud.fContainers != null && hud.fContainers.Length > 0 &&
                !statusGame.GamePaused && GameSessionMode(statusGame) != "menu")
            {
                if (chatHud == null) chatHud = new UnifiedChatHud();
                chatHud.Draw(statusGame, control.SharedMessages, hud, control.Solo);
            }
            else CloseChat();
            if (bubbleFont == null)
                bubbleFont = Font.CreateDynamicFontFromOSFont(new string[] { "Microsoft YaHei", "SimHei", "Arial" }, 16);
            Rect? last = null;
            var bubbles = new Rect?[4];
            int margin = ChatBubbleHud.ScreenMargin;
            var viewport = new Rect(margin, margin, Screen.width - 2 * margin, Screen.height - 2 * margin);
            RoomCamera cam = statusGame.cameras[0];
            for (int i = e.type == EventType.Repaint && cam != null && cam.room != null ? chatBubbles.Length - 1 : -1; i >= 0; i--)
            {
                Speech msg = chatBubbles[i];
                if (tick - msg.tick > 180) break;
                if (!Conversation.ValidSlot(msg.speaker)) continue;
                int index = msg.speaker - 1;
                var scope = SpeechFrame(msg.epochSlot);
                if (msg.epochSlot != 0 && (scope == null || msg.room != scope.room || msg.epoch != scope.epoch)) continue;
                if (msg.room != cam.room.abstractRoom.name) continue;
                if (bubbles[index].HasValue) continue;
                Player actor = FindActorSlot(statusGame, msg.speaker);
                if (actor == null || actor.room != cam.room || actor.inShortcut) continue;
                Vector2 at = cam.ReturnFContainer("Midground").LocalToScreen(actor.mainBodyChunk.pos - cam.pos);
                at.x *= Screen.width / (float)Futile.screen.pixelWidth;
                at.y *= Screen.height / (float)Futile.screen.pixelHeight;
                if (at.x < 0 || at.x > Screen.width || at.y < 0 || at.y > Screen.height) continue;
                Rect? bounds = chatBubbleHud.Draw(bubbleFont, msg.speaker, msg.text,
                    new Vector2(at.x, Screen.height - at.y), viewport, last);
                if (!bounds.HasValue) continue;
                bubbles[index] = bounds;
                last = bounds;
            }
            DrawActorStatusHud(bubbles);
        }

        private Observation SpeechFrame(int slot)
        {
            var role = Role(slot);
            return role == null ? null : role.snapshot;
        }

        private void DrawActorStatusHud(Rect?[] bubbles)
        {
            if (Event.current.type != EventType.Repaint || statusGame == null ||
                statusGame.cameras == null || statusGame.cameras.Length == 0) return;
            actorStatusHud.Draw(statusGame.cameras[0], ReadActorStatus, ReadActorThinking, bubbles);
        }

        private void DrawDebugDecision()
        {
            if (!decisionDebugAvailable) return;
            if (Event.current.type == EventType.KeyDown && Event.current.keyCode == KeyCode.F10 && !composing)
            {
                decisionDebugEnabled = !decisionDebugEnabled;
                Event.current.Use();
            }
            if (!decisionDebugEnabled) return;
            if (decisionTitle == null)
            {
                var font = Font.CreateDynamicFontFromOSFont(new[] { "Microsoft YaHei", "SimHei", "Arial" }, 15);
                decisionTitle = new GUIStyle(GUI.skin.label) { font = font, fontSize = 15, fontStyle = FontStyle.Bold };
                decisionLine = new GUIStyle(GUI.skin.label) { font = font, fontSize = 14, wordWrap = true };
            }
            DebugDecision primaryDecision;
            DebugAgent[] primaryAgents;
            var primary = control.ReadDebugState(out primaryDecision, out primaryAgents);
            var lines = new List<string>();
            AddDebugRole(lines, "P1", primary, primary.status, primaryDecision, primaryAgents);
            for (int slot = 2; slot <= 4; slot++)
            {
                DebugDecision firstDecision;
                DebugAgent[] firstAgents;
                var first = RoleControl(slot).ReadDebugState(out firstDecision, out firstAgents);
                if (first.room != null || firstAgents.Length > 0)
                    AddDebugRole(lines, "P" + slot, first, first.status, firstDecision, firstAgents);
            }
#if SLUGCHAT_QA
            if (testBridge != null)
            {
                DebugDecision qaDecision;
                DebugAgent[] qaAgents;
                var qa = driver.ReadDebugState(out qaDecision, out qaAgents);
                if (qa.room != null || qaAgents.Length > 0 || qaDecision != null)
                    AddDebugRole(lines, "P1 · QA", qa, qa.status, qaDecision, qaAgents);
            }
#endif

            float width = Mathf.Min(495, Screen.width - 24);
            float lineWidth = width - 34;
            var heights = new float[lines.Count];
            float contentHeight = 0;
            for (int i = 0; i < lines.Count; i++)
            {
                heights[i] = Mathf.Max(22, decisionLine.CalcHeight(new GUIContent(lines[i]), lineWidth));
                contentHeight += heights[i];
            }
            float bodyHeight = Mathf.Min(contentHeight + 2, Mathf.Max(42, Screen.height * 0.65f - 58));
            var panel = new Rect(Screen.width - width - 12, 12, width, bodyHeight + 58);
            GUI.Box(panel, GUIContent.none);
            GUI.Label(new Rect(panel.x + 8, panel.y + 4, width - 16, 24), "MCP Agent 状态 · F10", decisionTitle);
            string cameraRoom = viewRoom == null ? primary.viewRoom ?? primary.room : viewRoom.abstractRoom.name;
            GUI.Label(new Rect(panel.x + 8, panel.y + 27, width - 16, 22),
                "当前房间  " + (cameraRoom ?? "菜单或过场"), decisionTitle);
            decisionScroll = GUI.BeginScrollView(new Rect(panel.x + 8, panel.y + 50, width - 16, bodyHeight),
                decisionScroll, new Rect(0, 0, lineWidth, contentHeight));
            float y = 0;
            for (int i = 0; i < lines.Count; i++)
            {
                GUI.Label(new Rect(0, y, lineWidth, heights[i]), lines[i], decisionLine);
                y += heights[i];
            }
            GUI.EndScrollView();
        }

        private static void AddDebugRole(List<string> lines, string role, Observation state, string status,
            DebugDecision latest, DebugAgent[] agents)
        {
            string behavior = state.defenseActive ? "游戏接管避险 · " + (state.navigation ?? "等待") : state.behavior;
            string feedback = role + " · " + status + " · " + agents.Length + " 个 MCP 会话";
            if (state.room != null) feedback += " · " + state.room;
            if (behavior != null && behavior != "manual") feedback += " · " + behavior;
            feedback += " · tick " + state.tick;
            lines.Add(feedback);
            bool latestShown = false;
            foreach (var agent in agents)
            {
                var decision = agent.decision;
                string label = "  Agent " + agent.id.Substring(0, 8);
                lines.Add(decision == null ? label + " · 等待决策" : DebugDecisionLine(label, decision, state));
                latestShown |= latest != null && latest == decision;
            }
            if (latest != null && !latestShown) lines.Add(DebugDecisionLine("  最近决策", latest, state));
            if (state.room != null)
            {
                var input = ActorInputReceipt.Keys(state);
                lines.Add("  当前输入 " + DebugInput(input.x, input.y, input.jump, input.pickup) +
                    (input.toss ? " 投掷" : ""));
            }
        }

        private static string DebugDecisionLine(string label, DebugDecision decision, Observation state)
        {
            var input = decision.input;
            string summary = decision.summary ?? ("原生输入 " + DebugInput(input.x, input.y, input.jump, input.pickup) +
                (input.toss ? " 投掷" : ""));
            string receipt = decision.applied ? "已执行" : decision.epoch != state.epoch ? "已换观测" :
                state.defenseActive ? "避险中" : decision.ended ? "已结束" : "待回执";
            return label + " · #" + decision.id + " " + receipt + " · " + decision.room + " · " + summary;
        }

        private static string DebugInput(int x, int y, bool jump, bool pickup)
        {
            return x + "," + y + (jump ? " 跳" : "") + (pickup ? " 拾取" : "");
        }
    }
}
