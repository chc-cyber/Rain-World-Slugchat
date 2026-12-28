# Slugchat 更新记录

## [v0.2.1 · Public Alpha 2 维护更新](https://github.com/chc-cyber/Rain-World-Slugchat/releases/tag/v0.2.1)

- 选人菜单用「MCP 客户端」标注通过该接口加入的 AI。旧登记的角色仍用原来的名字和身份。
- 修复执行器状态中缺少源码校验值的问题。现在可以核对启动时、当前磁盘和玩家包清单里的版本。
- 公开源码的 Python 执行器移入 `executor/`，移除多带的旧版移动规划器。玩家包的目录、启动参数、游戏操作和存档格式保持不变。

## [v0.2.0 · Public Alpha 2](https://github.com/chc-cyber/Rain-World-Slugchat/releases/tag/v0.2.0)

### 安装与升级

- Windows x64 玩家包带独立运行环境。解压后双击安装，可选择 Codex、Antigravity 或 DeepSeek Harness，其他本地工具客户端可导出连接参数。
- 增加「检查连接」和可交给 AI 执行的安装指南。重启后可以继续检查，无需再次安装。
- Slugchat 与 Jolly AI 选人菜单共用一个模组目录。Remix 中的插件内部版本为 0.4.10。升级时保留旧下载目录，按同一备份编号回退。

### 和 AI 一起玩

- 角色使用 v2 的 `session`、`play`、`look`、`tactics` 和可选的 `manual_move`。一次 `play` 可以提交目标、发言并等待变化。旧版工具提示词请换成包内的 `3 开始游戏.txt`。
- AI 可以关注特定目标的出现，例如武器进入视野。探索时发现新出口或危险，也可以提前停下来重新决定。
- 改进拾取、放下、觅食，以及紧急避险后交还行动控制的处理。修正部分断线重连、结束对话后第一条行动被误拒的问题。
- 支持多个 AI 分席游玩。每只猫需要独立连接和不同的角色标识。聊天点名会提醒对应角色，内容仍在公屏可见。

### 已知限制

复杂地形和连续避险仍可能中断行动。多 AI 同队仍在测试，建议先用真人 P1 和 AI P2 试一局。安装自检可以检查本机文件、工具启动和游戏响应，实际入席与进房仍要在游戏中确认。

## [v0.1.0 · Public Alpha](https://github.com/chc-cyber/Rain-World-Slugchat/releases/tag/v0.1.0)

旧版使用两个模组目录和 v1 角色执行器。恢复旧版时按该版本包内说明操作，插件、执行器和启动配置一起恢复。
