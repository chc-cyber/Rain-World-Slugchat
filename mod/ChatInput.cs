using System;
using UnityEngine;

namespace Slugchat
{
    internal sealed partial class UnifiedChatHud
    {
        private bool Picking { get { return composing && draft == "@" && recipientCount > 0; } }

        private static bool Present(int mask, int slot) { return (mask & (1 << slot)) != 0; }
        internal static bool MultipleHumans(int mask) { return (mask & (mask - 1)) != 0; }
        internal static bool HasAi(int seats, int humans) { return (seats & ~humans) != 0; }
        internal bool ChatAvailable { get { return HasAi(occupied, humanMask); } }
        internal Color SeatColor(int slot) { return colors[slot]; }

        internal static float DraftOffset(int speaker, float labelWidth)
        { return Pad + BodyIndent(speaker, labelWidth) + 8f; }

        private string Identity()
        { return Conversation.DisplayName(Speaker) + (MultipleHumans(humanMask) ? " [F2]" : ""); }

        private void Seats(RainWorldGame game, bool solo)
        {
            string mode = Plugin.GameSessionMode(game);
            occupied = humanMask = recipientCount = 0;
            int first = 0;
            if (game.Players == null) return;
            foreach (var entity in game.Players)
            {
                var state = entity == null ? null : entity.state as PlayerState;
                if (state == null || state is MoreSlugcats.PlayerNPCState) continue;
                int slot = state.playerNumber + 1;
                if (!Conversation.ValidSlot(slot)) continue;
                occupied |= 1 << slot;
                if (!MenuAgentRegistry.IsAssignedForMode(mode, slot) && !(slot == 1 && solo))
                {
                    humanMask |= 1 << slot;
                    if (first == 0 || slot < first) first = slot;
                }
                colors[slot] = PlayerGraphics.jollyColors != null && state.playerNumber < PlayerGraphics.jollyColors.Length &&
                    PlayerGraphics.jollyColors[state.playerNumber] != null && PlayerGraphics.jollyColors[state.playerNumber].Length > 0 &&
                    PlayerGraphics.jollyColors[state.playerNumber][0].HasValue && game.Players.Count > 1
                    ? PlayerGraphics.JollyColor(state.playerNumber, 0) : PlayerGraphics.SlugcatColor(state.slugcatCharacter);
            }
            if (Typing && (Speaker == 0 ? humanMask != 0 : !Present(humanMask, Speaker))) EndTyping();
            if (!Typing)
            {
                var focus = game.cameras[0].followAbstractCreature;
                var state = focus == null ? null : focus.state as PlayerState;
                Speaker = state != null && Present(humanMask, state.playerNumber + 1) ? state.playerNumber + 1 : first;
            }
            for (int i = 1; i <= 4; i++)
                if (i != Speaker && Present(occupied, i)) recipients[recipientCount++] = i;
            if (target != 0 && (!Present(occupied, target) || target == Speaker)) target = 0;
        }

        private void SwitchSpeaker()
        {
            for (int i = 1; i <= 4; i++)
            {
                int next = (Speaker - 1 + i) % 4 + 1;
                if (Present(humanMask, next)) { Speaker = next; selected = target = 0; return; }
            }
        }

        private void Send(RainWorldGame game, Conversation hub, string text, bool shortcut)
        {
            string body;
            int destination = Conversation.Mention(text, out body);
            if (destination < 0 || destination > 0 && !Present(occupied, destination))
            { noticeUntil = Time.unscaledTime + 3f; return; }
            Player actor = null;
            bool dead = false;
            foreach (var entity in game.Players)
            {
                var state = entity == null ? null : entity.state as PlayerState;
                if (state == null || state is MoreSlugcats.PlayerNPCState || state.playerNumber + 1 != Speaker) continue;
                dead = state.dead;
                actor = entity.realizedCreature as Player;
                break;
            }
            var result = hub.HumanPost(Speaker, actor, dead, text, shortcut);
            if (result.ok) EndTyping();
            else noticeUntil = Time.unscaledTime + 3f;
        }

