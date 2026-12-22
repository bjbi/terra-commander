# TerraCommander

**LLM 当上层指挥官，协议 Bot 当身体 —— 用自然语言指挥一个无头泰拉瑞亚玩家。**

> 非官方实验项目，只面向**你自己的私服 / 本地隔离测试服**。协议 Bot 会发送一些只有“客户端说了算”的包（见[诚实说明](#诚实说明与已知限制)），不要用于公共服务器、别人的服务器或任何不允许自动化的环境。

TerraCommander 把两件事拆开：

- **指挥官（Python）**：任何兼容 OpenAI Chat Completions 且支持 **tool calling** 的模型。它读结构化游戏状态，决定下一步调哪个工具，并在行动后核对结果。
- **身体（C# / .NET 9）**：一个**不启动游戏窗口、不用 tModLoader、不读写内存**的 Terraria 多人协议客户端。它用普通 TCP 连接本地/远程服务端，按协议收世界和实体数据，执行移动、挖矿、攻击、拾取、跟随等动作。

```
                        自然语言目标
                             │
                             ▼
                 ┌───────────────────────┐
                 │  CommanderAgent        │   Python: tool-calling loop
                 │  ChatCompletionsClient │◄──── OpenAI-compatible LLM
                 └──────────┬────────────┘
                            │ tools: observe / mine / attack / move / stop / …
                            │ stdin: "<name> <command>"    stdout: "STATE: {json}" + events
                            ▼
                 ┌───────────────────────┐
                 │  ProtocolBody          │   C# / .NET 9 headless Terraria client
                 │  (body/terraria-bot)   │   protocol Terraria329 (Terraria 1.4.6.2)
                 └──────────┬────────────┘
                            │ TCP 127.0.0.1:7777 (or your server)
                            ▼
                  Terraria 1.4.6.2 服务端（原版 dedicated 或 TShock）
```

## 特性

- **LLM 真正的工具调用循环**：`observe → 决策 → 执行 → wait/observe 验证 → stop → 汇报`，不是一次性生成命令。
- **身体与模型解耦**：LLM 只能看到 JSON 状态；身体进程挂掉/超时会返回明确错误；换模型只改环境变量。
- **零 Python 运行时依赖**：指挥层只用标准库（`urllib`、`subprocess`、`threading`），`pip install -e .` 即可。
- **状态丰富**：每 2 秒输出 `STATE:`，包含模式、像素/图块坐标、血量、背包、武器/盔甲、附近 NPC（类型/血量/偏移/距离）、附近玩家、附近掉落物、当前目标；另返回动作事件。
- **安全默认值**：`goto` 作弊传送工具默认不暴露，只有 `--allow-teleport` 才启用；所有工具带参数校验和边界检查。
- **可测**：内置单元测试（FakeBody + ScriptedLLM + 本地假 OpenAI HTTP 服务）以及可选的实机端到端冒烟测试。

## 已验证范围

在 **原版 TerrariaServer.exe 1.4.6.2（协议 `Terraria329`）**、无 TShock、隔离测试世界上实测通过：

- 协议登录、进入世界、读取世界区块 `TileSection`；
- `observe` 读取完整状态与附近实体；
- `say` 游戏内聊天；
- `mine down` 连续挖矿：坐标持续下降，断开重连读到的服务器方块数据也确认竖井被真实挖开；
- `wait` / `stop` 模式切换并回到 `idle`；
- 通过本地假 OpenAI 兼容 HTTP 服务跑通完整 CLI：`observe → say → mine → wait → observe → stop → wait → observe → final`。

**尚未在真实云端 LLM API 上跑过**（开发环境没有可用 API Key）；HTTP 客户端、工具循环与实机身体均已分别验证。换真实模型只需要一个支持 tool calling 的 OpenAI 兼容端点。

## 快速开始

### 1. 准备

- Windows 10/11（协议身体主要在 Windows 上开发测试）
- [.NET 9 SDK](https://dotnet.microsoft.com/download)（仅构建协议身体需要）
- Python 3.10+（开发用 3.12）
- 一个运行中的 Terraria **1.4.6.2** 服务端。建议先开一个**独立小世界**测试，不要拿主存档做第一次实验。
- 一个支持 Function/Tool Calling 的 OpenAI 兼容 LLM API（示例：DeepSeek、OpenAI 或本地网关）。

### 2. 构建协议身体

```powershell
dotnet build body/terraria-bot.csproj -c Release
```

如果 `dotnet` 不在 PATH，可以指定 SDK 路径：

```powershell
.\scripts\build_body.ps1 -Dotnet "C:\Program Files\dotnet\dotnet.exe"
# 或运行时传 --dotnet，或设置环境变量 TERRA_DOTNET
```

产物默认位于 `body/bin/Release/net9.0/terraria-bot.dll`（已加入 `.gitignore`，不提交二进制）。

### 3. 安装指挥层

```powershell
python -m pip install -e .
```

### 4. 配置 LLM

```powershell
Copy-Item .env.example .env
notepad .env
```

`.env` 示例：

```dotenv
TERRA_LLM_BASE_URL=https://api.deepseek.com
TERRA_LLM_MODEL=deepseek-chat
TERRA_LLM_API_KEY=sk-your-key
```

任何 OpenAI 兼容端点都可以（`--base-url` / `TERRA_LLM_BASE_URL`）。若不想用 `.env`，也可直接设置 `TERRA_LLM_*`、`OPENAI_API_KEY` 或 `DEEPSEEK_API_KEY` 环境变量；`.env` 已被 git 忽略，**不要把 Key 提交进仓库**。

### 5. 开始指挥

先确认服务端正在监听（默认 `127.0.0.1:7777`），然后：

```powershell
python -m terra_commander run "先观察状态，用中文向服务器打个招呼，然后向下挖一小段，最后停下并汇报你观察到的变化。" `
  --name Atlas --port 7777 --env-file .env --max-steps 12 --transcript runs/demo.json
```

预期终端会交错显示指挥官的每次工具调用和身体回执，最后输出 `=== final ===` 总结；`runs/demo.json` 保存完整 transcript（含每条消息和工具结果）便于复盘。

身体原始日志默认静音；加 `--verbose-body` 可在 stderr 看完整协议/动作日志。Ctrl+C 会中断指挥并让身体退出。

## 工具一览

| 工具 | 参数 | 作用 |
|---|---|---|
| `observe` | 无 | 读取最新 `STATE` + 自上次 `observe` 以来的事件（模式、坐标、血量、背包、附近 NPC/玩家/掉落等）。**先 observe，再行动。** |
| `mine` | `direction`: `down` / `left` / `right` / `down_left` / `down_right` | 开始连续挖矿。持续模式，直到 `stop` 或切换模式。 |
| `attack` | 无 | 开始自动索敌攻击（身体自带逻辑）。持续模式。**1.4.6.2 上实验性，见下。** |
| `walk` | 无 | 身体自动散步。持续模式。 |
| `move` | `direction`: `left`/`right`, `seconds`: 0.5–15 | 定向往一个方向走固定秒数（开环，可能被地形挡住）。 |
| `pickup` | 无 | 让身体游走拾取附近掉落物。持续模式。 |
| `follow` | `player`: 玩家名 | 跟随指定玩家。持续模式。 |
| `stop` | 无 | 立刻停止当前模式。任务完成、卡住或危险时必须调用。 |
| `say` | `message`: ≤240 字符单行 | 身体在游戏内发聊天。 |
| `wait` | `seconds`: 0.2–30 | 等待身体继续执行，然后返回更新后的快照与事件。启动持续模式后用 `wait` 再 `observe`。 |
| `goto` | `x`, `y` 像素 | **默认隐藏**；加 `--allow-teleport` 才暴露。客户端权威瞬移（作弊性质），只在自己私服测试用。 |

所有工具返回 JSON 字符串：成功 `{"ok": true, ...}`，失败 `{"ok": false, "error": "..."}`，模型能据此纠错。非法参数、未知工具、多余字段、身体断线都会转成错误回执而不是让进程崩溃。

## 如何验证一次任务

一次可靠的 Agent 运行通常长这样：

1. `observe` 看起点：坐标 `(x, y)`、`mode=idle`、血量、背包、附近实体。
2. 动作：如 `mine {"direction":"down"}`（立即返回“命令已发送”，**不代表完成**）。
3. `wait {"seconds":8}` → 返回 8 秒后的新快照/事件。
4. `observe` → 检查 `y` 是否增大、`mode`、事件里是否有挖掘记录。
5. `stop` → `wait {"seconds":2}` → `observe` 确认 `mode=idle`。
6. 汇报“做了什么 + 证据（坐标/模式/事件）+ 遗留问题”。

系统提示词已把这些规则写死给模型；`--transcript` 可核对模型是否真的按证据说话。

## 诚实说明与已知限制

这是一个 **MVP / 实验项目**，不是成熟的外挂或通用游戏 AI：

- **协议版本锁定**：身体握手串、包格式、部分 ID 针对 Terraria **1.4.6.2 / Terraria329**。其它版本需要改 `body/Program.cs` 并重新测试。
- **协议 Bot 不是普通原版客户端**：它继承自上游 `rfffggg/terraria-bot`，会发送客户端权威位置、`NpcStrike`、直接拾取/物品声明等非原版常规包；进服时还会声明一套默认装备（天顶剑、神圣套、药水、镐、材料等）。这在原版无 SSC 的私人服上能生效，在 TShock 严格反作弊/开启服务端角色时会受限或被拦。**仅限自己的私服。**
- **`attack` 战斗在 1.4.6.2 上未验证可靠**：上游逻辑依赖 NPC 更新/位置同步，升级协议号后实测出现过位置被误读成 `(0,0)`、日志无 `NpcStrike` 的情况。本仓库修了 `(0,0)` 误跳的守卫，但战斗链路仍需进一步调试；`observe → say → mine → stop` 是已验证路径。
- **`follow` / `move` / `walk` / `pickup` / `goto`**：部分继承自上游、部分只在隔离世界做了基础验证；复杂地形、水下、Boss、长时间稳定性、多人并发都未系统测试。`move` 是开环定时，可能撞墙原地踏步。
- **不是完整版游戏客户端**：没有合成、背包管理、商店、箱子、电路、钓鱼、Boss 策略等高层原语；LLM 只能组合现有动作工具。
- **LLM 费用与可靠性**：一条目标可能触发十几次模型请求；模型可能误解状态或工具回执。系统提示词降低了这种风险但不能消除。
- **没有真实云端 API 的端到端记录**：见上文“已验证范围”。
- 首次运行请备份服务器世界与角色存档，并使用**独立测试世界**；不要对主存档做未经监督的挖掘或战斗。

## 开发与测试

```powershell
# 离线单元测试：FakeBody / ScriptedLLM / 本地假 OpenAI HTTP 服务器
python -m unittest discover -s tests -t . -v

# 可选：对真实但不重要的 Terraria 1.4.6.2 测试服做端到端冒烟
$env:TERRA_LIVE_TEST = "1"
$env:TERRA_LIVE_PORT = "7778"          # 测试服端口
$env:TERRA_DOTNET = "D:\path\to\dotnet.exe"
python -m unittest tests.test_live_smoke -v
```

实机冒烟会真的让名为 `SmokeBot` 的协议角色进服说一句话、**向下挖矿 8 秒**并停止，所以务必只连**一次性测试世界**。

### 目录

```
body/                  C# .NET 9 协议 Bot（来自 rfffggg/terraria-bot，MIT，见 body/LICENSE.upstream）
  Program.cs           协议登录/世界地图/移动挖矿/状态输出（含 TerraCommander 本地修改）
  WorldMap.cs          TileSection 解压与地形解析
  TileTable.cs         tile 属性/是否阻挡等表
  PathFinder.cs        A* 寻路（上游遗留组件）
src/terra_commander/
  body.py              子进程封装：STATE/事件解析、命令 stdin、生命周期
  tools.py             工具 schema + 参数校验 + 到身体命令的映射
  llm.py               OpenAI 兼容 Chat Completions 客户端（重试/超时/错误）
  agent.py             CommanderAgent 工具调用循环 + 系统提示词
  cli.py               `terra-commander run` / `python -m terra_commander run`
tests/                 单元测试 + 可选实机冒烟
scripts/build_body.ps1 构建协议身体
```

## License

MIT（见 [`LICENSE`](LICENSE)）。`body/` 来自 `rfffggg/terraria-bot`（MIT），其原始许可保留在 [`body/LICENSE.upstream`](body/LICENSE.upstream)，修改说明见 [`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md)。Terraria 为 Re-Logic 的商标，本项目与 Re-Logic 及上游维护者无关。
