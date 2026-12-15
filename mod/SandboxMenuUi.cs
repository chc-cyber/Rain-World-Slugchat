using System;
using System.Collections.Generic;
using Menu;
using Menu.Remix;
using Menu.Remix.MixedUI;
using UnityEngine;

namespace Slugchat
{
    internal sealed class SandboxMenuUi
    {
        private const string OpenSignal = "SLUGCHAT_SANDBOX_AGENTS";
        private const string SeatSignal = "SLUGCHAT_SANDBOX_SEAT";
        private static SandboxMenuUi active;
        private readonly MultiplayerMenu menu;
        private readonly SandboxButton[] seats = new SandboxButton[4];
        private SandboxButton access;
        private Dialog popup;
        private MenuAgentSnapshot snapshot;
        private SimpleButton approvedStart;
        private int refreshIn;
        private bool launchingGame;

        private SandboxMenuUi(MultiplayerMenu menu) { this.menu = menu; }

        internal static void Install()
        {
            On.Menu.MultiplayerMenu.ctor += Construct;
            On.Menu.MultiplayerMenu.Update += Update;
            On.Menu.MultiplayerMenu.Singal += Signal;
            On.Menu.MultiplayerMenu.ShutDownProcess += ShutDown;
        }

        internal static void Uninstall()
        {
            On.Menu.MultiplayerMenu.ctor -= Construct;
            On.Menu.MultiplayerMenu.Update -= Update;
            On.Menu.MultiplayerMenu.Singal -= Signal;
            On.Menu.MultiplayerMenu.ShutDownProcess -= ShutDown;
            if (active != null) active.Detach();
            active = null;
        }

        private static bool IsSandbox(MultiplayerMenu menu)
        { return menu.currentGameType == ArenaSetup.GameTypeID.Sandbox; }

        private static void Construct(On.Menu.MultiplayerMenu.orig_ctor orig, MultiplayerMenu menu, ProcessManager manager)
        {
            orig(menu, manager);
            Current(menu).Refresh();
        }

        private static void Update(On.Menu.MultiplayerMenu.orig_Update orig, MultiplayerMenu menu)
        {
            orig(menu);
            Current(menu).Refresh();
        }

        private static SandboxMenuUi Current(MultiplayerMenu menu)
        {
            if (active == null || active.menu != menu)
            {
                if (active != null) active.Detach();
                active = new SandboxMenuUi(menu);
            }
            return active;
        }

        private static void ShutDown(On.Menu.MultiplayerMenu.orig_ShutDownProcess orig, MultiplayerMenu menu)
        {
            if (active != null && active.menu == menu)
            {
                if (!active.launchingGame && MenuAgentRegistry.ActiveMode == MenuAgentRegistry.SandboxMode)
                    MenuAgentRegistry.SetActiveMode(MenuAgentRegistry.MenuMode);
                active.Detach();
                active = null;
            }
            orig(menu);
        }

        private static void Signal(On.Menu.MultiplayerMenu.orig_Singal orig, MultiplayerMenu menu, MenuObject sender, string message)
        {
            SandboxMenuUi ui = active;
            if (ui == null || ui.menu != menu || !IsSandbox(menu))
            {
                orig(menu, sender, message);
                return;
            }
            if (message == OpenSignal || message == SeatSignal)
            {
                if (ui.access != null && sender != null && !menu.GetFreezeMenuFunctions() && menu.nextGameType == menu.currentGameType)
                    ui.HandleButton(sender);
                return;
            }
            var start = sender as SimpleButton;
            if (start == null || start.signalText != message || (message != "PLAY!" && message != "RESUME"))
            {
                orig(menu, sender, message);
                return;
            }
            if (menu.nextGameType != menu.currentGameType || menu.GetFreezeMenuFunctions()) return;
            if (ui.approvedStart != start && ui.WarnAboutOfflineSeats(start)) return;
            ui.approvedStart = null;
            orig(menu, sender, message);
            ui.launchingGame = menu.manager.upcomingProcess == ProcessManager.ProcessID.Game;
        }