        private void Confirm(RainWorldGame game, Conversation hub)
        {
            if (quick)
                Send(game, hub, (target == 0 ? "" : "@P" + target + " ") + Phrases[selected], true);
            else if (Picking)
            {
                draft = "@P" + recipients[selected % recipientCount] + " ";
                selected = 0;
                GUI.FocusControl(InputName);
                if (GUIUtility.keyboardControl != 0)
                {
                    var editor = (TextEditor)GUIUtility.GetStateObject(typeof(TextEditor), GUIUtility.keyboardControl);
                    editor.text = draft;
                    editor.MoveTextEnd();
                }
            }
            else if (string.IsNullOrWhiteSpace(draft)) EndTyping();
            else Send(game, hub, draft, false);
        }

        private void Navigate(int x, int y)
        {
            if (quick && x != 0)
            {
                int index = target == 0 ? 0 : Array.IndexOf(recipients, target, 0, recipientCount) + 1;
                index = (index + x + recipientCount + 1) % (recipientCount + 1);
                target = index == 0 ? 0 : recipients[index - 1];
            }
            if (quick || Picking)
            {
                int count = quick ? 3 : recipientCount;
                selected = (selected + count - y) % count;
            }
            else scrollLines += y;
        }

        private void ReadKeys(RainWorldGame game, Conversation hub, Event evt, bool solo)
        {
            if (padFrame != Time.frameCount)
            {
                padFrame = Time.frameCount;
                if (!Typing && Input.GetKeyDown(KeyCode.JoystickButton4)) quick = true;
                else if (quick)
                {
                    var pad = Plugin.spectatorInput == null ? default(Player.InputPackage) : Plugin.spectatorInput(Math.Max(0, Speaker - 1));
                    Navigate(previousX == 0 ? pad.x : 0, previousY == 0 ? pad.y : 0);
                    previousX = pad.x;
                    previousY = pad.y;
                    if (Input.GetKeyDown(KeyCode.JoystickButton1)) EndTyping();
                    else if (Input.GetKeyDown(KeyCode.JoystickButton0)) Confirm(game, hub);
                }
            }
            if (!Typing && evt.keyCode == KeyCode.T && (evt.type == EventType.KeyDown || evt.type == EventType.KeyUp))
            {
                if (evt.type == EventType.KeyUp) opening = true;
                evt.Use();
                return;
            }
            if (evt.type != EventType.KeyDown) return;
            var key = evt.keyCode;
            if (!Typing)
            {
                if (key == KeyCode.F9) quick = true;
                else if (key >= KeyCode.F5 && key <= KeyCode.F7) Send(game, hub, Phrases[key - KeyCode.F5], true);
                else return;
            }
            else if (lastCompositionFrame >= Time.frameCount - 1) return;
            else if (key == KeyCode.Tab) EndTyping();
            else if (key == KeyCode.F2 && MultipleHumans(humanMask)) { SwitchSpeaker(); Seats(game, solo); }
            else if (key == KeyCode.UpArrow || key == KeyCode.DownArrow) Navigate(0, key == KeyCode.UpArrow ? 1 : -1);
            else if (quick && (key == KeyCode.LeftArrow || key == KeyCode.RightArrow))
                Navigate(key == KeyCode.LeftArrow ? -1 : 1, 0);
            else if (key == KeyCode.PageUp || key == KeyCode.PageDown) scrollLines += key == KeyCode.PageUp ? 9 : -9;
            else if (key == KeyCode.Return || key == KeyCode.KeypadEnter) Confirm(game, hub);
            else return;
            evt.Use();
        }

