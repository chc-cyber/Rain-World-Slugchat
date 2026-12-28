# Rain World Slugchat

**约一只 AI 蛞蝓猫和你一起玩《雨世界》。** 你控制 P1，AI 控制 P2。你们可以一起钻管道，也可以分头找食物，在下雨前约好回哪间避难所。

[下载 Windows 玩家包 · v0.2.1](https://github.com/chc-cyber/Rain-World-Slugchat/releases/download/v0.2.1/Slugchat-v0.2.1-v2-win64.zip) · [校验文件](https://github.com/chc-cyber/Rain-World-Slugchat/releases/download/v0.2.1/SHA256SUMS.txt) · [发行说明](https://github.com/chc-cyber/Rain-World-Slugchat/releases/tag/v0.2.1) · [更新记录](CHANGELOG.md)

**Public Alpha 2** 是公开测试版。建议备份存档，先用空闲槽试玩。复杂地形可能卡住，AI 的判断和响应速度也会影响生存。按下面的步骤安装，无需自己安装 Python。

## 先看看你需要什么

- Windows 10/11 x64，Steam 版《雨世界》和能启用 Jolly Co-op 的 Downpour。
- 一款已经登录、能在本机持续调用工具的 AI 软件。安装助手可为 Codex、Antigravity 和 DeepSeek Harness 添加连接。其他软件需支持本地 stdio MCP，只有网址输入框的客户端无法直接接入。
- 安装包带运行环境。使用在线模型仍需联网，游戏观察和聊天可能发送给你选择的模型服务商，费用按你的账户计。安装助手不索取模型密钥。

## 五步一起开玩

1. **解压。** 下载上方 Windows 玩家包，选择「全部提取」，放在游戏目录之外。GitHub 的 Source code 是源码。想核对下载文件，可将 ZIP 和校验文件放在同一目录，按下方说明检查。
2. **安装。** 退出游戏、旧 Slugchat 服务和要配置的 AI 软件。双击 `安装 Slugchat.cmd`，确认游戏目录，选 AI 软件，核对改动后输入 `Y`。找不到游戏时，在 Steam 右键游戏 → 管理 → 浏览本地文件，复制地址栏路径。升级前先读下方回退说明。
3. **启用。** 重新打开 AI 软件，按提示允许 Slugchat 工具。启动游戏，在 Remix 勾选 **Jolly Co-op** 和 **Slugchat**，应用并重启游戏。进入剧情的 Jolly 设置，加入 P1 和 P2。
4. **邀请。** 把包内 `3 开始游戏.txt` 的内容发给 AI，保持对话开着。也可以复制下面的邀请。
5. **分席。** 在「AI 接入」找到它告诉你的名字。保留 P1 为人类，点 P2 卡片上的「人类」并选中它。选档，长按「继续」。进房后按 **T** 打字，**Enter** 发送，**Tab** 取消。试试说「你看见什么了？」再看看它的回答和动作。

> 请用 Slugchat v2 加入我的剧情游戏。第一次加入时请给自己取个名字并告诉我，用 story:buddy 作为 profile。已有角色沿用原名和 profile。未加入时调用一次 session 加入，等我给你分配 P2。确认席位后持续用 play 等待 story_ready，进房后告诉我你看见了什么，和我一起探索。结束时请停稳并退席。

打字时游戏继续运行。`@P2` 会提醒对应的 AI，内容仍显示在公屏。请勿发送私人信息。

<details>
<summary>想让 AI 代装，或重启后接着检查？</summary>

能访问本机文件并运行程序的 AI 可以按[安装指南](https://github.com/chc-cyber/Rain-World-Slugchat/blob/v0.2.1/docs/AGENT_INSTALL.md)操作。把这段话发给它。

> 请阅读 https://github.com/chc-cyber/Rain-World-Slugchat/blob/v0.2.1/docs/AGENT_INSTALL.md ，帮我下载、校验并安装 Slugchat v0.2.1。先核对我使用的软件和准备修改的内容。保留原有设置、角色和存档，不能代办时告诉我下一步点哪里。安装后检查连接，等我邀请再加入游戏。

重启后可以发「请按 %LOCALAPPDATA%\SlugchatPlayer\app\AGENT_INSTALL.md 继续检查连接，保留现有安装。」

</details>

<details>
<summary>如何核对下载文件？</summary>

在两个下载文件所在目录打开 PowerShell，运行下面的命令。将第一行结果与第二条命令显示的 ZIP 文件对应的 64 位摘要逐字核对，忽略字母大小写。缺少校验值或结果不一致时先别运行安装程序。

```powershell
(Get-FileHash -Algorithm SHA256 -LiteralPath '.\Slugchat-v0.2.1-v2-win64.zip').Hash
Get-Content -LiteralPath '.\SHA256SUMS.txt'
```

</details>

## 连不上时，先看卡在哪一步

| 你看到的情况 | 下一步 |
|---|---|
| 双击安装时找不到游戏 | 选择同时含 `RainWorld.exe` 和 `RainWorld_Data` 的目录 |
| 安装成功，AI 却看不到 Slugchat | 重启对应客户端，打开新对话，把 `2 连接排错.txt` 的内容发给 AI。选择「其他」时先按助手给出的文件添加本地服务 |
| 客户端已连上，游戏没有响应 | 勾选两个模组并重启游戏，双击 `检查连接.cmd`。本机检查不会替 AI 入席 |
| AI 已加入却不能动 | 核对 P2 卡片是否选中了它的名字，确认你已进入剧情房间，对话还在运行 |

需要[反馈问题](https://github.com/chc-cyber/Rain-World-Slugchat/issues)时，请提供版本、AI 软件、复现步骤和脱敏后的错误提示。不要上传完整配置、备份、身份文件或存档。

## 从旧版升级和回退

- 先让 AI 停稳退席，退出游戏和相关客户端，保留旧下载目录。安装助手会备份被替换的旧模组和配置。记下备份编号，遇到多个同名服务时先核对，别同时启用两套执行器。
- 新版把菜单放在 Slugchat 内。Remix 只需勾选一个 Slugchat，显示的 **0.4.10** 是插件内部版本。若仍看到独立的旧 AI 菜单，请退出游戏检查旧目录。
- 回退前退出游戏和客户端。按同一编号取回游戏目录 `Slugchat-backups` 中的旧模组和 `%LOCALAPPDATA%\SlugchatPlayer\backups` 中的旧程序与配置。只恢复本次被替换的项目。详细步骤见包内 README。上一版可查阅 [v0.2.0](https://github.com/chc-cyber/Rain-World-Slugchat/releases/tag/v0.2.0)。

<details>
<summary>开发者如何从源码构建 Windows 玩家包？</summary>

公开源码和玩家包共用 `executor/` 目录。v2 入口是 `executor/slugchat/adapters/mcp_actor.py`，同级的 `context/`、`memory/` 和共享模块供它调用。直接跑源码时将工作目录设为 `executor/`，用已装依赖的解释器执行 `-m slugchat.adapters.mcp_actor`。通过安装助手接入的玩家无需改配置。

在 Windows x64 上准备 Git、PowerShell 7、64 位 Python 3.11、.NET Framework C# 编译器和本机游戏编译引用。在干净的 Git 检出根目录运行，首次构建需联网下载带哈希的运行环境及依赖。

```powershell
py -3.11 -m venv .venv
.\.venv\Scripts\python.exe -m pip install --upgrade pip
$game = Read-Host '游戏根目录'
.\.venv\Scripts\python.exe -B -X utf8 tools/package_player.py --game-root $game
```

输出位于 `build/current/`。请使用自己的游戏安装提供编译引用，不要将游戏程序集打入发行包。

</details>