        private void Refresh()
        {
            if (menu.manager.upcomingProcess == ProcessManager.ProcessID.Game)
            {
                launchingGame = IsSandbox(menu);
                return;
            }
            if (!IsSandbox(menu))
            {
                Detach();
                MenuAgentRegistry.SetActiveMode(MenuAgentRegistry.MenuMode);
                return;
            }
            if (access == null) Attach();
            if (SyncJoined() || --refreshIn <= 0) SyncLabels();
            MenuAgentRegistry.SetActiveMode(MenuAgentRegistry.SandboxMode);
            if (approvedStart != null && !menu.GetFreezeMenuFunctions())
            {
                var start = approvedStart;
                if (menu.nextGameType == menu.currentGameType && !start.buttonBehav.greyedOut)
                    menu.Singal(start, start.signalText);
                approvedStart = null;
            }
        }

        private void Attach()
        {
            Page page = menu.pages[0];
            PlayerJoinButton first = menu.playerJoinButtons[0];
            access = new SandboxButton(menu, page, Local(menu, "AI Access", "AI 接入"), OpenSignal,
                first.pos + new Vector2(-6f, 111f), new Vector2(112f, 28f));
            for (int i = 0; i < seats.Length; i++)
                seats[i] = new SandboxButton(menu, page, "", SeatSignal,
                    menu.playerJoinButtons[i].pos + new Vector2(-6f, -72f), new Vector2(112f, 26f));
        }

        private void Detach()
        {
            approvedStart = null;
            if (popup != null && menu.manager.dialog == popup) menu.manager.StopSideProcess(popup);
            popup = null;
            if (access == null) return;
            Page page = menu.pages[0];
            bool restoreFocus = menu.selectedObject == access || (menu.selectedObject != null && Array.IndexOf(seats, menu.selectedObject) >= 0);
            Remove(page, access);
            access = null;
            for (int i = 0; i < seats.Length; i++)
            {
                Remove(page, seats[i]);
                seats[i] = null;
            }
            if (restoreFocus) menu.selectedObject = page.lastSelectedObject;
            snapshot = null;
        }

        private static void Remove(Page page, MenuObject button)
        {
            button.RemoveSprites();
            page.RemoveSubObject(button);
        }

        private bool SyncJoined()
        {
            bool[] joined = menu.GetArenaSetup.playersJoined;
            bool changed = snapshot == null;
            for (int i = 0; i < seats.Length; i++)
            {
                bool present = i < joined.Length && joined[i];
                changed |= snapshot != null && snapshot.slots[i].joined != present;
                MenuAgentRegistry.SetSandboxJoined(i + 1, present);
            }
            return changed;
        }

        private void SyncLabels()
        {
            refreshIn = 6;
            var current = MenuAgentRegistry.SandboxSnapshot();
            if (snapshot != null && snapshot.revision == current.revision) return;
            snapshot = current;
            for (int i = 0; i < seats.Length; i++)
            {
                var button = seats[i];
                var seat = snapshot.slots[i];
                button.buttonBehav.greyedOut = !seat.joined;
                if (!seat.joined && menu.selectedObject == button) menu.selectedObject = access;
                if (!seat.joined && button.page.lastSelectedObject == button) button.page.lastSelectedObject = access;
                var agent = FindAgent(snapshot, seat.agentId);
                string caption = Local(menu, "Human", "人类");
                if (agent != null)
                {
                    const string prefix = "AI (";
                    string tail = agent.status == "online" ? ")" : Local(menu, ", offline)", "，离线)");
                    float maxNameWidth = button.size.x - 12f - LabelTest.GetWidth(prefix + tail, false);
                    caption = prefix + LabelTest.TrimText(agent.name, maxNameWidth, true, false) + tail;
                }
                button.menuLabel.text = caption;
            }
        }

        private void HandleButton(MenuObject sender)
        {
            if (sender == access)
            {
                ShowRoster();
                return;
            }
            int index = Array.IndexOf(seats, sender);
            if (index < 0 || seats[index].buttonBehav.greyedOut) return;
            SyncJoined();
            var current = MenuAgentRegistry.SandboxSnapshot();
            var seat = current.slots[index];
            if (!seat.joined) return;
            string agentId = null;
            if (seat.agentId == null)
            {
                var available = Array.Find(current.agents, a => a.status == "online" && FindSeat(current, a.id) == null);
                if (available == null)
                {
                    ShowRoster();
                    return;
                }
                agentId = available.id;
            }
            if (!MenuAgentRegistry.AssignSandbox(seat.slot, agentId))
            {
                ShowRoster();
                return;
            }
            PlayPress(menu);
            SyncLabels();
        }

