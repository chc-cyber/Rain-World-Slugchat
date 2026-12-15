using System;
using Menu;
using Menu.Remix;
using Menu.Remix.MixedUI;
using UnityEngine;

namespace Slugchat.JollyAi
{
    internal abstract class NativeAiDialog : Dialog
    {
        protected const int Left = 0, Up = 1, Right = 2, Down = 3;

        protected NativeAiDialog(ProcessManager manager, Vector2 dimensions) : base("", dimensions, manager)
        {
        }

        protected Page Surface { get { return pages[0]; } }
        protected string Text(string zh, string en) { return Labels.Text(this, zh, en); }

        protected SimpleButton Button(string text, string signal, float x, float y, float width)
        {
            var button = new SimpleButton(this, Surface, text, signal, pos + new Vector2(x, y),
                new Vector2(width, 30));
            Surface.subObjects.Add(button);
            return button;
        }

        protected MenuLabel Label(string text, float x, float y, float width, bool heading = false)
        {
            var label = new MenuLabel(this, Surface, text, pos + new Vector2(x, y),
                new Vector2(width, 27), heading);
            Surface.subObjects.Add(label);
            return label;
        }

        protected void Close() { manager.StopSideProcess(this); }

    }

    internal sealed class RosterDialog : NativeAiDialog
    {
        private const int PageSize = 5;
        private readonly IAgentRoster roster;
        private readonly DemoRoster demo;
        private readonly SimpleButton[] names = new SimpleButton[PageSize];
        private readonly MenuLabel[] kinds = new MenuLabel[PageSize], states = new MenuLabel[PageSize],
            slots = new MenuLabel[PageSize];
        private readonly SimpleButton codex, api, close, previous, next;
        private readonly MenuLabel empty, pager;
        private readonly string[] shownIds = new string[PageSize];
        private int listPage, revision = -1;

        internal RosterDialog(ProcessManager manager, IAgentRoster roster)
            : base(manager, new Vector2(760, 492))
        {
            this.roster = roster;
            demo = roster as DemoRoster;
            Label(Text("AI 接入", "AI Setup"), 30, 425, 700, true);
            Label(Text("显示名称", "Display name"), 30, 375, 255);
            Label(Text("接入方式", "Source"), 298, 375, 134);
            Label(Text("连接状态", "Status"), 438, 375, 178);
            Label(Text("分配", "Player"), 620, 375, 106);
            empty = Label("", 45, 234, 670);

            for (int i = 0; i < PageSize; i++)
            {
                float y = 334 - i * 42;
                names[i] = Button("", "ROW", 30, y, 255);
                kinds[i] = Label("", 298, y, 134);
                states[i] = Label("", 438, y, 178);
                slots[i] = Label("", 620, y, 106);
                if (i > 0) MutualVerticalButtonBind(names[i], names[i - 1]);
            }
            previous = Button(Text("上一页", "Previous"), "PREV", 313, 100, 100);
            next = Button(Text("下一页", "Next"), "NEXT", 470, 100, 100);
            pager = Label("", 417, 101, 48);
            close = Button(Text("返回", "Back"), "CLOSE", 602, 44, 128);
            if (demo != null)
            {
                codex = Button(Text("模拟连接 Codex", "Simulate Codex"), "CODEX", 30, 44, 164);
                api = Button(Text("添加 API 模型", "Add API model"), "API", 208, 44, 148);
                Label(Text("样例预览 · 分配只在本次预览中有效", "Sample preview · assignments stay in this preview"), 30, 12, 700);
                MutualHorizontalButtonBind(codex, api);
                MutualHorizontalButtonBind(api, close);
            }
            else
            {
                Label(Text("对已配置 Slugchat 的 Codex 说「连接雨世界」。",
                    "Ask a Codex session with Slugchat to connect to Rain World."), 30, 49, 545);
                Label(Text("会话出现后，回到玩家卡片分配 P1–P4。",
                    "When the session appears, assign it on a P1–P4 player card."), 30, 16, 545);
            }
            MutualHorizontalButtonBind(previous, next);
            previous.nextSelectable[Down] = api ?? close;
            next.nextSelectable[Down] = close;
            roster.Refresh();
            Refresh();
            selectedObject = names[0].buttonBehav.greyedOut ? codex ?? close : names[0];
        }

        public override void Update()
        {
            base.Update();
            roster.Refresh();
            if (roster.Revision != revision) Refresh();
        }