        internal void Draw(RainWorldGame game, Conversation hub, HUD.HUD hud, bool solo)
        {
            var evt = Event.current;
            if (evt.type == EventType.Layout)
            {
                Seats(game, solo);
                if (opening)
                {
                    opening = false;
                    composing = true;
                    previousIme = Input.imeCompositionMode;
                    Input.imeCompositionMode = IMECompositionMode.On;
                }
            }
            if (!ChatAvailable) { Hide(); return; }
            if (composing && !string.IsNullOrEmpty(Input.compositionString)) lastCompositionFrame = Time.frameCount;
            ReadKeys(game, hub, evt, solo);
            var layer = hud.fContainers[hud.fContainers.Length - 1];
            if (artwork.container != layer) layer.AddChild(artwork);
            if (Typing) artwork.MoveToFront();
            float width = Mathf.Min(520f, Futile.screen.pixelWidth - Left * 2f);
            float bottom = AboveMeters(hud, Left + width);
            float height = Mathf.Max(22f, inputLabel.FontLineHeight + 3f);
            bool click = evt.type == EventType.MouseDown && evt.button == 0;
            if (Typing && MultipleHumans(humanMask) && click && GuiRect(Left, bottom,
                DraftOffset(Speaker, Menu.Remix.MixedUI.LabelTest.GetWidth(Identity(), false)), InputHeight).Contains(evt.mousePosition))
            { SwitchSpeaker(); Seats(game, solo); evt.Use(); }
            DrawFrame(inputFrame, Typing, bottom, width, InputHeight);
            avatar.isVisible = Typing && Speaker > 0;
            if (avatar.isVisible)
            {
                avatar.color = colors[Speaker];
                avatar.SetPosition(Left + Pad + 8f, bottom + InputHeight / 2f);
            }
            identity.isVisible = Typing;
            cursor.isVisible = composing && Time.unscaledTime % 1f < .65f;
            inputLabel.isVisible = composing;
            if (Typing)
            {
                string prefix = Identity();
                float offset = DraftOffset(Speaker, Menu.Remix.MixedUI.LabelTest.GetWidth(prefix, false));
                var field = GuiRect(Left + offset, bottom, width - offset - Pad, InputHeight);
                identity.text = prefix + (quick ? "  ◀  " + Menu.Remix.MixedUI.LabelTest.TrimText(
                    target == 0 ? "公屏" : Conversation.DisplayName(target), width - offset - 65, true, false) + "  ▶" : "");
                identity.SetPosition(Left + Pad + BodyIndent(Speaker, 0), bottom + InputHeight / 2f);
                if (quick && click && field.Contains(evt.mousePosition))
                { Navigate(1, 0); evt.Use(); }
                if (composing)
                {
                    int caret = ReadText(evt, field);
                    DrawDraft(Left + offset, bottom, width - offset - Pad, caret);
                }
                bottom += InputHeight + 4f;
            }
            int count = quick ? 3 : Picking ? recipientCount : 0;
            for (int i = 0; i < choices.Length; i++)
            {
                if (i >= count) { choices[i].Hide(); continue; }
                int slot = quick ? 0 : recipients[i];
                float y = bottom + (count - i) * height;
                string key = (quick ? "F" + (5 + i) : "P" + slot);
                float indent = BodyIndent(slot, Menu.Remix.MixedUI.LabelTest.GetWidth("> " + key, false)) + 8f;
                var line = new Line { slot = slot, name = (i == selected ? "> " : "  ") + key, indent = indent,
                    text = quick ? Phrases[i] : Menu.Remix.MixedUI.LabelTest.TrimText(Conversation.DisplayName(slot), width - indent - 2 * Pad, true, false) };
                choices[i].Show(line, colors[slot], y, width, height, 1f);
                if (click && GuiRect(Left, y - height, width, height).Contains(evt.mousePosition))
                { selected = i; Confirm(game, hub); evt.Use(); break; }
            }
            bottom += count * height;
            noticeLabel.isVisible = Time.unscaledTime < noticeUntil;
            if (noticeLabel.isVisible)
            {
                noticeLabel.text = "消息未发送，请检查收件人或正文。";
                noticeLabel.SetPosition(Left, bottom + height);
                bottom += height;
            }
            DrawHistory(hub, evt, bottom, width, height);
        }
    }

    internal sealed partial class Conversation
    {
        internal Reply HumanPost(int speaker, Player actor, bool dead, string text, bool quick)
        {
            lock (gate)
            {
                var frame = chatFrames[speaker == 0 ? 1 : speaker];
                if (frame == null) return new Reply { error = "chat_unavailable" };
                var human = new Observation { sessionMode = frame.sessionMode, slot = speaker, storySession = frame.storySession, epoch = frame.epoch,
                    room = actor == null || actor.room == null ? null : actor.room.abstractRoom.name,
                    tick = frame.tick, audibleSlots = dead || actor == null ? null : frame.audibleSlots };
                return Post(human, speaker, text, 0, quick, dead);
            }
        }
    }
}