        private void ShowRoster()
        {
            PlayPress(menu);
            popup = new AgentDialog(this);
            menu.manager.ShowDialog(popup);
        }

        private bool WarnAboutOfflineSeats(SimpleButton start)
        {
            SyncJoined();
            var current = MenuAgentRegistry.SandboxSnapshot();
            var offline = new List<string>();
            foreach (var seat in current.slots)
            {
                var agent = FindAgent(current, seat.agentId);
                if (seat.joined && agent != null && agent.status != "online") offline.Add("P" + seat.slot);
            }
            if (offline.Count == 0) return false;
            string names = String.Join(", ", offline.ToArray());
            string message = Local(menu, "The AI assigned to {0} is offline.\nStart anyway?", "{0} 席位的 AI 已离线。\n仍要开局吗？");
            popup = new DialogConfirm(String.Format(message, names), new Vector2(500f, 180f), menu.manager,
                () => { if (active == this && IsSandbox(menu)) approvedStart = start; }, null);
            PlayPress(menu);
            menu.manager.ShowDialog(popup);
            return true;
        }

        private static MenuAgentPresence FindAgent(MenuAgentSnapshot current, string id)
        { return id == null ? null : Array.Find(current.agents, a => a.id == id); }

        private static MenuAgentSeat FindSeat(MenuAgentSnapshot current, string id)
        { return id == null ? null : Array.Find(current.slots, seat => seat.agentId == id); }

        private static string Local(Menu.Menu menu, string english, string chinese)
        { return menu.CurrLang == InGameTranslator.LanguageID.Chinese ? chinese : english; }

        private static void PlayPress(Menu.Menu menu)
        { menu.PlaySound(SoundID.MENU_Button_Standard_Button_Pressed); }

        private sealed class SandboxButton : SimpleButton
        {
            internal SandboxButton(Menu.Menu menu, Page page, string text, string signal, Vector2 pos, Vector2 size)
                : base(menu, page, text, signal, pos, size) { page.subObjects.Add(this); }

            public override bool CurrentlySelectableMouse { get { return !buttonBehav.greyedOut && base.CurrentlySelectableMouse; } }
            public override bool CurrentlySelectableNonMouse { get { return !buttonBehav.greyedOut && base.CurrentlySelectableNonMouse; } }
        }

        private sealed class AgentDialog : Dialog
        {
            private const int RowsPerPage = 5;
            private readonly SandboxMenuUi ui;
            private readonly SandboxButton[] rows = new SandboxButton[RowsPerPage];
            private readonly MenuLabel[] sources = new MenuLabel[RowsPerPage];
            private readonly MenuLabel[] statuses = new MenuLabel[RowsPerPage];
            private readonly MenuLabel[] assignments = new MenuLabel[RowsPerPage];
            private readonly SandboxButton[] seatButtons = new SandboxButton[4];
            private readonly MenuAgentPresence[] visible = new MenuAgentPresence[RowsPerPage];
            private readonly SandboxButton previous, next, save, close;
            private readonly MenuLabel pageLabel, empty, feedback;
            private readonly NameBox name;
            private string selectedId;
            private MenuAgentSnapshot snapshot;
            private int pageIndex, pageCount;

