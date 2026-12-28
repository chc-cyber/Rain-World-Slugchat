using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using BepInEx;
using JollyCoop.JollyMenu;
using Menu;
using UnityEngine;

namespace Slugchat.JollyAi
{
    [BepInPlugin("slugchat.jolly.ai.ui.preview", "Slugchat Jolly AI Setup", "0.2.0")]
    [BepInDependency(HostModId)]
    public sealed class PreviewPlugin : BaseUnityPlugin
    {
        // Remix enables the containing mod. The menu keeps its own BepInEx GUID.
        private const string HostModId = "slugchat";
        private readonly ConditionalWeakTable<JollySetupDialog, JollyControls> dialogs =
            new ConditionalWeakTable<JollySetupDialog, JollyControls>();
        private IAgentRoster roster;
        private bool hooksActive;

        private void OnEnable()
        {
            var args = Environment.GetCommandLineArgs();
            if (Array.IndexOf(args, "-slugchat-jolly-ai-ui-off") >= 0) return;
            bool empty = Array.IndexOf(args, "-slugchat-jolly-ai-empty") >= 0;
            bool four = Array.IndexOf(args, "-slugchat-jolly-ai-four") >= 0;
            bool demo = empty || four || Array.IndexOf(args, "-slugchat-jolly-ai-demo") >= 0;
            roster = demo ? (IAgentRoster)new DemoRoster(empty, four) : new LiveRoster();
            On.JollyCoop.JollyMenu.JollySetupDialog.ctor += Setup;
            On.JollyCoop.JollyMenu.JollySetupDialog.Update += Update;
            On.JollyCoop.JollyMenu.JollySetupDialog.Singal += Signal;
            On.JollyCoop.JollyMenu.JollySetupDialog.UpdateInfoText += ReadInfo;
            hooksActive = true;
        }

        private void OnDisable()
        {
            if (!hooksActive) return;
            On.JollyCoop.JollyMenu.JollySetupDialog.ctor -= Setup;
            On.JollyCoop.JollyMenu.JollySetupDialog.Update -= Update;
            On.JollyCoop.JollyMenu.JollySetupDialog.Singal -= Signal;
            On.JollyCoop.JollyMenu.JollySetupDialog.UpdateInfoText -= ReadInfo;
            hooksActive = false;
        }

        private void Setup(On.JollyCoop.JollyMenu.JollySetupDialog.orig_ctor orig, JollySetupDialog dialog,
            SlugcatStats.Name slugcat, ProcessManager manager, Vector2 position)
        {
            orig(dialog, slugcat, manager, position);
            if (ModManager.JollyCoop && ModManager.ActiveMods.Exists(mod => mod.id == HostModId) &&
                dialog.slidingMenu != null && dialog.slidingMenu.controlsButton != null &&
                dialog.slidingMenu.playerSelector != null && dialog.slidingMenu.playerSelector.Length == 4)
                dialogs.Add(dialog, new JollyControls(dialog, roster));
        }

        private void Update(On.JollyCoop.JollyMenu.JollySetupDialog.orig_Update orig, JollySetupDialog dialog)
        {
            orig(dialog);
            JollyControls controls;
            if (dialogs.TryGetValue(dialog, out controls)) controls.Refresh();
        }

        private void Signal(On.JollyCoop.JollyMenu.JollySetupDialog.orig_Singal orig, JollySetupDialog dialog,
            MenuObject sender, string signal)
        {
            JollyControls controls;
            if (dialogs.TryGetValue(dialog, out controls) && controls.Handle(sender, signal)) return;
            orig(dialog, sender, signal);
        }

        private string ReadInfo(On.JollyCoop.JollyMenu.JollySetupDialog.orig_UpdateInfoText orig, JollySetupDialog dialog)
        {
            JollyControls controls;
            string detail = dialogs.TryGetValue(dialog, out controls) ? controls.Info() : null;
            return detail ?? orig(dialog);
        }
    }

    internal static class Labels
    {
        internal static string Text(Menu.Menu menu, string zh, string en)
        {
            return menu.CurrLang == InGameTranslator.LanguageID.Chinese ? zh : en;
        }

