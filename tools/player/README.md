# Slugchat v0.2.0 Public Alpha 2 · 和第一只 AI 蛞蝓猫一起玩

准备 Windows 10/11 64 位 Steam 版《雨世界》、Downpour 的 Jolly Co-op，以及一个已登录、允许在电脑上运行工具的 AI 客户端。建议先备份存档，用空闲槽试玩。聊天和游戏观察可能发给你的模型服务商，费用沿用客户端账户。安装助手不需要密钥。

## 让你的 Agent 帮你安装

把下面这段话和项目链接发给能在本机运行程序的 Agent。

> 请阅读 https://github.com/chc-cyber/Rain-World-Slugchat/blob/v0.2.0/docs/AGENT_INSTALL.md ，在我的 Windows 电脑上核对 v0.2.0 玩家包，安装 Slugchat 并配置我使用的 AI 软件。保留原有配置、角色和存档。请实际完成你有权限执行的步骤，需要我操作时告诉我下一步。重启后请继续检查连接。

Agent 请读包内的 AGENT_INSTALL.md。安装后需要重启 AI 软件时，在新对话说「请按 %LOCALAPPDATA%\SlugchatPlayer\app\AGENT_INSTALL.md 继续检查连接」。只能聊天的 AI 可以按下面的流程带你操作。

## 自己安装，五步开玩

1. 从 [v0.2.0 发行页](https://github.com/chc-cyber/Rain-World-Slugchat/releases/tag/v0.2.0) 下载 `Slugchat-v0.2.0-v2-win64.zip` 和 `SHA256SUMS.txt`，跳过 Source code。在下载目录打开 PowerShell，运行 `Get-FileHash -Algorithm SHA256 -LiteralPath '.\Slugchat-v0.2.0-v2-win64.zip'`，核对同名文件的摘要。若缺失或不一致，请勿运行。右键 ZIP 选「全部提取」，放在游戏目录之外的空文件夹。运行环境已随包提供。电脑无需安装 Python，已有版本也不用改。
2. 退出游戏和旧 Slugchat 服务，关闭要配置的 AI 软件。双击 **安装 Slugchat.cmd**，确认游戏目录，选平时用的软件，核对改动后输入 Y。若找不到游戏，在 Steam 右键游戏 → 管理 → 浏览本地文件，复制地址栏路径。升级请保留旧下载目录。
3. 重新打开 AI 软件，按提示允许本地工具。启动游戏，在 Remix 勾选 **Jolly Co-op** 和 **Slugchat**，应用并重启游戏。只需一个 Slugchat，显示的 0.4.10 是插件内部版本。进入剧情的 Jolly 设置，加入 P1 和 P2。
4. 把 **3 开始游戏.txt** 发给 AI，保持这个会话开着。也可以复制下面的话。

> 请用 Slugchat v2 加入我的游戏。第一次加入时，请给自己取个名字并告诉我，加入时用 story:buddy 作为 profile。如果已有角色，请沿用原来的名字和 profile。尚未加入时只 join 一次，等我分给你 P2。确认席位后持续用 play 等待 story_ready，进场后告诉我你看见了什么，和我一起探索。没连上时告诉我下一步点哪里。

5. 在「AI 接入」找到 AI 刚告诉你的名字。保留 P1 为人类，点击 P2 卡片的「人类」，选中这个名字。选档，长按「继续」。按 T 说话，Enter 发送，Tab 取消。看到它在同一房间回答并行动就成功了。打字时游戏继续运行，点名消息也会出现在公屏。

## 连不上怎么办

双击 **检查连接.cmd**。解压目录可移走，长期入口在资源管理器地址栏输入 `%LOCALAPPDATA%\SlugchatPlayer\app`。安装时卡住用「1 安装协助」，进游戏后卡住用「2 连接排错」。本机检查不会替你入席。只看到网址框时改用支持本地工具的软件，别填游戏端口。

- Codex 请重启后开新会话，检查 MCP 列表。Antigravity 请点 Plugins → Installed → MCP Servers → ⋮ → Restart，顶部 Copy Config File Path 可找实际配置。DeepSeek Harness 桌面版选择 desktop，网页服务选 web，重启相应服务后再开对话。
- 若自动合并失败，先确认选择的文件。选「其他」会打开填好路径的 stdio.json。在客户端设置 → MCP → 添加本地服务，名称填 slugchat-v2，照抄 command、逐项 args、cwd 和 env，超时填 90 秒，保存后重载。已有同名项请编辑，先停用旧服务。不要覆盖整份设置。
- 结束时请 AI 停稳并退席，确认已离开，在 Jolly 切回人类。未确认时先暂停，关闭客户端，回菜单核对。

## 升级和回退

- 升级前先保留旧执行器所在的下载目录。退出旧服务，按上面的安装步骤操作，记下助手给出的备份编号。v0.1.0 的独立 AI 菜单会随旧模组一起移出加载目录，勿再手动装回。
- 回退前退出游戏和客户端。按助手给的同一备份编号，在游戏目录 Slugchat-backups 下找旧模组，在 `%LOCALAPPDATA%\SlugchatPlayer\backups` 下找旧 app、installed.json 和原配置。先移走本次替换的文件，再将有备份的项目放回原位。首次新增的客户端条目直接移除。若之后改过其他服务，只恢复 Slugchat 条目。v0.1.0 的旧版执行器仍在旧下载目录。将对应插件、执行器和配置一起恢复后再重启。请勿分享备份、配置或角色目录。