            internal AgentDialog(SandboxMenuUi ui) : base("", new Vector2(620f, 480f), ui.menu.manager)
            {
                this.ui = ui;
                Label(Local(this, "AI Access", "AI 接入"), 24, 424, 572, 32, true);
                Label(Local(this, "Agent", "名称"), 24, 390, 264, 25);
                Label(Local(this, "Source", "来源"), 294, 390, 85, 25);
                Label(Local(this, "Status", "状态"), 384, 390, 90, 25);
                Label(Local(this, "Seat", "席位"), 479, 390, 117, 25);
                for (int i = 0; i < RowsPerPage; i++)
                {
                    int y = RowY(i);
                    rows[i] = Button("", 24, y, 264);
                    sources[i] = Label("", 294, y, 85, 28);
                    statuses[i] = Label("", 384, y, 90, 28);
                    assignments[i] = Label("", 479, y, 117, 28);
                }
                empty = Label("", 24, RowY(0), 572, 28);
                previous = Button(Local(this, "Previous", "上一页"), 24, 181, 102);
                next = Button(Local(this, "Next", "下一页"), 494, 181, 102);
                pageLabel = Label("", 132, 181, 356, 28);
                for (int i = 0; i < seatButtons.Length; i++)
                    seatButtons[i] = Button("", 24 + i * 145, 128, 137);
                Label(Local(this, "Display name", "显示名称"), 24, 98, 440, 27);
                var tab = new MenuTabWrapper(this, dialogPage);
                dialogPage.subObjects.Add(tab);
                name = new NameBox(pos + new Vector2(24, 72));
                new UIelementWrapper(tab, name);
                save = Button(Local(this, "Rename", "改名"), 475, 71, 121);
                close = Button(Local(this, "Close", "关闭"), 486, 24, 110);
                feedback = Label("", 24, 24, 452, 28);
                feedback.label.color = MenuRGB(MenuColors.SaturatedGold);
                backObject = close;
                Refresh(ui.snapshot ?? MenuAgentRegistry.SandboxSnapshot(), true);
            }

            public override void Update()
            {
                if (active != ui || !IsSandbox(ui.menu))
                {
                    manager.StopSideProcess(this);
                    return;
                }
                Refresh(ui.snapshot ?? snapshot, false);
                base.Update();
            }

            public override void ShutDownProcess()
            {
                name.EndEditing();
                base.ShutDownProcess();
            }

            public override void Singal(MenuObject sender, string message)
            {
                var button = sender as SandboxButton;
                if (button == null || button.buttonBehav.greyedOut || active != ui || !IsSandbox(ui.menu)) return;
                PlayPress(this);
                if (button == close)
                {
                    manager.StopSideProcess(this);
                    return;
                }
                feedback.text = "";
                var oldRow = Array.IndexOf(rows, button);
                var chosen = oldRow >= 0 ? visible[oldRow] : null;
                ui.SyncJoined();
                var current = MenuAgentRegistry.SandboxSnapshot();
                if (button == previous || button == next)
                {
                    pageIndex += button == previous ? -1 : 1;
                    Select(null);
                }
                else if (chosen != null) Select(FindAgent(current, chosen.id));
                else if (button == save)
                {
                    bool renamed = MenuAgentRegistry.RenameSandbox(selectedId, name.value);
                    feedback.text = renamed ? Local(this, "Name updated.", "已更新名称。") :
                        Local(this, "Enter a display name of 1–64 characters.", "请输入 1–64 个字符的显示名称。");
                }
                else
                {
                    int index = Array.IndexOf(seatButtons, button);
                    if (index >= 0 && !ChangeSeat(current, index))
                        feedback.text = Local(this, "That seat or agent is no longer available.", "该席位或 AI 已不可用。");
                }
                ui.SyncLabels();
                Refresh(ui.snapshot, true);
            }

            private bool ChangeSeat(MenuAgentSnapshot current, int index)
            {
                var seat = current.slots[index];
                if (!seat.joined || selectedId == null) return false;
                if (seat.agentId == selectedId) return MenuAgentRegistry.AssignSandbox(seat.slot, null);
                return seat.agentId == null && FindSeat(current, selectedId) == null && MenuAgentRegistry.AssignSandbox(seat.slot, selectedId);
            }

            private void Select(MenuAgentPresence agent)
            {
                selectedId = agent == null ? null : agent.id;
                name.EndEditing();
                name.value = agent == null ? "" : agent.name;
            }