        internal static string Kind(Menu.Menu menu, AgentProfile agent)
        {
            if (agent.Kind == AgentKind.Mcp) return Text(menu, "MCP 客户端", "MCP client");
            if (agent.Kind == AgentKind.LocalCodex) return Text(menu, "本机 Codex", "Local Codex");
            if (agent.Kind == AgentKind.External) return Text(menu, "外部 Agent", "External agent");
            return Text(menu, "API 模型", "API model");
        }

        internal static string Name(Menu.Menu menu, AgentProfile agent)
        {
            return string.IsNullOrWhiteSpace(agent.Name)
                ? Text(menu, "已登记会话", "Registered session") : agent.Name;
        }

        internal static string State(Menu.Menu menu, AgentProfile agent)
        {
            switch (agent.State)
            {
                case AgentState.Online: return Text(menu, "已连接", "Connected");
                case AgentState.Waiting: return Text(menu, "待配置", "Needs setup");
                case AgentState.Configured: return Text(menu, "已配置 · 待测试", "Configured");
                default: return Text(menu, "离线", "Offline");
            }
        }

        internal static void Fit(MenuLabel label, string text, float maxWidth)
        {
            label.text = text;
            if (label.label.textRect.width <= maxWidth) return;
            int[] starts = StringInfo.ParseCombiningCharacters(text);
            int lo = 0, hi = starts.Length - 1;
            while (lo < hi)
            {
                int count = (lo + hi + 1) / 2;
                label.text = text.Substring(0, starts[count]) + "…";
                if (label.label.textRect.width <= maxWidth) lo = count;
                else hi = count - 1;
            }
            label.text = text.Substring(0, starts[lo]) + "…";
        }
    }

    internal sealed class JollyControls
    {
        private const string Open = "SLUGCHAT_AI_OPEN";
        private const string Cycle = "SLUGCHAT_AI_CYCLE";
        private const int Left = 0, Up = 1, Right = 2, Down = 3;
        private readonly JollySetupDialog dialog;
        private readonly IAgentRoster roster;
        private readonly SimpleButton entry;
        private readonly SimpleButton[] slotButtons = new SimpleButton[4];
        private readonly MenuObject[] previousAbove = new MenuObject[4], previousDown = new MenuObject[4];
        private readonly string[] written = new string[4];
        private int rejectedSlot = -1;
        private float rejectionUntil;

        internal JollyControls(JollySetupDialog dialog, IAgentRoster roster)
        {
            this.dialog = dialog;
            this.roster = roster;
            var menu = dialog.slidingMenu;
            var input = menu.controlsButton;
            float width = Mathf.Max(110, input.size.x);
            entry = new SimpleButton(dialog, menu, Labels.Text(dialog, "AI 接入", "AI Setup"), Open,
                new Vector2(input.pos.x - width - 8, input.pos.y), new Vector2(width, input.size.y));
            menu.subObjects.Add(entry);
            for (int slot = 0; slot < slotButtons.Length; slot++)
            {
                var card = menu.playerSelector[slot];
                SimpleButton color = card.colorConfig;
                // v1.11.8 removes the Color button outside Custom mode, so reserve its native row.
                Vector2 upper = color == null ? new Vector2(0, -71) : color.pos;
                Vector2 size = color == null ? new Vector2(100, 30) : color.size;
                var button = new SimpleButton(dialog, card, "", Cycle, upper - new Vector2(0, size.y + 6), size);
                card.subObjects.Add(button);
                slotButtons[slot] = button;
            }
            Refresh();
        }

