# 原版进程台架验证

## 当前状态（2026-12-09）

专用目录迁移及启动门验收完成：隔离检查、原版 Core/Odyssey、完整依赖组及独立重复正常启动均通过，六类故障均确认被拒绝，超时游戏进程已退出。场景、完整交火及测量阶段未推进，不产生整场性能结论。

- 普通测试 Mod 与既有微基准项目分别编译通过，零警告、零错误。
- 专用标准用户 `DeltaVBench` 已创建，真实 profile 为 `C:\Users\DeltaVBench`。真实安装目录逐对象添加仅针对该 SID 的写入／删除拒绝项，链接使用不跟随目标的句柄处理。
- 手工 `CombatRuntimeHost`、`CombatRuntimeBootstrap` 及微基准入口中的手工启动分派已删除。原版启动由冻结副本 `RimWorld.exe` 执行；测试 Mod 不创建引擎、不调用定义加载器、不推进 LongEvent。
- 运行结果必须同时看 `status.json`、`output/isolation.json`、`output/checks.json` 和原始日志。编译通过与 `BootCompleted` 信号均不单独构成启动门通过。

## 专用目录复验

`native-core-programdata-01` 在 `C:\ProgramData\RimExodusDeltaVBench\runs\` 执行，报告回收到仓库原输出根下的同名目录。原版仍为 1.7.5033 rev1153，自带 CLR、启动参数及测试 Mod 观察方式均保持原链。

| 检查 | 结果 | 报告文件 |
| --- | --- | --- |
| 新执行根 ACL | 所有者 Laure，禁止继承；仅 Laure、SYSTEM、管理员完全控制，DeltaVBench 读取／执行；未放宽私人目录权限 | 专用根 `controller.json` 与实际 DACL 核对 |
| 隔离 | 90,738 个真实安装对象拒绝写／删；4,548 个冻结文件可读、不可写、不可删；六级父目录均可识别并枚举；输出可读写删除 | `output/isolation.json` |
| 原版启动 | `BootCompleted=true`，测试 Mod 错误数 0，完整原生日志 ERROR/CRIT 为 0，原版退出码 0；外部控制器判定通过 | `output/checks.json`、`output/launcher.json`、`output/native-logs/Logs/Player.log`、`status.json` |
| 收尾完整性 | 4,548 个冻结输入和 655 个源码／配置哈希一致；玩家 Config／Logs 及旧 Player 日志未变化 | `output/input-integrity.json`、`output/player-paths.json` |

这证明迁址消除了此前 Core/Odyssey 组的全部 871 条错误。

`native-full-programdata-01` 完整依赖组同样通过：真实安装对象 90,738 个、冻结文件 5,216 个；原版完成信号、零错误及退出码 0 均满足。收尾核对 5,216 个冻结文件与 714 个源码／配置文件一致，玩家路径未变化。两组归档报告所记录的 Probe、Run 包装进程及原版游戏 PID 均已退出；超时反例另外核验，见下表。

完整组执行标准 1.7 开发构建及源码重编译，零警告、零错误。仓库 `1.7/Assemblies/DeltaV.dll` 与真实游戏开发 Mod 链接下 DLL 的 SHA-256 均为 `F5C8F4547C4C845E58D73B1C4B5B975A818D0AAE60D6E73562161EB69D27DA3A`。未修改生产源码。

独立重复启动 `native-gate-none-01` 同样零错误通过，4,548 个冻结文件与 655 个源码／配置文件收尾核对一致。

故障注入按现有入口串行执行，每轮采用独立副本，不修改真实安装内容。已完成的反例：

| 运行目录 | 故障 | 实测判定 |
| --- | --- | --- |
| `native-gate-input-mutation-01` | 隔离检查后在冻结的测试 Mod About.xml 追加注释 | 原版完成回调中的输入哈希检查拒绝；外部退出码 1；失败收尾再次精确报告同一文件变化，655 个源码／配置文件仍一致 |
| `native-gate-load-error-01` | 普通测试 Mod 调用一次真实 `Log.Error` | 虽然 `BootCompleted=true`、原版退出码 0，检查仍以唯一的注入错误拒绝；外部退出码 1，输入完整性通过 |
| `native-gate-missing-dependency-01` | 删除副本 Harmony 的 About.xml | 原版记录测试 Mod 构造时无法加载 `HarmonyLib.Harmony` 的 `TypeLoadException`；启动报告缺失，控制器拒绝；收尾精确检测依赖元数据缺失 |
| `native-gate-missing-resource-01` | 删除副本 Assets.zip | 原版明确记录资源包缺失／损坏并异常退出；控制器拒绝，收尾精确检测资源包缺失 |
| `native-gate-missing-report-01` | 测试 Mod 按已有故障开关省略完成报告 | 原版退出码 0，控制器仍因缺必需报告拒绝；输入完整性通过 |
| `native-gate-timeout-01` | 省略原版自动退出参数，并省略测试完成报告 | 五分钟控制器期限触发 `Child process timeout: ChildRun`，Job 关闭后游戏 PID 35876 已不存在；输入／源码及玩家路径收尾检查通过；从原版进程启动到最终状态落盘为 331.4 秒（包含收尾，不是计时基准） |

上述正常及失败轮次的源码清单均一致，Laure 配置／日志均未变化；已记录的游戏进程均已退出。缺依赖、缺资源和输入变更反例的冻结输入检查失败是故意注入的预期结果，不算正常启动通过，也不掩盖源码变化。

超时反例的外层核验命令最初错误地只在 `native-controller.log` 查找超时文字，导致核验命令本身失败；实际错误已由 PowerShell 捕获进 `status.json.error`。只读复核改用该现有权威字段，并同时断言故障种类、阶段、失败状态、隔离通过、至少五分钟、游戏 PID 消失、收尾哈希及玩家路径一致，全部通过。未修改台架判据或重跑游戏。

超时硬终止不经过子进程的原生日志回收路径，因此该反例没有完整回收的原生日志；它只证明超时拒绝及清理，不充当正常启动成功证据。三个正常轮次均具备完整原生日志且零错误。交火、拆图、存读档、性能和内存场景仍未实施。

## 迁址前的证据与失败边界

以下路径相对 `Source/obj/RigidGeometryExperiment/CombatRuntime/`；该目录被 Git 忽略，不随提交分发。

| 检查 | 实测结果 | 证据 |
| --- | --- | --- |
| 真实安装 ACL | 90,738 个对象的 ACE 列表逐项符合原列表加测试 SID 拒绝项；保留原有账户 ACE | `isolation/acl-audit.json`、`isolation/acl.jsonl` |
| 测试身份下有效访问 | 90,738 个对象的写数据、追加、写扩展属性、写属性和删除访问均返回拒绝；冻结 EXE 可读、不可写；输出文件可写、可读、可删除 | `native-core-03/output/isolation.json`，此前独立 `native-isolation-04` 同样通过 |
| 原版实际启动 | RimWorld 1.7.5033 rev1153；副本 `RimWorld.exe`、游戏自带 `.NET 10.0.15-waylithclr.dev`；测试 Mod 正常构造，收到原版 `BootCompleted`，原版退出码 0 | `native-core-03/output/launcher.json`、`output/mod-entry.json`、`output/checks.json`、`output/native-logs/Logs/Player.log` |
| 环境／定义门 | **失败**。测试 Mod 观察到 867 条错误，完整原生日志共 871 条 ERROR；包括观察器建立前的 4 条。867 条中有 431 条贴图集合、428 条声音 grain、2 条单贴图错误及 6 条其他错误 | `native-core-03/status.json`、`output/checks.json`、原始 `Player.log` |
| 输入完整性 | 失败后另行复核 4,548 个冻结文件和 655 个源码／配置文件，均与该轮清单一致。原安装及副本 `Assets.zip` 的 SHA-256 均为 `9853F0E7DDF539BA1083055161E0A032DAD98B57A75C5373B6A9723C7697768B` | `native-core-03/manifest.json`、`source-inputs.json`；失败分支尚不自动执行收尾哈希核对，本轮为只读补核 |
| 玩家目录 | 本轮前后 Laure 的 Config、Logs 及旧 Player 日志清单／哈希相同 | `native-core-03/output/player-paths.json` |
| 既有微基准入口 | 删除手工启动分派后，既有几何 `checks` 的 28,306 项断言通过 | `../native-entry-regression.json` |

原版完成信号只能证明启动链走到了完成回调，不能抵消资源错误。迁址前这一轮必须保留为失败，不能将权限专项通过概括为整个台架验收通过。

## 已定位的共性基础设施问题

冻结副本位于 Laure 的私人目录树内，授权只覆盖本次 `<run>` 子树。DeltaVBench 的只读独立进程确认：`<run>` 和 `game` 的 `Directory.Exists` 为 true，但中间的 `Documents`、workspace、仓库和若干输出父目录为 false。证据为 `native-core-03/output/path-access.json`。

已核对当前实际游戏 DLL 的原版实现：`Waylith.Resources.EnumerateResourcePathsUnder` 调用 `ResourceFiles.TryResolveCaseInsensitive`，后者在 `ResolveCaseInsensitive` 中逐级解析父目录；遇到不可枚举目录时，回退依赖其子目录的 `Directory.Exists`。因此，直接打开冻结文件成功，并不足以满足原版资源目录解析的环境要求。单文件查找与集合枚举共用的路径基础存在此缺口，不能逐个改 Def 或跳过报错。

原资源包内确有 Beer 贴图和报错所指的 Ship_TakeOff、ClockTickingSuperFast 音频条目；原安装与副本资源包哈希一致。迁址后同一 Core/Odyssey 组零错误，支持目录可见性为本轮共性根因；不能将迁址前错误归因于原版 Headless 本身存在资源加载缺陷。

用户已批准五文件和专用目录的修订范围，执行根已移出 Laure 的私人目录树。没有放宽 Laure 父目录权限，没有修改原版资源加载代码，也没有过滤或降级错误。脚本成功和失败收尾均核对已冻结的输入／源码，并回收报告；未经确认不增加新的权限或启动兼容补丁。

## 历史证据边界

旧 B0 曾完成部分交火，但 `completeCombat=false` 且记录 2031 个定义错误，不能作为完整交火基线。后写的 `bootstrap-nativeclr-04` 记录 985 个初始化错误，也不代表旧 B0 在相同环境下失败。

`infrastructure-gate-03` 使用手工拼接宿主与同步 LongEvent，环境／定义门失败，记录 109 个错误（1 个提前回调断言，108 个 ResolveIcon 错误）。该路径已退出当前实现，不能用翻转一个异步参数后的结果声称原版启动链已覆盖。

历史目录均保留在 `Source/obj/RigidGeometryExperiment/CombatRuntime/`，新原版进程结果独立存放；不同运行时／启动链之间不直接比较性能。