            private void Refresh(MenuAgentSnapshot current, bool force)
            {
                if (!force && current.revision == snapshot.revision) return;
                snapshot = current;
                var listed = Array.FindAll(current.agents, a => a.status == "online" || FindSeat(current, a.id) != null);
                pageCount = Math.Max(1, (listed.Length + RowsPerPage - 1) / RowsPerPage);
                pageIndex = Math.Max(0, Math.Min(pageIndex, pageCount - 1));
                var selected = Array.Find(listed, a => a.id == selectedId);
                if (selected == null && selectedId != null) Select(null);
                var selectedSeat = FindSeat(current, selectedId);
                for (int i = 0; i < RowsPerPage; i++)
                {
                    int index = pageIndex * RowsPerPage + i;
                    var agent = index < listed.Length ? listed[index] : null;
                    visible[i] = agent;
                    var assigned = agent == null ? null : FindSeat(current, agent.id);
                    rows[i].buttonBehav.greyedOut = agent == null;
                    rows[i].lastPos = rows[i].pos = pos + new Vector2(24, agent == null ? -1000 : RowY(i));
                    rows[i].menuLabel.text = agent == null ? "" : LabelTest.TrimText(agent.name, 246f, true, false);
                    rows[i].labelColor = MenuColor(agent != null && agent.id == selectedId ? MenuColors.SaturatedGold : MenuColors.White);
                    sources[i].text = agent == null ? "" : agent.source.ToUpperInvariant();
                    statuses[i].text = agent == null ? "" : agent.status == "online" ? Local(this, "Online", "在线") : Local(this, "Offline", "离线");
                    assignments[i].text = agent == null ? "" : assigned == null ? Local(this, "Unassigned", "未分配") :
                        "P" + assigned.slot + (assigned.joined ? "" : Local(this, " (absent)", "（未加入）"));
                }
                empty.text = listed.Length == 0 ? Local(this, "No AI agents connected.", "当前没有 AI 接入。") : "";
                pageLabel.text = pageCount > 1 ? (pageIndex + 1) + " / " + pageCount : "";
                previous.buttonBehav.greyedOut = pageIndex == 0;
                next.buttonBehav.greyedOut = pageIndex + 1 == pageCount;
                name.greyedOut = save.buttonBehav.greyedOut = selected == null;
                for (int i = 0; i < seatButtons.Length; i++)
                {
                    var seat = current.slots[i];
                    bool assigned = selectedId != null && seat.agentId == selectedId;
                    bool available = selected != null && selected.status == "online" && selectedSeat == null && seat.agentId == null;
                    seatButtons[i].menuLabel.text = assigned ? Local(this, "Unbind P", "解绑 P") + seat.slot : Local(this, "Bind P", "绑定 P") + seat.slot;
                    seatButtons[i].buttonBehav.greyedOut = !seat.joined || (!assigned && !available);
                }
                var button = selectedObject as SandboxButton;
                if (button != null && button.buttonBehav.greyedOut) selectedObject = close;
            }

            private static int RowY(int index) { return 358 - index * 34; }

            private SandboxButton Button(string text, int x, int y, int width)
            { return new SandboxButton(this, dialogPage, text, "SLUGCHAT_SANDBOX_DIALOG", pos + new Vector2(x, y), new Vector2(width, 28)); }

            private MenuLabel Label(string text, int x, int y, int width, int height, bool big = false)
            {
                var label = new MenuLabel(this, dialogPage, text, pos + new Vector2(x, y), new Vector2(width, height), big);
                dialogPage.subObjects.Add(label);
                return label;
            }
        }

        private sealed class NameBox : OpTextBox
        {
            internal NameBox(Vector2 pos) : base(new Configurable<string>("", ConfigurableInfo.Empty), pos, 440f)
            {
                allowSpace = true;
                maxLength = 64;
            }

            // Preserve registered Unicode display names within the native text field.
            public override string value
            {
                get { return base.value; }
                set
                {
                    if (value == null || value.Length > maxLength || value == base.value) return;
                    foreach (char ch in value) if (Char.IsControl(ch)) return;
                    ForceValue(value);
                    Change();
                }
            }

            internal void EndEditing() { _KeyboardOn = false; }

            protected override void Change()
            {
                base.Change();
                float displayWidth = size.x - 14f;
                if (_curTextWidth <= displayWidth) return;
                string text = value;
                int start = 0;
                do
                {
                    start += Char.IsSurrogatePair(text, start) ? 2 : 1;
                    label.text = "…" + text.Substring(start);
                    _curTextWidth = LabelTest.GetWidth(label.text, false);
                } while (_curTextWidth > displayWidth && start < text.Length);
            }
        }
    }
}
