# 请 Agent 安装 Slugchat v0.2.1 · Public Alpha 2

适用 Windows x64、本机 Steam 游戏和已登录的本地工具客户端。玩家只发仓库链接且没有说明意图时，先确认要安装还是了解项目。收到安装请求后，在现有权限内完成下载、校验、安装、配置和检查，遇到确实需要玩家的步骤再交接。不要索取模型密钥、整份配置或身份文件。网页聊天没有本机执行权限时，带玩家走 README 的双击流程。

## 先判断进度

- 玩家说“继续检查”或刚重启客户端，直接跳到下方的「重启后继续」，不要再次安装。
- 识别玩家希望接入的客户端。模型名无法确定软件。只有目标不明确或有多个游戏副本时才询问。只改选定的客户端，保留存档、云同步、身份、记忆和其他服务。
- 正常安装前退出游戏，升级先让旧角色停稳退席并停用旧 Slugchat 服务。不要强制关闭正在运行本任务的客户端。若它锁定配置或退出会覆盖文件，改用解压目录的「安装 Slugchat.cmd」，交接给玩家在关闭客户端后运行。

## 获取并校验 v0.2.1 玩家包

从 [v0.2.1 发行页](https://github.com/chc-cyber/Rain-World-Slugchat/releases/tag/v0.2.1) 获取 [Slugchat-v0.2.1-v2-win64.zip](https://github.com/chc-cyber/Rain-World-Slugchat/releases/download/v0.2.1/Slugchat-v0.2.1-v2-win64.zip) 和 [SHA256SUMS.txt](https://github.com/chc-cyber/Rain-World-Slugchat/releases/download/v0.2.1/SHA256SUMS.txt)。已下载时可以复用该 ZIP。将 `$zip` 设为下载文件路径，运行 `(Get-FileHash -Algorithm SHA256 -LiteralPath $zip).Hash`，与校验文件中该 ZIP 对应的 64 位十六进制值完整比对，忽略大小写。文件缺失、摘要不唯一或不一致时停止。不要改用 latest、Source code、旧版或其他构建。若玩家明确提供本地测试包和预期哈希，仅在指定的测试范围内使用。

将校验通过的 ZIP 完整提取到新的可写目录，远离游戏 mods 和原安装目录。检查有 manifest.json、runtime、assistant、executor 和 slugchat。后续采用包内同版 AGENT_INSTALL.md。所有命令由 Agent 在本机运行。只用随包解释器，无需查找、安装、升级或删除玩家的 Python，也无需修改 PATH 或执行 pip。

## 预检和安装

在解压根目录运行。下面以 Codex 为例，按实际软件替换参数。

```powershell
$python = (Resolve-Path -LiteralPath '.\runtime\python.exe').Path
$setup = (Resolve-Path -LiteralPath '.\assistant\setup.py').Path
$target = @('--host', 'codex')
& $python -B -X utf8 $setup agent plan @target
```

| 客户端 | 目标参数 |
|---|---|
| Codex | `--host codex`，使用用户级 config.toml，支持 CODEX_HOME |
| Antigravity | `--host antigravity`，使用用户级 mcp_config.json，可在 MCP Servers 中点 Copy Config File Path 核对 |
| DeepSeek Harness | `--host deepseek --profile desktop`，本地 Web 服务用 web。按 DSH_HOME 下相应档的 cordis.patch.yml 合并 |
| 其他本地 stdio | `--host generic`，只导出 `%LOCALAPPDATA%\SlugchatPlayer\stdio.json`。在实际软件中导入或填写本地命令、参数、工作目录、环境和 90 秒工具超时，确认重载。不要把游戏端口填进网址框 |

唯一 Steam 副本自动选择。需要指定目录时追加 `$target += @('--game', $game)`，其中 $game 为含 RainWorld.exe 的绝对目录。宿主实际位置不同可追加 `$target += @('--config', $config)`，其中 $config 为对应文件的绝对路径。修正后重新预检。

只在退出码为 0、status 为 planned、发行版本为 `0.2.1` 时继续。向玩家简述所选宿主、现有模组、旧菜单、备份和配置变更。确认已有安装授权及必要的系统权限后使用同一组目标参数。不要重复要求已给出的授权。

```powershell
& $python -B -X utf8 $setup agent install --yes @target
```

退出码非零、未收到有效 JSON 或 status 为 blocked 时停止，按 next 处理当前问题，不要打印完整异常或覆盖其他配置。installed 表示本机已读回安装并独立握手，generic 仍须导入。记录版本、提交、宿主和备份编号。请勿把本地 installed.json 原文贴入聊天。Remix 中的 `0.4.10` 是插件内部版本。若能重载，直接重载并继续。否则将以下交接句留给玩家。

> 重新打开 AI 软件，在新会话发「请继续检查已安装的 Slugchat。读取 %LOCALAPPDATA%\SlugchatPlayer\app\AGENT_INSTALL.md，按重启后继续执行，保留现有安装和角色。」

## 重启后继续

无需下载目录。从固定位置启动新的检查进程。

```powershell
$app = Join-Path $env:LOCALAPPDATA 'SlugchatPlayer\app'
& (Join-Path $app 'runtime\python.exe') -B -X utf8 (Join-Path $app 'assistant\setup.py') agent resume
```

1. 检查退出码、status=checked 和 host。回执只指向最近一次所选宿主。核对当前会话实际加载的 Slugchat 工具和返回的 tools，忽略宿主前缀。应有 session、play、look、tactics，manual_move 按配置可选。出现 wait_event、缺工具或旧进程时先解决重载。plan 的 tools 是预期值，独立握手也无法证明当前 Agent 已加载。
2. bridge=no_response 时请玩家在 Remix 启用 Jolly Co-op 和 Slugchat，应用并重启游戏，再检查。responded 只说明游戏桥响应。clientTools、seat、story 的 pending 由当前会话另行核实。单纯安装和排错不调用 join，也不替玩家选档或分席。
3. 玩家邀请游玩后按「3 开始游戏.txt」行动。首次加入请给自己取名并告诉玩家，已有角色沿用原名和 profile。只加入一次，等真人保留 P1、为你分配 P2。核对 assigned 和实际席位，等待同一会话 story_ready 及房间观察，再根据动作回执报告结果。只说已验证的阶段和下一步。
