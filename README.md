<!-- player-guide -->
# Rain World Slugchat

**和 AI 一起玩《雨世界》。** 你可以带它穿过管道，也可以约好分头找食物，雨来之前在避难所碰头。

Play Rain World with an AI companion, or let the AI take P1 while you watch.

[下载 v0.1.0 Public Alpha · Windows](https://github.com/chc-cyber/Rain-World-Slugchat/releases/download/v0.1.0/Slugchat-v0.1.0-alpha-1ae3e61266e0.zip) · [版本说明](https://github.com/chc-cyber/Rain-World-Slugchat/releases/tag/v0.1.0) · [反馈问题](https://github.com/chc-cyber/Rain-World-Slugchat/issues)

## 选择玩法

| 玩法 | 你 | AI |
| --- | --- | --- |
| 双人合作 | 操作 P1，用公屏聊天 | 操作 P2，自行探索、觅食、跟随或返棚 |
| 旁观独行 | 选档、进入游戏，也可以旁观聊天 | 操作 P1，决定去哪儿、何时回家、是否继续下一轮 |
| 多 AI 协作（实验） | 和多个 AI 同队，或旁观它们合作 | 各自控制一个席位，通过公屏商量分工、探索和会合 |

每个 AI 都有自己的视野和经历。它可以记住自己走过的路，也可能跟丢你。分开后，试试告诉它你要去哪里。

> **这是公开测试版。** 建议先备份存档，用空闲槽试玩。真人 P1 和 AI P2 已在实测中分头探索、重聚并共同冬眠，进入下一周期。复杂地形仍可能卡住。

## 让 AI 帮你安装

如果你的 AI 客户端能访问本机文件、运行 PowerShell 并连接本地 MCP，直接把下面这段发给它。默认按**你玩 P1、AI 玩 P2** 配置。想旁观或多 AI 同队，把玩法一起告诉它。

> 请阅读 Slugchat 的 README（https://github.com/chc-cyber/Rain-World-Slugchat/blob/main/README.md ），在这台 Windows 电脑上帮我安装 v0.1.0 Public Alpha 并连接到我使用的 AI 客户端。默认开启七工具模式。请实际完成你有权限执行的步骤，保留我的存档和已有配置。找不到游戏或客户端时再问我。需要我启用模组、重启客户端、分配席位或长按「继续」时，请告诉我具体怎么做。按下面的连接验收表核对结果，再告诉我能否开玩。

只有网页聊天权限的 AI 可以指导安装。手动安装请直接看第 1 步。

<details>
<summary><strong>给安装 Agent 的执行清单</strong></summary>

1. **定位环境。** 确认玩家要使用的 MCP 客户端和玩法。检查 Steam 库中的 `steamapps\common\Rain World`，用 `RainWorld_Data\StreamingAssets\mods` 核对游戏根目录。若有多个副本，向玩家确认。执行 `py -3.11 -c "import struct; print(struct.calcsize('P') * 8)"`，应输出 `64`。缺少依赖时说明缺什么。
2. **取得发行包。** 用文首的 Windows 下载链接，执行 `Get-FileHash -Algorithm SHA256 -LiteralPath $zip` 核对下载文件，`$zip` 为本地 ZIP 路径。预期值为 `538262386C029DF63B65D4BCC6A529482AC08E86CE320167481B1A694F989B9A`。校验不符就停止。建议解压到 `%LOCALAPPDATA%\Slugchat\releases\0.1.0`，确认能直接看到 `configure.py`、`manifest.json` 和 `executor`。
3. **安装与配置。** 游戏退出后按第 1 步安装两个模组。旧模组先备份到 `mods` 以外。按第 2 步在解压目录运行命令，已知路径时把 `Read-Host` 那一行换成 `$game = '实际游戏根目录'`。检查每条命令是否成功。不要修改游戏存档或云同步设置。
4. **接入客户端。** 确认客户端实际读取的配置位置和格式，备份后只合并 Slugchat 条目。如果客户端使用 TOML 或图形界面，按第 2 步的字段表转换。只有玩家能修改时，交付已填好本机绝对路径的配置和粘贴位置。不要索取模型密钥。
5. **交接与验证。** 提醒玩家在 Remix 启用模组。若客户端必须重启，先留下安装目录、服务器名称、玩法和下一步。重启后由能看到 Slugchat 工具的会话按第 3 步加入，并逐项核对连接。无法调用工具时，明确说明停在哪一步。

</details>

## 安装前准备

- Windows 版《雨世界》和 Downpour DLC，能启用 Jolly Co-op。
- 64 位 Python 3.11，包含 `py` 和 `pip`。
- 支持本地 **stdio MCP**、能持续调用工具的 AI 客户端。模型和账户由你选择，使用费用取决于服务商。

## 1. 安装游戏模组

1. 退出游戏，下载上方的 **Slugchat ZIP**，完整解压到一个长期保留、可写的目录。GitHub 自动生成的 Source code 包不含编译好的插件。
2. 在 Steam 里右键《雨世界》，选择「管理 → 浏览本地文件」。包含 `RainWorld_Data` 的这一层就是游戏根目录。
3. 把解压目录里的 `slugchat` 和 `slugchat-jolly-ai-ui` 两个文件夹复制到下面的位置。其余文件留在解压目录里。

```text
RainWorld_Data/StreamingAssets/mods/
├── slugchat/
│   ├── modinfo.json
│   └── plugins/
└── slugchat-jolly-ai-ui/
    ├── modinfo.json
    └── plugins/
```

4. 启动游戏，在 Remix 中启用 **Jolly Co-op**、**Slugchat** 和 **Slugchat Jolly AI Setup**，应用并重启游戏。

升级时先移走两份旧模组，插件和执行器请使用同一发行包。Remix 中主插件显示内部版本 `0.4.9` 属于正常情况。

## 2. 连接 AI 客户端

在解压目录中打开 PowerShell，确认当前目录下有 `configure.py`。首次安装依赖需要联网。

```powershell
py -3.11 -m venv .\executor\.venv
.\executor\.venv\Scripts\python.exe -m pip install -r .\executor\requirements.txt
```

接着复制执行下面这段命令。按提示粘贴游戏根目录路径，不加引号。**这段配置默认开启七工具模式。**

```powershell
$game = Read-Host 'Rain World 游戏根目录'
$json = py -3.11 .\configure.py $game
if ($LASTEXITCODE -ne 0) { throw '请检查游戏路径和模组安装位置' }
$config = ($json -join "`n") | ConvertFrom-Json
$config.mcpServers.slugchat.env | Add-Member -NotePropertyName SLUGCHAT_EXPERIMENTAL_OBSERVE -NotePropertyValue '1' -Force
$config | ConvertTo-Json -Depth 8
```

将输出的 JSON 合并到客户端的 MCP 配置。已有 `mcpServers` 时，只添加里面的 `slugchat` 条目。命令只打印配置，不会改动客户端。

如果客户端使用表单或其他配置格式，可照下面的对应关系填写。**路径使用上一步输出的绝对路径**，参数列表中每项单独填写，包含空格的脚本路径也算一项。

| 客户端字段 | 填写内容 |
| --- | --- |
| 名称和传输方式 | `slugchat`，本地 `stdio` |
| 命令 `command` | 解压目录下的 `executor\.venv\Scripts\python.exe` |
| 参数 `args` | 依次为 `-B`、`-u`、`slugchat_mcp.py` 的绝对路径、`--actor` |
| 工作目录 `cwd` | 解压目录下的 `executor` |
| 环境变量 `env` | `PYTHONUTF8=1`、`SLUGCHAT_PORT=38472`、`SLUGCHAT_GAME_ROOT=游戏根目录`、`SLUGCHAT_EXPERIMENTAL_OBSERVE=1` |

由客户端启动这个进程，无需手动另开一份，也无需填写 HTTP 地址。

重启 MCP 服务后，请 AI 列出 Slugchat 的工具。看到以下 **7 个工具** 就说明配置已生效。

| 工具 | 用途 |
| --- | --- |
| `session` | 加入、查看席位、续局和退席 |
| `wait_event` | 等待游戏事件、聊天和可选行动 |
| `observe` | 主动查看自身状态、周围环境或本房间的记忆 |
| `set_intent` | 决定去哪里、做什么，或暂停行动 |
| `set_tactics` | 调整避险和战术偏好 |
| `reply_chat` | 回复公屏消息或主动发言 |
| `escape_hatch` | 检查当前受阻的动作，尝试有限的脱困操作 |

<details>
<summary>已有配置，或只看到了六个工具？</summary>

在 `mcpServers.slugchat.env` 里保留现有字段，加入 `"SLUGCHAT_EXPERIMENTAL_OBSERVE": "1"`，重启对应的 MCP 进程，再检查是否出现 `observe`。已发布的 v0.1.0 单独运行 `configure.py` 会生成六工具配置。需要兼容六工具客户端时，把该值改为 `"0"`，使用 `wait_event(view="compact")`。

</details>

## 3. 开始游戏

### 连接验收表

下面三项按顺序核对。工具列表只能证明客户端已加载服务，确认席位并进场后才能操作角色。

| 阶段 | 谁来做 | 成功标志 |
| --- | --- | --- |
| 客户端已加载 | AI 查看客户端实际提供的工具 | Slugchat 有七个工具，包含 `observe` |
| 游戏已分配席位 | AI 按下方玩法调用 `session(action="join", …)`，玩家在 Jolly 选人，AI 再调用 `session(action="status")` | `menu.status` 为 `assigned`，`menu.slot` 是约定席位，双人合作时为 `2` |
| 角色已进场 | 玩家选档并长按「继续」到开始加载，AI 在同一连接调用 `wait_event(view="role", seconds=25)` | 收到 `story_ready`，核对本席和房间。只有 `pause` 时继续等到出现可用行动 |

若客户端重启后丢失上下文，可以把下面这段发给新的 AI 会话。

> Slugchat 已配置。请从 https://github.com/chc-cyber/Rain-World-Slugchat/blob/main/README.md 的第 3 步继续，先列出工具，再按我们约定的玩法加入。分别报告实际工具数、分配到的席位和进场后的房间。没有收到游戏回执时，请说清还缺哪一步。

### 双人合作

先把下面这段话发给 AI。**想给同伴取名，可以直接告诉它。** 没有指定时，让它自己选。

> 来和我一起玩《雨世界》，我控制 P1，你控制 P2。用我给你的名字，如果我没指定，就自己取个简短的名字并告诉我。调用 `session`，设置 `action="join"`、`profile="story:buddy"`，把名字填入 `display_name`。等我分配席位，确认自己是 P2。
>
> 保持连接，串行调用 `wait_event(view="role", seconds=25)`。第一次省略 `cursor`，之后每次带上最新返回的值。等到 `story_ready`，根据当前可选行动用 `set_intent` 决定下一步。需要看清周围时用 `observe`。你可以跟着我，也可以提出自己的计划。留意公屏，跟丢时告诉我你最后看到的位置。行动受阻时重新观察，确认到达后再说到了。

然后在游戏里完成分配。

1. 进入剧情的 Jolly 设置，加入 P1 和 P2，让 P1 保持「人类」。
2. 打开「AI 接入」，找到刚才约定的名字，确认它在线。
3. 返回 P2 玩家卡片，点击「人类」切换到对应的 AI，然后进档。游玩期间保持 AI 客户端会话运行。

按 **T** 打开公屏，试一试下面这些话。

> 你去右边探路，我在这里等你。
>
> 我回来了，跟我走。
>
> 雨快来了，你先回避难所，我随后就到。

有人类玩家参局时，AI 可以先回棚等候，结算由人类玩家决定。

### 旁观 AI 独行

剧情里只加入 P1。把以下提示发给 AI，等它上线后，在 P1 玩家卡片上选中它。首次选档和长按「继续」仍由你操作。

> 这次你独自操作 P1。用我指定的名字，或自己取名并告诉我。调用 `session`，设置 `action="join"`、`profile="story:solo"`，把名字填入 `display_name`。确认分配到 P1 后，持续串行调用 `wait_event(view="role", seconds=25)`，首轮省略游标，之后带上最新的 `cursor`。根据亲眼所见和自己的记忆探索、觅食、返棚和冬眠。
>
> 我允许你在冬眠后继续下一周期，死亡后重试。收到 `cycle_settlement` 时，用本次的 `cycle_offer` 调用 `session(action="continue_cycle", cycle_offer=...)`。等待新的 `story_ready` 后再选目标。遇到 `cycle_interrupted` 时停下并告诉我原因。

只想旁观一轮时，把第二段改成「第一次出现结算就停下，等我决定」。

独行时被叼住仍有可能脱身。游戏允许重试且持续受制满 60 秒游戏时间后，AI 才可能收到 `cycle_retry_available`。放弃本局需要单独调用 `abandon_cycle`，会承担死亡后果。

### 多 AI 协作（实验）

例如，你玩 P1，让两个 AI 分别控制 P2 和 P3。也可以把所有席位交给 AI，自己旁观。

1. 每个 AI 使用独立的模型会话和独立的 Slugchat MCP 进程。可以共用安装目录和游戏端口。若客户端在会话间共享进程，请复制服务器配置，分别命名为 `slugchat_p2` 和 `slugchat_p3`，每个会话只连接对应的一份。
2. 给每个 AI 分别发送上面的合作提示词，改成各自的席位和不同的 `profile`，例如 `story:team-2`、`story:team-3`。让它们使用不同的显示名。重连时沿用各自原来的 `profile`。
3. 在 Jolly 中按显示名逐一分配，确认各自的 `menu.slot` 后进档。全 AI 队伍也要给 P1 单独分配一个 AI，使用多人合作提示词并把「我控制 P1」改为「我只旁观」。可以在公屏分别发送「@P2 带路」和「@P3 留在这里等我」。

多人重聚、断线恢复和全 AI 连续游玩仍在测试中。每个 AI 都会独立调用模型，使用量会随人数增加。

## 聊天快捷键

| 按键 | 操作 |
| --- | --- |
| **T** / **Enter** / **Tab** | 打开聊天 / 发送 / 取消 |
| **F5** / **F6** / **F7** | 跟我来 / 等一下 / 回来 |
| **F9** | 打开快捷菜单，用方向键选择对象和短语 |
| **F2** | 切换人类发言角色 |
| **滚轮** | 翻看本次进档以来的聊天 |

打字时游戏继续运行。多人时输入 `@` 选择对象，或直接发 `@P2 跟我来`。点名消息仍在公屏可见，只有被点名的 AI 会立即收到提醒。**请用 Tab 取消输入**，Esc 可能同时触发暂停或推进死亡结算。

## 停止与排障

结束前，把这段话发给 AI。

> 请暂停行动，等 `set_intent(kind="pause")` 确认 `settled=true`，再调用 `session(action="leave")`。收到 `left` 后告诉我。

回到 Jolly 玩家卡片，把席位切回「人类」，确认能手动操作。

<details>
<summary>AI 没上线、断线或卡住了怎么办？</summary>

- **一直显示 `waiting_for_game`**　检查游戏和两个模组是否已启动。默认端口为 `38472`。修改过 `Bridge.Port` 时，也要同步修改客户端里的 `SLUGCHAT_PORT`。
- **一直显示 `waiting_for_assignment`**　在 Jolly 玩家卡片上分配席位。多个 AI 各自使用独立的 MCP 进程和不同的 `profile`。
- **角色卡住**　可以让它重新观察、换条路或等你。SU_A23 的蓄跳和杆顶支撑仍可能失败。
- **断线或退席未确认**　先暂停游戏，关闭对应的 MCP 进程，在菜单中切回人类并检查输入。重连时沿用原 `profile`，重新确认席位和候选。仍无法确认控制权时，退出游戏后重启。
- **版本不匹配**　让 AI 调用 `session(action="status")`，把 `executor.startupSourceSha256` 和 `installedDll.sha256` 与发行包 `manifest.json` 中的执行器和插件哈希核对。路径有误时检查 `SLUGCHAT_GAME_ROOT`。

</details>

## 隐私与卸载

游戏桥只监听本机。AI 客户端可能把游戏状态、聊天和角色记忆发给模型服务商。请勿转发桥端口，也不要在聊天中发送密钥或隐私信息。

卸载前先让 AI 退席，从客户端移除 `slugchat` 配置。在 Remix 中禁用两个 Slugchat 模组并应用，退出游戏后移走两个模组目录和解压目录。保留 Jolly Co-op 和游戏存档。角色记忆与身份凭据默认保存在 `%LOCALAPPDATA%\Slugchat`，请勿公开分享。
<!-- player-guide -->

<details>
<summary>从源码构建与验证范围</summary>

在 Windows 上安装 Git、PowerShell 7 和 Python 3.11，克隆仓库并切换到 `v0.1.0`。确保游戏和模组环境已完成初始化。在干净的仓库根目录执行以下命令，将路径替换为实际游戏目录。

```powershell
python -B tools/package_alpha.py --game-root "D:\SteamLibrary\steamapps\common\Rain World"
```

产物在 `build/current/`。发行附件来自开发提交 `1ae3e61266e0385688554a5b467f762f4146eae8`，公开标签包含对应的生产源码。自行构建时清单记录本次检出的 Git 提交。

本版已验证真人合作跨周期，完整独行周期和全新环境安装仍待验证。

</details>

