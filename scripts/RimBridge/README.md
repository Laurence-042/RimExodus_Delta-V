# 官方桥接测试与性能基线（1.7）

本入口把实际通过的 `full-combat-05` 流程整理为 PowerShell 测试脚本，经官方 GABS HTTP MCP 调用 RimBridgeServer。它不包含游戏宿主、测试 Mod、账户／ACL 管理、CIM 身份门禁或游戏目录副本。源码／配置变更仍按仓库审批要求执行；构建入口是 `just build`，本脚本测试已经部署的开发版本，不自动构建或切换代码。

## 安装与运行环境

- Windows 交互式桌面、PowerShell 7、RimWorld 1.7、当前 Delta-V／REF 开发版、Harmony 和官方 RimBridgeServer。需要可用图形设备；不要把游戏测试 runner 当作无桌面的 Windows 服务运行。
- 使用现有官方 GABS 发行版。按 [AI client setup](https://github.com/pardeike/GABS/blob/main/docs/AI_CLIENT_SETUP.md) 配置 `rimworld` 的 DirectPath、游戏工作目录和参数。GABS 游戏配置及密钥留在忽略目录，不提交；仓库中的 Codex 客户端接入配置见下节。
- 专用 userdata 与 TEMP/TMP 放在工作区 `Source/obj/RimBridge/`。测试配置使用已确认的个人配置副本并启用 RimBridgeServer；刷新配置只复制 Config，个人源目录只读，不复制存档、Mod 或游戏安装目录。运行中的会话不刷新配置。
- 双船场景读取 Delta-V 开发调试设置。当前已验证双方 `Special/MotherShip.xml`、距离 165 格。smoke／单步项使用现有 Combat／Performance 开关；高速项按下方明确的临时日志方案先验证发射、再只保留性能汇总，并记录及恢复原设置。脚本不修改场景配置；详细诊断日志对耗时的影响须单独报告。
- 原版早期 `Player.log` 允许仍写默认用户目录。`-PlayerLog` 指定实际日志路径，不能把旧文件或其他游戏实例的日志当成本轮数据。

在独立终端启动官方 HTTP 服务（整个测试批次及人工排障期间保持运行）：

```powershell
& '<官方工具目录>/gabs.exe' server --configDir '<工作区>/Source/obj/RimBridge/gabs' --http localhost:8080
```

服务由外部环境保持生命周期，测试脚本不结束它。不要让聊天 STDIO 服务和 CI 服务同时操作同一个游戏；不使用强制接管。HTTP 端点仅绑定本机。配置了 `apiKey` 时，把对应值放入进程环境 `GABS_API_KEY`，脚本使用 Bearer 头且不记录该头。[官方 HTTP 与认证说明](https://github.com/pardeike/GABS/blob/main/docs/ADVANCED_USAGE.md)

## Codex 项目配置（STDIO）

仓库提交的 [`.codex/config.toml`](../../.codex/config.toml) 为 Codex 注册 `gabs` MCP 服务，使用官方 GABS 的 STDIO 接入。它只描述客户端如何启动桥接服务，不属于 Mod 运行资源，也不包含游戏存档或密钥。

| 字段 | 用途 |
| --- | --- |
| `command` | 官方 `gabs.exe` 的绝对路径；当前使用本机已安装的 1.1.3 发行版 |
| `args` | 执行 `server`，由 `--configDir` 指向 `Source/obj/RimBridge/gabs` 下的本地 GABS 配置 |
| `cwd` | 服务工作目录 `Source/obj/RimBridge` |
| `env.TEMP` / `env.TMP` | 服务临时文件目录 `Source/obj/RimBridge/temp` |

这份配置保留维护者当前 Windows 工作区的绝对路径。换机、移动仓库或更换 GABS 安装目录后，须按实际位置调整上述字段，并准备对应目录与本地游戏配置；克隆仓库不会下载 GABS 或生成这些运行数据。`Source/obj/` 已由 Git 忽略，工具二进制、游戏配置、密钥、临时文件与测试日志不随客户端配置提交。

聊天 STDIO 接入与上面的独立 HTTP 测试服务共用官方工具，但不能同时操作同一个游戏。配置服务不构成启动或操作游戏的授权；游戏操作仍须用户当次明确要求。配置语法和路径检查只能证明本地配置有效，不能代替客户端连接、游戏桥接和交火验收。

## 命令

本地测试默认直接执行下述脚本。用户引用 `.github/workflows/rimworld-benchmark.yml` 时，按其中相同步骤在当前开发工作树执行，不查询 GitHub、不 dispatch，也不把远端是否注册该工作流作为本地测试的前置条件；只有明确要求远端 CI 时才使用 GitHub Actions。

```powershell
# 无游戏检查，不需要 GABS 或游戏进程。
pwsh -NoProfile -File scripts/RimBridge/check.ps1

# 一个会话依次跑多个项目；只在全部成功后关闭本次启动的游戏。
./scripts/RimBridge/run.ps1 -Endpoint http://localhost:8080/mcp -GameId rimworld `
  -Tests smoke,baseline-3600,baseline-10800 `
  -OutputDirectory Source/obj/RimBridge/logs/b0-round-01 `
  -PlayerLog '<原版 Logs/Player.log>' -LaunchLog '<GABS 配置目录>/rimworld/launch.log'

# 人工排障：成功后也保留实例。已运行的实例默认复用，脚本不关闭借用实例。
./scripts/RimBridge/run.ps1 -Tests smoke -KeepOpen

# 所有告警都交人工审阅，禁用已知文字错误自动确认。
./scripts/RimBridge/run.ps1 -Tests smoke -KeepOpen -ReviewAllAttention

# 离线重新汇总；只读原始文件，返回 PowerShell 对象。
./scripts/RimBridge/summarize.ps1 -RunDirectory Source/obj/RimBridge/logs/b0-round-01
```

选择测试会重建开发双船场景，不能在需要保留的日常存档现场直接运行。失败后不要直接重跑整个列表：先通过官方 MCP 检查现场，决定继续哪个动作或明确开始新测量。脚本不自动重试已执行的变更调用。

## 会话与告警

1. `games_status`；需要时一次 `games_start(timeout=300)`，后台加载只观察状态，不重复启动；已有未连接实例走官方 `games_connect`。
2. 官方工具发现与参数说明写入调用记录。处于主菜单时 `start_debug_game_ready(readiness=playable, timeoutMs=180000, pauseIfNeeded=true)`。
3. 查询 attention，再搜索 Delta-V 调试动作，使用返回的稳定路径。生成双船后等待原版 long event 完成，并用现有 universe dump 确认新地图上两船实际存在；执行正常 `Player ship: arm weapons`。
4. 每个测试推进并暂停；测试之间重建场景，共用同一个游戏进程。
5. 保存证据并汇总。只有全部成功且实例由本批启动、未指定 `KeepOpen` 时，外层调用一次 `games_stop`；测试项和异常收尾没有停止／强杀功能。

收到 `blocked_by_attention` 时，先 `games_get_attention`，读取诊断游标之后的完整日志和 `get_bridge_status`。仅当完整证据均属于已调查的 `DeityTypeMaker_RatkinKingdom/r_deityType/memeConcept` 文字生成错误及其同调用链的英文回退错误，且游戏已 playable、无 long event，才确认该 attention。未知错误、fatal、证据不足或混合错误均返回退出码 2 和 `needs-review`，保留实例。确认后仅重试官方标明 `executed=false` 的那次调用一次；新告警不无限确认。

人工处理继续用官方 `games_get_attention → 诊断 → games_ack_attention → 被拦截调用`。确认告警不会重新启动游戏，也不是证明错误已修复。[官方恢复流程](https://github.com/pardeike/GABS/blob/main/docs/INTEGRATION.md#attention-aware-bridges)

已确认的其他 Mod 神祇文本生成问题（包括 `DeityTypeMakerCorunan` 的 `r_deityType/memeConcept` 及同调用链英文回退错误）不应阻塞 Delta-V 性能测试。脚本未自动识别时，核对完整日志仅含这类错误且游戏已 playable、无 long event 后，经官方 attention 确认继续当前实例；不重启游戏，也不将其他错误一并放行。

默认启动预算 300 秒，首个测试含原版开局等待，单项测试 330 秒，成功批次退出预算 30 秒。`StartupSeconds/TestSeconds/ExitSeconds` 可明确配置；耗尽时记录现场，不自动加时或关游戏。工具自身的有限等待保留，不额外设置进程寿命定时器。

## 测试覆盖与指标边界

高速吞吐使用 `-Tests throughput-15,throughput-60,throughput-180`：官方 `play_for` 让正常 TickManager 按 Ultrafast 运行 15/60/180 秒后暂停，`forceRequestedSpeed=true` 抑制强制普通速度，启用 UltraSpeedBoost。15 秒先确认真实 tick 增量、时间及 tick/frame；后两项预热 600 tick 后重建场景。结果保留完整工具返回、请求速度、调用墙钟时间与实际 tick/调用秒（包含通信开销）；精确运行 TPS 优先使用工具内部运行时长计算并与 Performance 窗口核对。

1.7 boost 名义倍率 20000，不再受 60 TPS 或单帧单 tick 限制，但保留原版每帧约 45.45 ms tick 时间预算及完整绘制/帧末流程；不是删除所有引擎限制。固定实时时长的推进量不同，必须结合实际 tick、交火活跃期、发射和碰撞统计比较，未固定种子不能称严格同输入 A/B。旧 baseline 项仍只用于单步观测，其 3600 tick 用时不能作为最大吞吐结论。

详细战斗日志会触发原版消息上限，停止后日志开销也变化，10 秒分段也不足以避免。高速项目先在正式场景用 2 秒高速和 Combat 日志确认双方发射，记录 fireVerification；然后通过官方模组设置工具临时只开 Performance、关闭其余 log* 布尔项，Clear 一次内存日志计数，再连续运行请求时长。Player.log 不清空，测量中途不暂停。设置更新始终 write=false，成功/失败都在 finally 恢复原开关。正式阶段的发射总数读取 Performance.shots，不声称拥有逐舰逐发日志；计时前双方证据不能证明整场始终双方交火。`throughput-180` 建议传 `-TestSeconds 900` 容纳准备与采集；实际 TPS 用工具 advancedTicks/elapsedMs，不含预热、验证和采集等待。出现日志上限的样本不能作干净对照。

| 测试 | 工作量 | 结果解释 |
| --- | --- | --- |
| `smoke` | 正常速度 15 秒，官方 `play_for` 返回实际推进 tick | 双方发射证据；不是正式性能比较 |
| `baseline-3600` | 独立双船场景预热 600 tick，重建后测量 3600 tick | 官方 `step_game_ticks`，每渲染帧一 tick；不是普通速度／六倍速吞吐 |
| `baseline-10800` | 同样预热，再重建并测量 10800 tick | 持续真实交火，实际是否拆船／停火须另看记录 |

每 600 tick 保存官方 journal 并检查告警。journal 容量 2000、重复消息会合并，不能把行数当发射数；原生 `Player.log` 按测量起止时间统计发射。汇总仅纳入完全落在测量区间内且实际执行 tick 的五秒窗口，阶段总 CPU 只读 Delta-V tick，不把嵌套的 PointDefense/ControlVolley 再加一次。各窗口的均值、峰值、FPS/TPS、对象和弹体峰值保留；不从窗口均值伪造逐 tick p95/p99。

当前没有固定种子重放、每帧六 tick、D1–D6 全矩阵、独立进程五轮、分配 B/tick、GC 暂停、强制 GC 后常驻与 100 次释放验证。普通双船结果不能称为原性能计划整体通过。DPA 扩展能力需单独核实后接入，不为取得缺失指标另建宿主。预热后的重建不恢复随机种子，因此结果是当前配置的观测基线，不能作为严格同输入 A/B 收益证据。

## 证据与 CI runner

每批次新建输出目录，旧目录拒绝覆盖。只有五类文件：`calls.jsonl`（请求／响应／告警决策）、`bridge-logs.jsonl`（原始 journal）、`Player.log`、`launch.log`、`result.json`（测试区间、状态、汇总、覆盖缺口）。暂停保留时日志是截至复制时的快照；成功关闭后再次复制最终日志。没有保存文件、转储、DLL 或整套输入副本。原生日志与调用返回可能含玩家名称、目录等开发信息，上传范围仅此目录。

`.github/workflows/rimworld-benchmark.yml` 为手动触发，使用带 `rimworld` 标签的 Windows/X64 自托管 runner。设置以下 repository variables：

| 变量 | 值 |
| --- | --- |
| `RIMWORLD_WORKSPACE` | 实际开发工作树绝对路径，游戏开发 Mod 应加载这里的产物 |
| `RIMWORLD_MCP_ENDPOINT` | 独立官方 GABS 服务的 `http://localhost:8080/mcp` |
| `RIMWORLD_GAME_ID` | 配置中的游戏 ID，例如 `rimworld` |
| `RIMWORLD_PLAYER_LOG` | 当前测试用户的原生 Player.log 绝对路径 |
| `RIMWORLD_LAUNCH_LOG` | 官方 GABS 的 launch.log 绝对路径 |

可选 secret `GABS_API_KEY` 与服务配置一致。工作流不 checkout/clean 工作树，不自动部署或重建，以免覆盖用户改动或替换仍加载的 DLL；它测试自托管机器当前已部署版本，不宣称是 workflow commit 的构建测试。需由维护者先在该工作树更新获批代码并 `just build`。批次串行，失败上传证据后结束 job，但不停止游戏；再次 dispatch 不是自动续跑。保留现场还要求服务／runner 的外部生命周期不要清理游戏进程树，目前这项跨进程存活行为尚未实测保证。

## 验证状态

生产双船正常速度交火流程已在 `full-combat-05` 验证（878 tick，玩家 245 次／敌舰 259 次发射，双方护盾受击）。新的提交脚本须先通过 `check.ps1` 的无游戏回归；HTTP 编排、两项共用实例的游戏实测和正式 B0 数据分别记录在 [结果报告](../RigidGeometryExperiment/CombatRuntimeResults.md)。没有启动游戏的检查不能替代这些实测。
