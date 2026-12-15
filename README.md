<!-- player-guide -->
# Rain World Slugchat · v0.1.0 Public Alpha

[下载安装包 · Download for Windows](https://github.com/chc-cyber/Rain-World-Slugchat/releases/tag/v0.1.0) · 请下载 Slugchat ZIP，GitHub 自动生成的 Source code 包不含编译好的插件。

Play Rain World alongside an AI companion via MCP, or watch an AI explore on its own. Requires Rain World, Downpour with Jolly Co-op, Python 3.11 and an MCP client. Back up your save before playing.

> 默认连接提供六个工具。要使用七工具模式，请为角色 MCP 进程设置 `SLUGCHAT_EXPERIMENTAL_OBSERVE=1` 并重启，确认列表中多出只读的 `observe`。使用 `wait_event(view="role")` 获取角色视图。

让 AI 在剧情里当 P2，和你一起找食物、赶在雨前回避难所。也可以让 AI 独自操控 P1。极端地形、主动救援和双 AI 通关仍在实验中。建议先备份存档，用空闲槽试玩。本次发行版本为 v0.1.0，Remix 里的 Slugchat 主插件沿用内部版本 0.4.9。

## Install and play

准备 Windows 版 Rain World、可启用 Jolly Co-op 的 Downpour、64 位 Python 3.11（含 py 和 pip），以及支持本地 stdio MCP、允许持续调用工具的 AI 客户端。模型账户及费用由客户端或服务商管理。首次安装依赖需要联网。

1. 从 Steam 的「管理 → 浏览本地文件」找到包含 RainWorld_Data 的游戏目录。退出游戏，把 ZIP 完整解压到自己可写的固定目录。
2. 将解压出的 `slugchat` 和 `slugchat-jolly-ai-ui` 两个文件夹并排复制到游戏的 `RainWorld_Data\StreamingAssets\mods`。确保每个文件夹下直接能看到 modinfo.json。升级前移走对应旧目录，勿混用不同发行包的插件和执行器。
3. 在 Remix 启用 Jolly Co-op、Slugchat、Slugchat Jolly AI Setup，应用并重启游戏。
4. 在解压目录的空白处右键打开 PowerShell。执行以下命令，最后一行按提示粘贴游戏目录路径（不加引号）。

```powershell
py -3.11 -m venv .\executor\.venv
.\executor\.venv\Scripts\python.exe -m pip install -r .\executor\requirements.txt
py -3.11 .\configure.py (Read-Host 'Rain World 游戏目录')
```

## Connect an MCP host

### Stdio configuration

把输出的 JSON 合并到 AI 客户端的 MCP 配置。已有 `mcpServers` 时只添加其中的 `slugchat` 条目。脚本只打印配置，不会修改客户端。移动解压目录后请重建虚拟环境并重新生成配置。若改过 BepInEx 的 Bridge.Port，把配置里的 SLUGCHAT_PORT 同步改为相同端口，默认 38472。

刷新 MCP 服务，核对基础工具 session、wait_event、set_intent、set_tactics、reply_chat 和 escape_hatch。请 AI 调用 `session(action="status")`，将 executor.startupSourceSha256 和 installedDll.sha256 分别与 manifest.json 的 executorSourceSha256 和 sha256 中的 slugchat/plugins/Slugchat.dll 比对。这里检查的是磁盘文件。若显示 missing，检查 SLUGCHAT_GAME_ROOT 是否指向游戏根目录。若不匹配，关闭游戏和旧执行器后重新安装同一包。

### 开始一轮

进入剧情的 Jolly 设置，加入 P1 和 P2，保留 P1 为人类。把下面这段发给 AI，等它加入后，在「AI 接入」确认“小雨”在线，返回 P2 玩家卡片，点「人类」切换到「AI · 小雨」，再进档。保持客户端会话运行。

> 请调用 session(action="join", display_name="小雨", profile="story:buddy")。等我分配席位，用 session(action="status") 确认自己是 P2。持续调用 wait_event(seconds=25)，每次带上上次返回的 cursor。收到 story_ready 后从最新 choices 选目标，用 set_intent 跟随 P1、觅食、雨前返棚。收到 pending_chat 先看 recent_chat，必要时用 reply_chat 回复，避免重复接话。遇到阻塞重新观察，按游戏回执报告结果。等我说退出时暂停并退席。

同伴可以自行探路、觅食或沿亲历路线返棚，也可以跟随你或原地等候。想分头行动时，直接在公屏说明目的地。AI 只能选择自己当前能确认的路线。回到棚内只表示到达，有人类参局时由玩家决定是否推进结算。

按 T 打开公屏，Enter 发送，**用 Tab 取消**。Esc 仍可能同时触发暂停或推进死亡结算。只有一个 AI 时直接说话即可。多人时默认广播，输入 `@` 可选人，也能直接写 `@P2 跟我来`。**点名仍然公开**，只有被点名的 AI 会立即收到提醒。打字时游戏继续运行。F2 或点击头像切换人类发言角色，滚轮翻看本次进档以来的聊天。

F5、F6、F7 分别喊“跟我来”“等一下”“回来”。按 F9 或手柄按钮 4 打开快捷菜单，左右选对象，上下选短语，Enter 或按钮 0 发送，按钮 1 取消。

### 旁观 AI 独行

猫头顶的思考动画约在等待决策 0.25 秒后出现。常驻 Codex 和 API 运行器在请求模型时上报状态，普通 MCP 直连按待处理的决策显示。快速回复和安静等待时可能看不到动画。

直连角色可以使用 `wait_event(view="compact", seconds=25)`，后续带上最新 `cursor`。空闲超时只返回简短状态时继续等，不能沿用旧编号。省略 `view` 仍返回完整快照。

剧情只加入 P1，在 P1 玩家卡片上把控制者切换为已连接的 AI。首次选择存档并进游戏仍由玩家操作。请勿让两个会话共用同一 profile。使用包含续局功能的同版插件和执行器时，可以把下面这段发给 AI。

> 调用 `session(action="join", display_name="小雨", profile="story:solo")`，等我把 P1 交给你。保持连接，串行调用 `wait_event(seconds=25)`，每次带上最新 cursor。收到 story_ready 后根据当下 choices 觅食、返棚和冬眠。独行收到 cycle_settlement 后，用这次返回的 cycle_offer 调用 `session(action="continue_cycle", cycle_offer=...)`。冬眠后继续下一周期，死亡后重试本周期。收到 requested 后等待新的 story_ready，丢弃旧候选。若只有暂停选项，继续读快照，等新的行动选项出现。出现 cycle_interrupted 时停下并报告原因。等我说退出时暂停并退席。

旁观聊天不影响续局。只要有人类玩家参局，结算由人类决定。多人全 AI 局沿用全部角色在线时的自动续局。常驻 Codex 独行默认续局，项目 API 独行启动器加 `-AutoContinue` 才会跨周期。

**被叼住时仍可能脱身。** 支持受制重试的版本中，只有独行 AI 在本体允许重试且连续被叼住满 60 秒游戏时间后，才会收到 `cycle_retry_available`。Agent 可以继续等，也可以用本次凭据调用 `session(action="abandon_cycle", cycle_offer=...)`，放弃当前尝试并承担游戏死亡后果。开启自动续局不会自动放弃活着的角色。

### 停止、断线和恢复

- 正常结束时让 AI 调用 `set_intent(kind="pause")`，等 settled=true，再调用 `session(action="leave")`。left 表示游戏已确认注销。回到 Jolly 玩家卡片把席位切回人类，检查手动输入。退席不会删除剧情身份。
- 如果客户端卡住、返回 unconfirmed 或不再响应，先暂停游戏，停止该 MCP 进程，回菜单检查席位并切回人类。not_registered 只说明本地未登记。无法确认时退出游戏并重启后检查，切勿假定已经交权。
- waiting_for_game 时检查游戏、模组和端口，保留当前进程等待重连。若已关闭进程，用相同 profile 重新 join，核实角色、席位和当前目标。若仍为 waiting_for_assignment，重新分配。重新获取事件和候选，勿重放旧编号或旧指令。

### 隐私与卸载

游戏桥只监听本机回环地址。MCP 客户端可能把游戏状态、角色与同伴消息、聊天文字和检索到的历史交给所选模型服务商。避免输入敏感信息，只使用信任的客户端，不要转发桥端口。模型密钥留在客户端，勿贴入聊天、日志或模组目录。

先退席、停掉 MCP 并从客户端移除 slugchat 条目。在 Remix 禁用两个 Slugchat 模组并应用，退出游戏后移走上述两个模组目录及解压目录。保留 Jolly Co-op 和游戏存档。

默认保留本地数据。若要清除，先备份，再单独处理下列项目。移除身份文件后原 profile 可能需要重新分配。

- `%LOCALAPPDATA%\Slugchat`（或自定义 SLUGCHAT_DATA_DIR）包含角色记忆、旅程和身份凭据。不要公开分享。旧版 journeys 可能在下次启动时重新导入。
- 游戏目录的 `BepInEx\config` 下仅处理 slugchat-agents.json、slugchat-memory、slugchat.cfg 和自行启用的 slugchat-frame-profile.csv。不要删除整个 config。
- 客户端聊天记录、服务商留存和个人备份需另行管理。
<!-- player-guide -->

## 本版验证范围

真人 P1 与 AI P2 完成第 20 到 21 周期的合作冬眠。AI 已实测独自探路、重新跟随和返棚。复杂地形仍可能卡住，尤其是 SU_A23 的蓄跳和杆顶支撑。本版尚未验证完整独行周期和全新环境安装。

## 从源码构建

在 Windows 上安装 Git、PowerShell 7 和 Python 3.11。克隆仓库并切换到 `v0.1.0`，确保游戏已安装并完成模组环境初始化。在干净的仓库根目录运行下列命令，将路径替换为实际游戏目录。

```powershell
python -B tools/package_alpha.py --game-root "D:\SteamLibrary\steamapps\common\Rain World"
```

产物在 `build/current/`。发行附件来自已验收的开发提交 `1ae3e61266e0385688554a5b467f762f4146eae8`，公开仓库保留对应的生产源码和构建脚本。自行构建时清单记录本次检出的 Git 提交。