        private void Refresh()
        {
            revision = roster.Revision;
            var profiles = roster.Profiles;
            int lastPage = Math.Max(0, (profiles.Count - 1) / PageSize);
            listPage = Mathf.Clamp(listPage, 0, lastPage);
            empty.text = !roster.Ready
                ? Text("暂时无法读取名单。请检查 Slugchat 主模组是否支持会话登记。",
                    "The registry is unavailable. Check that the Slugchat game mod supports session registration.")
                : profiles.Count > 0 ? "" : demo != null
                    ? Text("暂无样例。可模拟连接 Codex 或添加 API 样例。", "No samples. Simulate Codex or add an API sample.")
                    : Text("暂无已登记会话。", "No sessions have registered yet.");
            for (int i = 0; i < PageSize; i++)
            {
                int index = listPage * PageSize + i;
                AgentProfile agent = index < profiles.Count ? profiles[index] : null;
                shownIds[i] = agent == null ? null : agent.Id;
                Vector2 anchor = pos + new Vector2(agent == null ? -3000 : 30, 334 - i * 42);
                if (names[i].pos != anchor) names[i].lastPos = names[i].pos = anchor;
                names[i].buttonBehav.greyedOut = agent == null;
                if (agent == null) { kinds[i].text = states[i].text = slots[i].text = ""; continue; }
                Labels.Fit(names[i].menuLabel, Labels.Name(this, agent), names[i].size.x - 12);
                kinds[i].text = Labels.Kind(this, agent);
                int owner = roster.Owner(agent);
                Labels.Fit(states[i], owner >= 0 && agent.State == AgentState.Offline
                    ? Text("离线 · 等待重连", "Offline · awaiting reconnection") : Labels.State(this, agent), 170);
                string seat = owner < 0 ? Text("未分配", "Unassigned") : "P" + (owner + 1) +
                    (roster.Joined(owner) ? Text(" · 占用", " · Assigned") : Text(" · 保留", " · Reserved"));
                Labels.Fit(slots[i], seat, 98);
                names[i].nextSelectable[Down] = index + 1 < profiles.Count && i + 1 < PageSize
                    ? (MenuObject)names[i + 1] : listPage < lastPage ? (MenuObject)next :
                        listPage > 0 ? (MenuObject)previous : codex ?? close;
            }
            pager.text = lastPage == 0 ? "" : (listPage + 1) + "/" + (lastPage + 1);
            previous.buttonBehav.greyedOut = listPage == 0;
            next.buttonBehav.greyedOut = listPage >= lastPage;
            var last = profiles.Count == 0 ? null : names[Math.Min(PageSize, profiles.Count - listPage * PageSize) - 1];
            close.nextSelectable[Up] = previous.nextSelectable[Up] = next.nextSelectable[Up] = last;
            if (demo != null) codex.nextSelectable[Up] = api.nextSelectable[Up] = last;
            var selected = selectedObject as SimpleButton;
            if (selected != null && selected.buttonBehav.greyedOut)
                selectedObject = last ?? codex ?? close;
        }

        private AgentProfile DisplayedAgent(MenuObject button)
        {
            int row = Array.IndexOf<MenuObject>(names, button);
            if (row < 0 || shownIds[row] == null) return null;
            foreach (var agent in roster.Profiles)
                if (agent.Id == shownIds[row]) return agent;
            return null;
        }

        public override void Singal(MenuObject sender, string signal)
        {
            switch (signal)
            {
                case "ROW":
                    roster.Refresh();
                    var agent = DisplayedAgent(sender);
                    if (agent != null) manager.ShowDialog(new AgentEditor(manager, roster, agent));
                    return;
                case "CODEX": if (demo != null) { demo.StartLocal(); Refresh(); } return;
                case "API": if (demo != null) manager.ShowDialog(new AgentEditor(manager, roster, null)); return;
                case "PREV": listPage--; Refresh(); return;
                case "NEXT": listPage++; Refresh(); return;
                case "CLOSE": Close(); return;
                default: base.Singal(sender, signal); return;
            }
        }

        public override string UpdateInfoText()
        {
            // Menu invokes this virtual method before the derived constructor sets the roster.
            if (roster == null) return "";
            var agent = DisplayedAgent(selectedObject);
            return agent == null ? base.UpdateInfoText() :
                Labels.Name(this, agent) + " · " + Labels.Kind(this, agent) + " · " + Labels.State(this, agent);
        }
    }

    internal sealed class AgentEditor : NativeAiDialog
    {
        private readonly IAgentRoster roster;
        private readonly DemoRoster demo;
        private readonly AgentProfile agent;
        private sealed class MenuFields : OptionInterface { }
        private readonly OptionInterface options = new MenuFields();
        private readonly MenuTabWrapper inputs;
        private readonly OpTextBox displayName, endpoint, model;
        private readonly MenuLabel notice;