        internal void Refresh()
        {
            roster.Refresh();
            var menu = dialog.slidingMenu;
            var input = menu.controlsButton;
            if (input.nextSelectable[Left] != entry)
            {
                var previous = input.nextSelectable[Left];
                entry.nextSelectable[Left] = previous == input ? null : previous;
                if (previous != null && previous != input && previous.nextSelectable[Right] == input)
                    previous.nextSelectable[Right] = entry;
                input.nextSelectable[Left] = entry;
            }
            entry.nextSelectable[Right] = input;
            entry.nextSelectable[Up] = input.nextSelectable[Up];
            entry.nextSelectable[Down] = input.nextSelectable[Down];

            for (int slot = 0; slot < slotButtons.Length; slot++)
                roster.SetJoined(slot, menu.playerSelector[slot].Joined);
            SimpleButton neighbor = null;
            for (int slot = 0; slot < slotButtons.Length; slot++)
            {
                var card = menu.playerSelector[slot];
                var button = slotButtons[slot];
                AgentProfile agent = roster.Selected(slot);
                bool enabled = card.Joined && roster.CanCycle(slot);
                string label = !card.Joined ? Labels.Text(dialog, "未启用", "Inactive") :
                    !roster.Ready ? Labels.Text(dialog, "暂不可用", "Unavailable") :
                    agent == null ? Labels.Text(dialog, "人类", "Human") : "AI · " + Labels.Name(dialog, agent);
                if (written[slot] != label)
                {
                    Labels.Fit(button.menuLabel, label, button.size.x - 12);
                    written[slot] = label;
                }
                button.buttonBehav.greyedOut = !enabled;
                MenuObject above = card.colorConfig ?? card.classButton;
                if (previousAbove[slot] != above || !enabled)
                {
                    if (previousAbove[slot] != null && previousAbove[slot].nextSelectable[Down] == button)
                        previousAbove[slot].nextSelectable[Down] = previousDown[slot];
                    previousAbove[slot] = null;
                }
                button.nextSelectable[Up] = above;
                button.nextSelectable[Left] = button.nextSelectable[Right] = null;
                if (!enabled) continue;
                if (above.nextSelectable[Down] != button)
                {
                    previousAbove[slot] = above;
                    previousDown[slot] = above.nextSelectable[Down];
                    above.nextSelectable[Down] = button;
                }
                button.nextSelectable[Down] = previousDown[slot] ?? entry;
                button.nextSelectable[Left] = neighbor;
                if (neighbor != null) neighbor.nextSelectable[Right] = button;
                neighbor = button;
            }
        }

        internal bool Handle(MenuObject sender, string signal)
        {
            if (signal == Open && sender == entry)
            {
                dialog.manager.ShowDialog(new RosterDialog(dialog.manager, roster));
                return true;
            }
            if (signal != Cycle) return false;
            int slot = Array.IndexOf(slotButtons, sender);
            if (slot < 0) return false;
            if (dialog.slidingMenu.playerSelector[slot].Joined && !roster.TryCycle(slot))
            {
                rejectedSlot = slot;
                rejectionUntil = Time.realtimeSinceStartup + 5f;
            }
            else rejectedSlot = -1;
            Refresh();
            return true;
        }

        internal string Info()
        {
            if (dialog.selectedObject == entry)
                return roster is DemoRoster
                    ? Labels.Text(dialog, "AI 接入预览 · 样例分配不会接管角色。", "AI Setup preview · assignments are samples.")
                    : Labels.Text(dialog, "查看已登记会话并编辑显示名称。", "View registered sessions and edit their display names.");
            int index = Array.IndexOf(slotButtons, dialog.selectedObject);
            if (index < 0) return null;
            if (index == rejectedSlot && Time.realtimeSinceStartup < rejectionUntil)
                return Labels.Text(dialog, "未能更换控制者。请检查会话连接、槽位占用或权限后再试。",
                    "Controller change rejected. Check connection, slot assignment or permission and try again.");
            if (!dialog.slidingMenu.playerSelector[index].Joined)
                return Labels.Text(dialog, "此玩家槽未启用。", "This player slot is inactive.");
            if (!roster.Ready) return Labels.Text(dialog, "无法读取 Slugchat 会话名单。", "The Slugchat registry is unavailable.");
            var agent = roster.Selected(index);
            if (agent == null)
                return roster.CanCycle(index) ? Labels.Text(dialog, "人类 · 确认可切换控制者", "Human · Confirm to cycle the controller")
                    : Labels.Text(dialog, "当前没有可分配的 AI。", "No AI is available for this slot.");
            int owner = roster.Owner(agent);
            string state = owner >= 0 && owner != index
                ? Labels.Text(dialog, "被其他玩家槽占用", "Assigned to another slot") + " P" + (owner + 1)
                : Labels.State(dialog, agent);
            return "P" + (index + 1) + " · " + Labels.Name(dialog, agent) + " · " + state;
        }
    }
}