        internal AgentEditor(ProcessManager manager, IAgentRoster roster, AgentProfile agent)
            : base(manager, new Vector2(650, 400))
        {
            this.roster = roster;
            demo = roster as DemoRoster;
            this.agent = agent;
            bool api = demo != null && (agent == null || agent.Kind == AgentKind.Api);
            Label(agent == null ? Text("添加 API 模型", "Add API model") : Text("编辑 Agent", "Edit agent"),
                27, 342, 596, true);
            if (agent != null)
            {
                var full = Label("", 25, 300, 600);
                Labels.Fit(full, Labels.Name(this, agent), 596);
                Label(Labels.Kind(this, agent) + " · " + Labels.State(this, agent), 25, 264, 600);
            }
            inputs = new MenuTabWrapper(this, Surface);
            Surface.subObjects.Add(inputs);
            UIelementWrapper nameField, endpointField = null, modelField = null;
            displayName = AddField("displayName", Text("显示名称", "Display name"), agent == null ? "" : agent.Name, 221, 64, out nameField);
            if (api)
            {
                endpoint = AddField("endpoint", Text("API 地址", "API endpoint"), agent == null ? "" : agent.Endpoint, 178, 128, out endpointField);
                model = AddField("model", Text("模型名", "Model"), agent == null ? "" : agent.Model, 135, 64, out modelField);
                MutualVerticalButtonBind(endpointField, nameField);
                MutualVerticalButtonBind(modelField, endpointField);
                Label(Text("凭据由本机接入服务管理", "Credentials are managed by the local service"), 27, 94, 596);
            }
            notice = Label("", 27, 61, 596);
            var cancel = Button(Text("取消", "Cancel"), "CANCEL", 286, 23, 95);
            var save = Button(Text("保存", "Save"), "SAVE", 516, 23, 106);
            if (api)
            {
                var test = Button(Text("检查样例", "Check sample"), "TEST", 391, 23, 115);
                MutualHorizontalButtonBind(cancel, test);
                MutualHorizontalButtonBind(test, save);
                test.nextSelectable[Up] = modelField;
            }
            else MutualHorizontalButtonBind(cancel, save);
            cancel.nextSelectable[Up] = save.nextSelectable[Up] = modelField ?? nameField;
            (modelField ?? nameField).nextSelectable[Down] = save;
            selectedObject = nameField;
        }

        private OpTextBox AddField(string key, string label, string value, float y, int maxLength, out UIelementWrapper wrapper)
        {
            Label(label, 30, y, 135);
            var cfg = options.config.Bind(key, value ?? "", (ConfigurableInfo)null);
            var field = new OpTextBox(cfg, pos + new Vector2(188, y), 427) {maxLength = maxLength};
            wrapper = new UIelementWrapper(inputs, field);
            return field;
        }

        public override string UpdateInfoText()
        {
            if (agent != null && selectedObject is UIelementWrapper) return Labels.Name(this, agent);
            return base.UpdateInfoText();
        }

        public override void Singal(MenuObject sender, string signal)
        {
            if (signal == "CANCEL") { Close(); return; }
            if (signal == "TEST")
            {
                notice.text = endpoint.value.Trim().Length == 0 || model.value.Trim().Length == 0
                    ? Text("请先填写地址和模型名。", "Enter both the endpoint and model name.")
                    : Text("样例字段已填写。本原型不发出网络请求。", "Sample fields filled. No network request was sent.");
                return;
            }
            if (signal == "SAVE")
            {
                if (string.IsNullOrWhiteSpace(displayName.value))
                {
                    notice.text = Text("请填写显示名称。", "Enter a display name.");
                    return;
                }
                if (agent == null) demo.AddApi(displayName.value, endpoint.value, model.value);
                else if (endpoint != null) demo.Save(agent, displayName.value, endpoint.value, model.value);
                else if (!roster.TryRename(agent.Id, displayName.value))
                {
                    Labels.Fit(notice, roster.Ready
                        ? Text("未保存。请检查会话、存储或权限后重试。",
                            "Not saved. Check the session, storage or permissions.")
                        : Text("未保存。暂时无法读取 Slugchat 会话名单。",
                            "Not saved. The Slugchat registry is unavailable."), 596);
                    return;
                }
                Close();
                return;
            }
            base.Singal(sender, signal);
        }
    }
}
