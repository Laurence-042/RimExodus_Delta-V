# 刚体几何离线实验

## 火控精度与发射链清理

保留唯一双精度 direction，内部贯通目标、炮口、提前量、射界、安全检查、发射和预瞄；普通／扇射直接传二维切向，格半径按层复用。删除无调用 ChordVector、旧 float 火控入口和仅供检查的点防转发，测试改读实际生产入口。没有引入 HullTable 姿态位表、静态推开或新的碰撞算法；参考快照静态格对使用 HullTable.Exact（SAT），不能据类名认定已接入位表查询。

生产 DLL 的 `fire-control-precision-checks` 通过 818 项：精确目标/请求/炮口存储、独立 double 二次方程提前量对拍、移动及自转、点防复用与失配、射程/射界边界、友军挡线及设置门禁、实际五发扇射与冷却提交、普通弹/激光端点、100 次交替聚焦投影、人员安全门 IL 接线、ClearCache 与真实设置变更入口清理。现有 production 另保留真实 Scribe 与读档后运动检查。人员原生 Verb、视觉和 Harmony 的完整游戏行为仍待用户验收；本专项不是全场战斗回放。

300 格内局部点往返要求 ≤0.0002 格。五个纬度（含两极）的所测最大误差如下，float 列为同点主动降精度的反例，不能当作实际每发误差或全空间误差上界：

| 格半径／范围 | 精确链最大误差（格） | float 视图往返最大误差（格） |
| --- | ---: | ---: |
| 1283.975（对应设置 100） | 6.46e-14 | 0.00003146 |
| 256795（对应设置 20000） | 2.19e-11 | 0.007141 |
| 1283975（对应设置 100000） | 1.01e-10 | 0.04535 |
| 1e8（超范围压力） | 7.88e-9 | 3.85747 |

运行命令（先 `just build`，再编译本目录 csproj）：

```powershell
& ./.local-tools/dotnet/dotnet.exe Source/obj/RigidGeometryExperiment/bin/RigidGeometryExperiment.dll 'D:/SteamLibrary/steamapps/common/RimWorld' fire-control-precision-checks Source/obj/RigidGeometryExperiment/FireControlPrecision/precision.json
```

串行性能：同一驱动、.NET 10、DOTNET_TieredCompilation=0，五个独立进程，旧/新交替先后；旧 DLL 为 A2E823D44D59A457B8603B2185F5FCCF9EC52CDFEFA08530D1D3870E98C1A6BE，新 DLL 为 D79435612E71F8D17D07D34487263A9D867A75C4CBC22FCFC3966ECC20A0DC63。结果保存在 `Source/obj/RigidGeometryExperiment/FireControlPrecision/perf/`。旧 DLL 运行当前驱动，JSON 的工作树源码哈希不是旧 DLL 的来源证明，基线身份由 DLL 哈希与 HEAD baf12293 确认。

`fire-control-launch-bench` 测 1000 发预热后的 10000 发无图弹体创建与登记。旧版使用公共三维入口，新版使用精确切向入口；输入预先生成，不计准备/散布，也不隔离单独换基成本。中位总耗时 225.917→236.245 ms（+4.57%），分配 1653.16→1669.16 B/发（+16 B）；完整对象仍携带更大的精确 CombatTarget。本次没有证明完整发射路径加速，不把去除往返直接换算为 TPS 收益。

既有 `combat-bench` 的射线/新建预测观察（含八掩码）中位耗时如下，单位 ms/调用，分配前后相同。这些是原有几何工作负载，不能归因于火控完整链，更不代表整场表现；小样本计时有波动，本轮不据此追加算法改动。

| 项目 | 旧 | 新 |
| --- | ---: | ---: |
| 射线：-1 / 0 / 4 透明体 | 0.001055 / 0.001288 / 0.002351 | 0.000950 / 0.001480 / 0.002685 |
| 射线：32 / 128 透明体 | 0.013685 / 0.042191 | 0.014383 / 0.043152 |
| 8 格观察：命中率 0 / .35 / 1 | 0.029277 / 0.071561 / 0.018459 | 0.033995 / 0.079032 / 0.017318 |
| 32 格观察：命中率 0 / .35 / 1 | 0.280299 / 0.927118 / 0.205021 | 0.295213 / 0.972458 / 0.218319 |

旧 NpcRetreatRegression 是 1.6 专项入口，本轮仅同步已改接口的夹具类型/绑定，不把它宣称为已运行的 1.7 回归。本轮实际功能与事务验证由此处加载 1.7 生产 DLL 的专项及既有五类回归完成。无需适配的 ProjectileChecks、ProductionChecks、CombatOptimizationChecks 沿用原断言，未为凑文件清单修改。

## 单位与精度补充迁移（2026-12-11）

后续火控接线和测量见下方[火控精度与发射链清理](#火控精度与发射链清理)；本节记录碰撞迁移阶段的结果。

按用户批准的补充范围，将碰撞相对弦向量、距离与厚度统一为格；移除星球半径中转和固定世界长度退化阈值。快照、弹体端点与续穿/反射接触使用双精度方向，舰炮从已确认局部炮口发射，原生弹丸接管和返回续飞保留精确端点。没有改变候选时序、武器参数、物理积分、三维命中规则或添加回退。单位边界见[星区架构](../../doc/星区架构.md#真实模拟与星球表示的单位边界)。

离线检查通过：projectile-checks 31391 项、production 7002 项、checks 28306 项、combat-checks 59 项，threat-checks 七场全部通过。覆盖真实测试世界对应设置 100/20000/100000 的格半径、原 10^8 格反例，以及星球表示半径 1/130/10000 下的等价格几何；独立解析弦长/法向偏移、零长/亚格线段、极区局部点往返与粗窄相对拍通过。production 包含真实 1.7 Scribe 位姿保存恢复、聚焦 identity 与相对变换回归。

单位修正产物位于 Source/obj/RigidGeometryExperiment/UnitMigration/final/；后续已恢复贡献者计算复用并完成本地高速交火测量，最终 DLL 和状态见[迁移计划](../../doc/点防安全检查与碰撞候选优化计划.md)，性能结论见[实测报告](CombatRuntimeResults.md)。原生伤害、渲染/Harmony 和完整新档流程仍待用户验收。外部 Vector3 输入仍受输入精度限制，不宣称全项目公共接口已完成精度重构。

## 贡献者原设计迁移（2026-12-11，单位修正前的历史检查点）

生产已恢复历史状态、本轮快照、索引桶、弦长预算和默认三维命中，删除代理 CollisionCandidate/CandidateMayReach、运动放行、整桶失效和全对象候选回退。生产无二维开关。现有实际归属、舰队过滤及原生后效通过当前接口保留。ChordCells/ChordCellsFrom/NearSegment、ClipToTargetPrism 与贡献者源码逐段核对一致；Up 适配为当前双精度方向归一化后转向量，球盾接入既有派系过滤。

**尚未通过迁移验收，不开始性能结论。** 球面格半径 10^8、极区、目标距离 58.9114 格、偏移 0.61 格的激光用例中，粗筛未命中，无粗筛的同一三维精确链命中目标 10000。产物在 `Source/obj/RigidGeometryExperiment/ContributorMigration/`。需区分原算法边界与当前接线，不直接断言贡献者原分支也失败；未经专项批准不改公式、容差或恢复回退。

全枚举参考仅在离线驱动。快照生命周期检查采用获批契约：新增目标下轮进入，表示变化跳过旧快照、下轮重建并使证书失效。桶允许复用整数容量，释放不要求容量归零；弱引用检查在独立 NoInlining 方法返回后执行 GC，避免测试局部引用保活。

最终构建 production 7002 项、checks 28306 项、combat-checks 59 项通过。projectile-checks 保留上述失败，其他生命周期、漂移、命中/射失与释放检查继续完成；threat-checks 六场通过，collision 因同一失败退出。构建哈希、准确输入与阈值证据见[执行检查点](../../doc/点防安全检查与碰撞候选优化计划.md#执行检查点源码迁移已落地边界验收未通过)。

以下“碰撞优化补齐与旧逻辑清理”及早期弹体测量均为**代理改写版本的历史数据**，不代表当前实现、迁移完成或当前性能收益。最终检查点以迁移计划为准。

## 碰撞优化补齐与旧逻辑清理

本轮按[获批计划](../../doc/点防安全检查与碰撞候选优化计划.md)补齐贡献者候选筛选与来源格资格复用，保持现行投影命中。不是整场交火 FPS/TPS 结论，不代表点防／安全检查完整计划已完成。

### 实现与影响

目标调度历史与桶共用一份 `CollisionCandidate`；旧 `CollisionTargetState`、纯 owner 桶、`TryGetSchedulingBounds` 和独立 `LaserMayReach` 已被替换删除。`CandidateMayReach` 统一做角平面筛选，并对固定守方的普通弹体应用终点净空与本段弧长的三角不等式排除。净空在粗筛前更新，证书继续按弧长消费。移动／转动守方及艇首偏移扫掠保留在同一个精确查询内。

当前包围按统一结构版本与表示有效性复核，上一轮半径仅供运动证明，不被现场读取覆盖。后效／原生回调之后，桶失效；后续弹体枚举现场对象并复用仍有效的记录，覆盖同 tick 新增／移动目标。来源格资格只在第一次潜在接触时读取，在一次 Sweep 内复用，下一次扫掠重读。未导入贡献者三维命中、HullTable 或静态推开。

### 分项采用实验（五轮）

1.7、.NET 10.0.14、`DOTNET_TieredCompilation=0`，五独立进程轮次，交替运行基线／仅元数据消融／完整候选；每场预热 90 次、测量 240 次。下表为五个进程的平均 ms/轮查询的中位数，不是逐 tick p50/p95。每轮包含候选刷新与真实 `SweepAndResolve`，命中止于原生后效交接；静止无图实体、固定 500 格射线，目标主要分布在射线侧方，命中组保留一枚近处目标。每轮 128 条射线：

| 目标数 | 场景 | B0 ms | 仅元数据 ms | 完整 ms | 相对 B0 |
| --- | --- | ---: | ---: | ---: | ---: |
| 16 | 普通弹射失 | 0.57592 | 0.55195 | 0.28664 | -50.2% |
| 16 | 普通弹命中 | 0.62430 | 0.61398 | 0.37356 | -40.2% |
| 64 | 普通弹射失 | 2.27158 | 2.14142 | 1.07176 | -52.8% |
| 64 | 普通弹命中 | 2.32410 | 2.25949 | 1.20789 | -48.0% |
| 256 | 普通弹射失 | 8.77142 | 8.12678 | 3.63590 | -58.5% |
| 256 | 普通弹命中 | 8.91329 | 8.53200 | 3.90409 | -56.2% |
| 16 | 激光射失／命中 | 0.32318 / 0.38782 | 0.26325 / 0.35526 | 0.28452 / 0.35991 | -12.0% / -7.2% |
| 64 | 激光射失／命中 | 1.31260 / 1.38168 | 1.06482 / 1.20738 | 1.09417 / 1.21279 | -16.6% / -12.2% |
| 256 | 激光射失／命中 | 5.16155 / 5.19144 | 4.28394 / 4.55231 | 4.38822 / 4.51577 | -15.0% / -13.0% |

2 条射线的小场景：普通弹下降 31.4%–43.3%，激光下降 0.5%–9.1%，24 个配置没有中位数超过 5% 的退化。仅元数据版本对普通弹的收益较小，主要收益来自新增粗筛；消融版本保留共同查询准备成本，只在离线 DLL 内禁用普通弹粗筛，最终源码无此早退或开关。五轮各版本命中数及目标 ID 校验和一致。上述稳态场景均测得 0 B/轮查询，不能外推真实战损交火零分配。

舰体独立基准调用真实 `TryHullPair`，2／8／24 张 47×47 地图，每图 160 格墙体，资格回调恒为 true，包含真实边界遍历与格扫掠。五轮中位数为 0.09726→0.09318、0.62947→0.61017、2.19957→2.22753 ms（-4.20%、-3.07%、+1.27%）。没有证明稳定吞吐收益；保留的是经检查确认的重复资格调用消除，不宣传舰体碰撞大幅提速。昂贵资格查询下的实机收益仍待验证。

### 最终构建复核（2026-12-11）

无效目标分配修正后，使用最终 DLL 重新平衡运行五轮 B0／候选对照，条件与上表相同。原始结果为 `verified-{baseline|candidate}-{1..5}.json`，汇总 `verified-summary.json`。每轮 128 条射线：

| 有效目标 | 普通弹射失 ms（旧→新） | 普通弹命中 ms（旧→新） | 激光射失 ms（旧→新） | 激光命中 ms（旧→新） |
| --- | ---: | ---: | ---: | ---: |
| 16 | 0.56468→0.26054 | 0.60566→0.33851 | 0.31062→0.26054 | 0.38595→0.34562 |
| 64 | 2.21192→1.03585 | 2.25593→1.17242 | 1.26930→1.02990 | 1.35165→1.17738 |
| 256 | 8.63468→3.49233 | 8.63788→3.83127 | 5.11508→4.07262 | 5.12693→4.34639 |

包含 2 条射线的小场景在内，普通弹中位耗时下降 31.9%–59.6%，激光下降 8.1%–20.4%；24 个配置均未回退，稳态分配仍为零。五轮全部命中数及目标校验和一致。最终采用候选复用与共同粗筛；舰体资格去重保留功能与调用次数证据，仍不宣称稳定耗时收益。

### 正确性、内存与范围

- 最终弹体 17733 项检查覆盖普通弹／激光、极区、球面尺度 10⁴–10⁸、长射线／擦边／短段、移动与转动目标；比较首目标、接触格、接触比例及后续随机状态。另覆盖原生回调中新增／移动目标、表示替换、证书历史及 100 次创建／移除，见 `verified-projectile-checks/result.json`。审计时修正了无效目标先分配记录的问题，128 个空对象连续 100 轮刷新为零分配；包围验证通过后才创建记录。
- 生产几何及舰体资格 7002 项、战斗检查 59 项、威胁场 production/spatial/rules/lifecycle/collision/planner/integration 七组通过。默认威胁场、显式精细策略和真实火控门禁保留。
- 单目标记录从 64 B 增至 184 B，即额外 120 B/目标；256 个目标约增加 30 KiB，301 个约 35.3 KiB。1000 个独立桶的 GC 后平均保留量约 8768→8672 B/桶，这一小差异不当作稳定内存收益；记录不重复计入桶测量。索引弱引用、100 次移除及 Reset 后零引用槽检查通过。这里不是进程私有内存／GPU 峰值或完整场景泄漏测试。
- 本轮未重新启动游戏，未完成 D1–D6、3600／10800 tick 严格闭环、逐 tick 长尾或新档存读档验收。动态目标可能更多走精确查询；地图、护盾、持续毁伤的实际占比会改变收益。

### 产物与复跑

原始目录 `Source/obj/RigidGeometryExperiment/CollisionSync/`：分项实验为 `measured-{baseline|metadata|candidate}-{1..5}.json`、`measured-hull-{baseline|candidate}-{1..5}.json`、`summary.json`、`memory-{baseline|candidate}.json`；最终清理后的功能结果为 `verified-{projectile-checks|production|combat-checks|threat-checks|checks}/result.json`，性能复核为 `verified-{baseline|candidate}-{1..5}.json`。`probe-*`、无 measured／verified 前缀的 `formal-*` 是探索数据，不作结论。两个阶段分别保存驱动与 DLL，不把前一构建冒充最终构建。

B0 DLL SHA256 `95DFE3BC194A8F20A86E8E64144ABD31770D3D40B185CD0162AB351F32D2301E`；分项采用实验 DLL `6483CB35AE50B59B79AF9DE98A640D015CF0EEA37523EAF0BDC28A3A61D894D9`；最终 DLL `589630F7EA1E6AEF896C45E4594B494C7FEF11C954BF272D17EFC7606258B8CA`；最终 Candidates 源码 `81D3A4DB6E6036E6BD9D43F200D23003B75F8CE0EF32907808C73D758F86E3E6`。最终生产改动相对分项版本仅将记录分配移到有效包围验证之后；舰体扫掠实现未变。游戏 Mod 目录符号链接到当前工作区，已核对实际加载路径 DLL 与构建产物一致。

```powershell
$root = 'Source/obj/RigidGeometryExperiment/CollisionSync'
$game = 'D:/SteamLibrary/steamapps/common/RimWorld'
$env:DOTNET_TieredCompilation = '0'
$env:RIGID_COLLISION_SYNC = '1'
# 最终 baseline / candidate 使用 verified 目录；分项消融保存在 metadata-run。
$kind = 'candidate'
$env:RIGID_EXPECTED_DLL = (Resolve-Path "$root/verified-$kind-run/DeltaV.dll").Path
& .local-tools/dotnet/dotnet.exe "$root/verified-$kind-run/RigidGeometryExperiment.dll" $game projectile-bench "$root/recheck-$kind.json"
# 正确性使用最新编译驱动，强制精确参考补丁只在 checks 中安装，不进入 bench。
Remove-Item Env:RIGID_EXPECTED_DLL
& .local-tools/dotnet/dotnet.exe Source/obj/RigidGeometryExperiment/bin/RigidGeometryExperiment.dll $game projectile-checks "$root/recheck-correctness.json"
```

## 官方 MCP 桥接测试（1.7）

操作与配置统一见 [官方桥接测试与 CI](../RimBridge/README.md)，实际覆盖见 [结果报告](CombatRuntimeResults.md)。项目 `.codex/config.toml` 保留聊天 STDIO 接入；CI 使用独立官方 HTTP 服务，同一批次启动一次游戏、按需执行多个测试。测试项和异常收尾不关闭游戏，已知无关告警按官方诊断／确认流程恢复，未知问题保留现场。自定义宿主、账户控制器、测试 Mod 和转储分析器不恢复。

生产版本为 1.7，构建入口仍为 `just build`；以下独立实验与性能结果保留。

授权、背景、目的和续作纪律见 [实验计划](../../doc/刚体几何离线实验计划.md)。**上下文压缩后，先完整重读计划、根目录 AGENTS.md 和 README.md，再运行离线验证。**

本文件分开保留初始实验、结构与生产几何迁移、弹体专项及战术搜索／火控去重证据；最新测量见文末对应小节。历史候选仅存在于本目录，不加载进游戏。当前生产采用球壳局部平面近似，不新增实体厚度或自由三维飞行。

炮塔威胁场见[获批计划](../../doc/炮塔威胁场离线实验计划.md)和[实验结果、参考技术及适用范围](ThreatFieldResults.md)。2026-12-09 已把 A32 隐式方向模板接入 1.7 默认生产 AI；本目录仍为离线对照工具，不由游戏加载。默认行为允许明确记录的变化，精细策略与执行权限保留。当前生产与旧冻结 DLL 的测量见[生产接入](ThreatFieldResults.md#生产接入2026-12-09)。

新增模式保持原三参数契约。在下节相同构建和 `$game` / `$experiment` 设置后运行：

```powershell
$probeRoot = 'Source/obj/RigidGeometryExperiment/ThreatField/manual-run'
& ./.local-tools/dotnet/dotnet.exe $experiment $game threat-checks "$probeRoot/checks/correctness.json"
& ./.local-tools/dotnet/dotnet.exe $experiment $game threat-decision "$probeRoot/accuracy/accuracy.json"
& ./.local-tools/dotnet/dotnet.exe $experiment $game threat-memory "$probeRoot/memory/memory.json"
```

`threat-checks` 默认最多四个独立场景进程并发；可用 `THREAT_CASE` 选择 `production`、`spatial`、`rules`、`lifecycle`、`collision`、`planner`、`integration`。最后一项绑定实际生产模板、默认／精细路径、中心命中、固定炮共享提前量、舰队候选、资源门禁及缓存生命周期；另输出转速／冷却量化误差。检查失败非零；单纯策略或预测差异不失败。清除环境变量后恢复全套。

只测接入后的生产路径时，设置 `THREAT_PRODUCTION=1` 后运行 `threat-bench`：每档最多 10000 个完整规划批次、每档 3 秒预算，预热最多 100 次／0.5 秒，另测 Decide＋TickAutoVolley。冷建和模板进入内存统计，原始样本写入 `samples.jsonl`。与 `THREAT_ARENA=1` 同用时，`threat-decision` 只跑 P；与历史 P 一样，仅第一个单位使用生产战术，其余使用相同 C 对手。`THREAT_FIXED_DURATION=1; THREAT_TICKS=1800` 固定 30 秒。清除 `THREAT_PRODUCTION` 后恢复离线 A/B 全矩阵。计时必须串行。

计时与构建、功能检查和游戏串行：

```powershell
$env:DOTNET_TieredCompilation = '0'
foreach ($round in 1..5) {
    $env:THREAT_ROUND = [string]$round
    & ./.local-tools/dotnet/dotnet.exe $experiment $game threat-bench "$probeRoot/round-$round/latency.json"
}
$env:THREAT_SCAN = '1'
& ./.local-tools/dotnet/dotnet.exe $experiment $game threat-bench "$probeRoot/scan/tradeoffs.json"
Remove-Item Env:THREAT_SCAN
```

普通计时包含两部分：合成摘要的 S/A/B 与分组／显式／隐式对照；真实生产输入下的完整 P 规划和 C/A/B 命令决策。后者包含真实中心和武器动态采集。快路径目标每轮 10,000 样本，单配置 3 秒采样预算；P 最多 100 样本，同样固定预算。输出实际样本数；慢 P 样本少时不把经验 p95 当作稳定长尾，更不发布 p99。预热最多 100 次且最多 0.5 秒；分层编译关闭。可用 `THREAT_SAMPLES` 做短诊断。不得把一次短诊断当成五轮结果。

`THREAT_SCAN=1` 单独比较 1/16/256/4096 查询、0/1/10/100% 更新比例和共享核类型数／空间分辨率的成本。普通 `threat-decision` 比较 A/B 对新 S 的表示误差和决策变化，无旧保真淘汰阈值。

共同交战及刷新对照：

```powershell
$env:THREAT_ARENA = '1'
$env:THREAT_TICKS = '10800'
$env:THREAT_SEEDS = '21'
$env:THREAT_REFRESH = '15'
& ./.local-tools/dotnet/dotnet.exe $experiment $game threat-decision "$probeRoot/arena/decisions.json"
Remove-Item Env:THREAT_ARENA
```

交战采用预登记种子、双方出生侧镜像、P/C/A/B，其他舰船共用 C 策略。场景包括炮塔快慢、运动／自旋、多舰牵制、机械射界、冷却相位、实弹／导弹、尾炮和后部多层结构。默认在任一舰失去有效身份时结束，最长 180 游戏秒。设置 `THREAT_FIXED_DURATION=1` 可继续到固定时间，必须同时看首次身份丢失时刻；不可把更早消灭敌人后减少的战斗工作隐去。P 的规划嵌套在飞控耗时内，汇总不重复加总。使用 `THREAT_SEED_START` 和 `THREAT_SEEDS` 可按预登记序号复跑，`THREAT_REFRESH` 控制新策略刷新周期。

`THREAT_PINNING=0` 关闭牵制权重；`THREAT_REAR_CORRECTION=1` 在后甲夹具中使用已知结构摘要修正后弱偏好。默认分别为开启牵制／关闭后甲修正。飞行命令保持 120 tick 周期，改变场刷新频率不会自动改变该周期。消融结束后清除这些环境变量。已测结果及未覆盖边界统一见 [ThreatFieldResults.md](ThreatFieldResults.md)。

所有原始 JSON、样本与运行前源码／DLL 哈希写入指定目录；每场完成会更新 `replay-cases.json`，进程失败时该文件只代表已完成前缀。同一次运行中实验源码或 DLL 变化会拒绝结果。每次运行使用独立目录，生产接入另行审批。

## 构建与运行

在仓库根目录执行，使用 .NET 10（本机默认 `dotnet` 仍为 SDK 8，因此示例显式使用已有本地 SDK）：

```powershell
just build
& ./.local-tools/dotnet/dotnet.exe build scripts/RigidGeometryExperiment/RigidGeometryExperiment.csproj -c Release
$game = 'D:/SteamLibrary/steamapps/common/RimWorld'
$experiment = 'Source/obj/RigidGeometryExperiment/bin/RigidGeometryExperiment.dll'
& ./.local-tools/dotnet/dotnet.exe $experiment $game checks Source/obj/RigidGeometryExperiment/checks.json
& ./.local-tools/dotnet/dotnet.exe $experiment $game memory Source/obj/RigidGeometryExperiment/memory.json
$env:DOTNET_TieredCompilation = '0'
foreach ($round in 1..3) {
    & ./.local-tools/dotnet/dotnet.exe $experiment $game bench "Source/obj/RigidGeometryExperiment/bench-$round.json"
}
```

命令行对环境变量的修改仅作用于当前 shell 及其子进程；其他运行条件和源码／DLL 哈希记录于 JSON。修改生产 DLL 后必须重建实验，程序会拒绝载入副本与当前开发版不一致的结果。`just build` 更新当前 1.7 开发基线；实验候选不部署。

## 方法与解释边界

- 正确性覆盖 3 组半径／单位、6 个纬度、3 个船体尺寸和 4 个相对距离，固定随机种子 1729。double 正逆容差预定为 `1e-7 + 64 * doubleEpsilon * radiusCells` 格；旧／新几何差异只报告，不要求为零。
- 生产坐标调用不复制实现、不通过反射执行内层。反射仅初始化无地图的球面夹具。构建基于 1.7 引用，且覆盖 `WorldPerCell != 1`。
- 当前显示基线的几何表达来自 `ShellRenderer.TryGetMapDisplayTransform` 的平移加角差旋转；本实验不运行 REF 绘制。候选相对平面投影允许轻微压缩，拾取必须求同一仿射变换的逆，不能只沿用 yaw。
- 正确性中的资格过滤为简单组合案例，只说明几何与选择性命中可以分开；不是生产导弹、混合归属、舰队或护盾回归。
- 性能分开测生产转换、候选世界帧点积、候选船对仿射，以及加平面盒求交的工作负载；候选均计入每船对的坐标基准备。样本数和船对数固定，不做空间预筛或降频。
- 三轮计时独立进程、串行执行，预热后测量；首次调用单列且注明先后顺序影响。不得把纯数学耗时标为完整碰撞相位或 TPS。
- 内存测实际结构体大小、数组分配／存活增量及释放后的弱引用；不报告未测量的真实 Map、GPU 或原生资源用量。候选使用 double 坐标基，内存成本显式列出。
- 数学状态 JSON 往返不等于游戏 Scribe；聚焦检查不启动相机；射线差异不等于已确认的玩法修复。实际集成、MPC、对接、切图手感和游戏内验收属于后续方案。

## 结果

2026-12-07：1.7 生产基线与实验均零警告、零错误构建；.NET 10.0.14、Windows x64、8 个逻辑处理器。基线 DLL SHA256 为 `EB5422F927EEBDD6F3A7B20815C76AE43B4A69B39D53D0AF0CE6184316ADD1E7`，REF 为 `CE85F63434922695AEBC09E2B9B2F4BA5DE1ADB123CF671DB36F75C4B9A5E317`。源码、游戏引用和实验文件的完整哈希在各 JSON 中；文档结果回填后 README 的哈希自然与测量时不同。

产物：`Source/obj/RigidGeometryExperiment/checks.json`、`memory.json`、`bench-1.json`、`bench-2.json`、`bench-3.json`。三轮计时使用相同生产 DLL。首次构建被沙箱拒绝同级 REF 的写入，按已授权标准构建申请扩大执行权限后成功；没有更改构建脚本。

### 计算成本

下表为三轮独立进程的中位数，单位 ms／固定工作负载。每个采样计算两个端点；刚体方案包含每船对的坐标基准备。船数名称只决定固定枚举的船对数量，**没有生产宽相、接触窗口、占用格射线、伤害或 AI**。这些绝不是游戏内每 tick 耗时。

| 工作负载 | 船对／目标数 × 采样数 | 生产转换 | 船对仿射转换 | 生产转换＋平面盒 | 刚体转换＋平面盒 |
| --- | ---: | ---: | ---: | ---: | ---: |
| 2 船，41×29 | 1 × 420 | 0.287907 | 0.003092 | 0.304199 | 0.015773 |
| 8 船，41×29 | 28 × 420 | 8.029930 | 0.084529 | 8.432985 | 0.449969 |
| 24 船，41×29 | 276 × 420 | 78.053850 | 0.834726 | 81.241200 | 4.301457 |
| 8 船，300×300 | 28 × 3600 | 69.353850 | 0.700039 | 74.035200 | 3.562388 |
| 8 船，极区 41×29 | 28 × 420 | 7.963386 | 0.083594 | 8.430995 | 0.448711 |
| 1 条射线／8 目标 | 8 × 1 | — | — | 0.004793 | 0.001855 |
| 300 条射线／8 目标 | 8 × 300 | — | — | 1.704864 | 0.109218 |

- 只做船对批量转换，候选在这些大批次中约快 93–99 倍；加相同平面盒求交后约快 19–21 倍。射线较少时坐标基准备占比更大，1 条射线／8 目标约快 2.58 倍，300 条约快 15.61 倍。
- 8 船普通尺寸的转换＋盒判断，生产三轮范围为 7.940305–8.510245 ms，候选为 0.446332–0.455610 ms。没有依靠一次最快样本判定收益。
- 全部测量内层均为 0 B／轮分配，三代 GC 次数均为 0。这里的优势是 CPU 计算量，**没有证明坐标改造本身能减少游戏 GC**。
- 刚体方案仍然做了相同数目的坐标转换及盒测试；旧新几何的命中数／参数可能不同，不能因此声称行为等价。300×300 的当前盒场景两边均无命中，只代表拒绝路径成本。

### 几何与表现差异

共 28,306 项断言通过，包含 216 组场景和 1,512 条旧新几何对照射线。射线有 198 条分类不同；这组样本有意集中在边界，不是实战脱靶率，也不是 198 个断言失败。

- 候选同图局部正逆最大误差 `1.09e-9` 格；显示仿射逆变换最大误差 `1.35e-12` 格；预合成仿射与直接三维点积的差异不超过 `1.09e-9` 格。
- 半径 100 万格、300 格内采样、相距 1000 格以内时，本组旧新几何最大差异约 0.0403 格；相距 8000 格时约 0.1261 格。该差异同时包含球面／平面定义差异和生产公开 API 中的 float 转换误差，不能全部归因于曲率。
- 小半径压力场景（半径 1 万格，相距 8000 格）差异可达约 914 格，投影方向长度可降到约 0.688。不能用近场结论批准这种远场范围；球背和临近侧视也需要显式适用域／显示策略。
- 新刚体显示与当前“角差旋转”显示在非极区通常接近；例如半径 100 万格、相距 1000 格以内、纬度 0°／45°，本组最大角点位移约 0.2124 格。极区切基退化边界则可出现数百格角点差异，说明生产迁移必须一起核对显示、朝向、拾取和碰撞，不能只替换窄相。此项是数学变换对照，不代表已观察到游戏画面跳动。
- 半径 1000 万格的压力场景中，当前公开坐标 API 的同图往返误差最大约 0.404 格；将候选绝对坐标提前转成 float 再相减，误差最大约 0.419 格。双精度位置应保留到相对偏移求出之后，不能直接照搬大绝对 float 世界点相减。这不等于审计了所有生产调用链。
- 边视投影矩阵不可逆时明确返回失败；球背样本明确识别为另一个适用域，不用零坐标伪装成功。候选显示支持投影压缩；如以后决定显示始终保持二维刚体外观，须另外批准并统一那套显示／求交定义。

### 内存

| 实测布局 | 字节／份 | 10 万份数组分配及存活增量 |
| --- | ---: | ---: |
| 当前 `SpacePose` | 40 | 4,000,024 B |
| 候选 point＋heading＋motion＋spin 位姿布局 | 64 | 6,400,024 B |
| double 位置及三轴坐标基 | 96 | 9,600,024 B |
| 两船投影仿射变换 | 48 | 4,800,024 B |

位姿每份增加 24 B；一万个对象约增加 234.4 KiB，若另有前／后两份位姿快照，再增加 468.8 KiB。24 船全配对共有 276 对，每个时刻的仿射表约 12.94 KiB；前／后各存一份则翻倍。按船对或运动分段暂存即可，不应按采样点保存。

四组数组解除引用并 GC 后，弱引用均已失效。这里只证明实验数组可回收；尚未建立生产缓存，没有验证真实 Map 释放、换档清理或对象池生命周期。没有测量游戏原生内存及显存。

### 采用建议与尚未覆盖

这轮支持继续设计生产侧的刚体变换：批量坐标转换存在明确 CPU 优势，候选位姿和船对缓存的存储成本可以量化。建议保留双精度绝对位置，在统一 `SpaceTransform` 内生成相对变换，同时迁移显示／拾取定义；不能只改 `SpaceCollision`。

选择性命中与刚体几何可以共存，实验无需引入真实厚度即可完成。导弹仅敌对、指定侵入、同舰队穿透、混合 Map 归属和盾面规则必须继续由当前生产入口执行；本轮简化组合检查不构成这些入口的验收。

进入生产前仍需新的逐文件方案：朝向持久化与极区连续性、位置／速度导数及 MPC 一致性、真实碰撞顺序和后效、正常新档 Scribe、聚焦切换与双版本支持、实际渲染和鼠标交互。当前没有迁移生产几何或启动游戏。

## 生产分支：结构优化（2026-12-08）

分支 `codex/rigid-geometry-simd`，冻结 master 为 `ee1cd99286d765ba84afc3231fdc4c1a14265e52`。本节仅报告已实施的暴露边、冷建枚举、有界准确拓扑修复及接触内结构通知合批；生产位姿、积分与 SIMD 均未迁移。批准范围及用户接受的球壳平面近似见[计划](../../doc/刚体几何离线实验计划.md)。

两版 `just build`／`just build 1.6` 均零警告、零错误；已核对游戏 Mods 中开发版链接所见 DLL 的哈希。最终 1.7 DLL 为 `B19009373FD458B8D3647471F85BC67EA1D989664ECC25945A5F57B1F5081B3B`，1.6 为 `EC45DAB2D15F4C6F2DB0651686BE61AF01E0484E0D8AFE7A1E632DD16074B38B`。冻结 master、最终 DLL 及相关源码哈希保存在 `Source/obj/RigidGeometryExperiment/ProductionMigration/` 的 `master/baseline.json`、`structure-final/identity.json`。

### 功能与测量边界

- 拓扑现有默认并发入口 9 场景全过，新增多入口 805 格 U 形、单入口大块与两大块超预算回退的独立 BFS 对拍；精确根大小、最大块根保留及反复删补通过。
- 1.6 真实生产 DLL 的 `hull-contact`、`projectile-flight`、`mapless-missile`、`boarding-breach`、`boarding-flight`、`separation`、`combat-targets`、`ship-fire-control`、`weapon-ownership`、`point-defense`、`structure-changes`、`foundation-lifecycle` 共 12 场景通过，使用默认 4 并发。边界专项补查建筑资格变化、跨分块破口／修补、多格建筑、地图边缘、完整占用分类对拍和 `Forget` 脱离缓存。
- 计数独立进程运行 12 个实际船对场景；与冻结 master 比较伤害调用、毁伤格数、接触／射线次数、逐 tick 位移、最终速度等 21 个输出字段，全部一致。不是每个可能输入的行为证明，也不是游戏内验收。
- 计时为 **1.6 DLL / .NET 8 离线台架**，不是 1.7/.NET 10 的性能结论。场景每轮 24 tick，报告 `episodeMs = Prepare + GetReport + 24 次 Step`，包括实际碰撞与后效；41×29 的 large 船使用 47×47 地图，凹船使用 29×29 地图。夹具初始化在计时之外，部分缓存已由初始化读取，不能将 `coldMs` 单列值当作完整首次加载成本。

### 三轮串行结果

初轮沿用运行时默认分层编译，小场景容易混入 JIT 阶段：两船混合交火中位数 15.32→16.78 ms，范围重叠。为检查该退化，保持相同 DLL、样本、准备与伤害逻辑，另设 `DOTNET_TieredCompilation=0`，使用已编译驱动运行三轮串行独立进程。下表为这组稳定代码生成条件下的中位数；默认 JIT 结果仍完整保留，不能据此宣称游戏启动阶段一定更快。

| 场景 | master ms | 结构优化 ms | 减少 |
| --- | ---: | ---: | ---: |
| 2 船正撞 | 4.416 | 3.872 | 12.3% |
| 2 船破口 | 68.496 | 16.722 | 75.6% |
| 2 船凹形接触 | 2.893 | 2.699 | 6.7% |
| 2 船混合交火 | 4.549 | 4.014 | 11.8% |
| 8 船正撞 | 25.186 | 22.671 | 10.0% |
| 8 船破口 | 114.051 | 51.248 | 55.1% |
| 8 船凹形接触 | 27.307 | 25.388 | 7.0% |
| 8 船混合交火 | 24.586 | 22.055 | 10.3% |
| 24 船正撞 | 88.462 | 79.367 | 10.3% |
| 24 船破口 | 226.043 | 143.930 | 36.3% |
| 24 船凹形接触 | 107.084 | 101.050 | 5.6% |
| 24 船混合交火 | 96.066 | 86.648 | 9.8% |

固定 JIT 的两船混合交火范围为 master 4.536–4.728 ms、候选 3.997–4.038 ms；三轮均改善。24 船破口为 223.171–230.020 ms 对 143.673–147.485 ms。数字表示这些台架工作负载，不换算游戏 TPS/FPS。

24 船破口的测量内分配由约 79.62 MB 降至 13.27 MB，结构发布由 2471 次降至 570 次；2 船破口为 43.16 MB→3.59 MB、1358→42 次。24 船混合交火为 4.52 MB→2.58 MB。分配包含结构、后效及夹具路径，不能全部归因于拓扑，也不能当作常驻内存下降。

新增边界数组按实际数组长度和当前 x64 数组头 24 B 核算：47×47 图每张 312 B，24 张共 7488 B；29×29 图每张 152 B。另有每个 `Surface` 的数组引用，未测进程总常驻增量。300×300 图边界数组按公式估算 11576 B，尚非该尺寸的运行测量。`SpacePose` 仍是原布局；本节没有引入帧／SIMD 长期缓存。`Forget` 检查证明退出缓存，不替代完整 Map 的 GC 弱引用释放验证。

复现入口（以 master 为例；候选省略 `-ProductionDll`）：

```powershell
& scripts/NpcRetreatRegression/run.ps1 `
  -GameRoot 'D:/SteamLibrary/steamapps/common/RimWorld_1.6' `
  -HarmonyPath 'C:/Users/Laure/.nuget/packages/lib.harmony/2.4.2/lib/net8.0/0Harmony.dll' `
  -ProductionDll 'Source/obj/RigidGeometryExperiment/ProductionMigration/master/1.6/DeltaV.dll' `
  -OutputRoot 'Source/obj/RigidGeometryExperiment/ProductionMigration/structure-final-master-1' `
  -HullCollisionPerformance
```

独立计数设 `DELTAV_HULL_COUNT=1`，正式计时设为 `0`。固定 JIT 复测设 `DOTNET_TieredCompilation=0`，再直接运行对应输出目录的 `NpcRetreatRegression.dll`，参数为 `<1.6 Managed目录> <1.6 游戏目录> --hull-collision-performance`。原始默认 JIT 数据在 `structure-final-{master|candidate}-{1..3}/results.log`，固定 JIT 在 `structure-fixed-{master|candidate}-{1..3}.log`，汇总分别为 `structure-summary.json` 和 `structure-fixed-summary.json`。最终对拍候选在 `structure-final-candidate-0/results.log`，master 在 `structure-master-count/results.log`。早期 `structure-*-time-*` 是清理拓扑临时列表前的探索运行，不用于上表。

### 换锚反例与未完成工作

新增 `reanchor` 模式只验证候选数学契约。半径 10000 格、换锚偏移 300 格时，刚体锚点离固定球面多 4.499 格；强制归一化回球面使原点切向移动 0.134909 格，重建切平面使法向改变 1.718358°。保持原来的世界帧并只平移局部原点，抽样点移动为 0。前者在三维世界中的点漂移不能直接解释成同样大小的屏幕位移。

```powershell
.local-tools/dotnet/dotnet.exe run --project scripts/RigidGeometryExperiment/RigidGeometryExperiment.csproj -c Release -- `
  'D:/SteamLibrary/steamapps/common/RimWorld' reanchor `
  'Source/obj/RigidGeometryExperiment/ProductionMigration/reanchor.json'
```

该结果说明固定帧投影的精确正逆不代表换锚后全部三维点严格不动。用户于 2026-12-08 接受局部球壳的平面近似及其换锚误差，要求明确记录精度与性能的交换；完整三维位姿扩展不采用。误差定义、半径换算、累积漂移检查与保留契约统一见[计划中的精度交换要求](../../doc/刚体几何离线实验计划.md#实施发现球壳平面近似与换锚误差用户已接受)。本节只记录结构阶段；后续生产迁移见下节，不得把结构收益记为 SIMD 收益。

## 生产几何迁移（2026-12-08）

分支 `codex/rigid-geometry-simd`，基线 `ee1cd992`。已应用连续世界朝向／速度、双精度自旋、临时船对仿射、暴露边索引、冷建枚举、准确的有界拓扑修复及单接触结构通知合批。地图、无图载荷、人员显示与拾取使用同一仿射；地图中心仍受球面约束。逐边三个采样点、双向扫掠、最早接触和资格过滤没有删减。SIMD 未进入生产。

以下数据区分数学误差、固定工作量扫掠和包含后效的结算。测试未启动游戏或渲染器，不代表帧率、TPS、完整游戏常驻内存或游戏内验收。用户已批准追加 NPC／威胁预测两个消费者，撤退守卫朝向、预测姿态及评分输入已统一到共同帧。

### 精度与已接受的近似

1.7 真实生产检查使用 `R = OrbitSphere.CellsPerRadian = Radius / WorldPerCell`，三组 R 为 10000、1000000、10000000 格；夹具设置 `Radius=100`、`WorldPerCell=100/R`，覆盖非 1 单位比例。纬度为 0、45、89.94、89.96、±90°。这些是明确配置的测试尺度，**不是用户存档半径实测**；游戏默认 CellsPerTile=20000，实际 R 仍取决于世界网格平均 tile 弦距。

源船角 .71、自旋 .23 rad/s、速度 (3,-2) 格/s；目标偏移 (300,-150)、相对角 -.9。每帧取固定种子 128 个 ±150 格局部点。下表为跨纬度最大值：

| R（格） | 仿射正逆误差（格） | 点速度差分误差（格/s） | 300 格换锚后三维点变化（格） | 同次换锚投影变化（格） | 公共 float 地址往返误差（格） |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 10000 | 0.0000171 | 0.000000705 | 8.90849 | 0.0673981 | 0.000413 |
| 1000000 | 0.0000171 | 0.000000722 | 0.0891124 | 0.0000229 | 0.038120 |
| 10000000 | 0.0000180 | 0.000001269 | 0.0089113 | 0.0000153 | 0.415952 |

三维点变化包含径向差，不能当成屏幕误差。前四列分别检查新投影自洽、积分导数与用户接受的球壳重投影；最后一列是保留的 `Vector3` 球面地址舍入，半径越大，其格单位误差可能越大。公共 `ShipLocalToUniverse`／`UniverseToShipLocal` 使用归一化球面地址和径向逆；跨图仿射使用平面投影，两者不完全等价。相同样本的“地址路径相对仿射”最大差为 0.628300、0.038071、0.415951 格。武器射线等现存公共地址消费者仍受此限制，不能宣称全部局部几何已消除 float 误差。选择性命中规则不因此改变。

预定容差：仿射正逆及显示矩阵 0.0002 格、点速度差分 0.002 格/s（中心差分 dt=.002s）；未按失败结果放宽。相同位姿的聚焦矩阵严格 identity，球背／退化投影不可拾取。实际 Scribe 往返逐字段相等，恢复后 600 次积分仍相等。

每组执行 10000 次 (300,-150) 与反向零时长换锚，最大位置累计偏差 `1.16e-8` 格、速度偏差 `5.43e-9` 格/s、相对朝向偏差 `5.12e-13` rad。初版 float 自旋存储曾积累约 .009586 格/s 速度差；改为 double 后达到上述结果，结构体对齐大小仍为 80 B。这里只证明该往返序列，不是任意长时间飞行或不断更改锚点的误差上界。

### 1.7 固定工作量的实际船对扫掠

.NET 10.0.14、Windows x64、20 逻辑处理器，`DOTNET_TieredCompilation=0`；三组分别加载冻结 master、仅结构优化、几何加结构 DLL，三轮独立进程串行预热测量。每图 47×47、160 个边框建筑，船间距 45 格，双方分别移动 ±6 格；枚举全部 1／28／276 船对。包含实际帧准备、边界枚举、格网射线及相交，不含积分、伤害、渲染。各组每次接触采样总数均为 125／500／1500。

| 船数 | master 中位数 ms（范围） | 仅结构 ms（范围） | 几何＋结构 ms（范围） | master→几何加速 |
| ---: | ---: | ---: | ---: | ---: |
| 2 | .548（.528–.670） | .567（.526–.590） | .140（.138–.148） | 3.90× |
| 8 | 3.491（3.324–3.891） | 3.455（3.249–3.835） | .888（.881–.892） | 3.93× |
| 24 | 11.750（11.244–12.294） | 13.192（10.957–13.277） | 3.345（3.133–3.346） | 3.51× |

这里仅结构组无稳定加速，主要收益来自减少逐点球面函数；不能把所有结构场景都描述为更快。计时内每次分配 B：master 为 904／10024／65320，仅结构为 936／10248／66056，几何＋结构为 760／5320／17480。typed equality 避免了位姿／方向比较装箱。冷建 8／24 图分配由 314432／939896 B 降至 247616／739448 B；2 图首轮夹杂反射初始化，不能视作纯缓存成本。冷建不包含完整游戏地图加载。

原始 `collision-1.7-{master|structure}-{1..3}.json` 和 `collision-final-1.7-geometry-{1..3}.json` 位于 `ProductionMigration`。几何计时 DLL 为 `1DB7D6AC158F5A7B618B3AF10C09834B85B0B39ED05DF2762F7DB2B727302873`；最后的显示矩阵收口不在该计时 DLL 中，不涉及扫掠或积分路径。各 JSON 记录 loaded DLL、运行时、REF 和游戏引用哈希；冻结组 JSON 中当前工作树源码哈希不能误当成其旧 DLL 的源码身份，基线源码身份在 `master/baseline.json`。

### 1.6 完整碰撞与后效台架

另用 .NET 8、固定 JIT、冻结 master 与当前几何版本三轮交替串行运行 24 tick。口径与上节结构台架相同，计入 Prepare、报告、积分、碰撞和后效。以下不是 1.7 游戏性能：

| 场景 | master ms | 几何＋结构 ms |
| --- | ---: | ---: |
| 2 船正撞／破口／凹形／混合 | 6.020 / 91.606 / 4.022 / 6.236 | 2.307 / 24.152 / 1.375 / 2.718 |
| 8 船正撞／破口／凹形／混合 | 39.407 / 183.953 / 47.940 / 46.761 | 16.641 / 62.296 / 21.870 / 16.227 |
| 24 船正撞／破口／凹形／混合 | 152.411 / 370.170 / 176.718 / 159.590 | 80.925 / 165.095 / 90.560 / 84.503 |

例如 24 船破口范围 369.584–382.285→163.485–182.185 ms；8 船正撞 36.586–54.605→14.212–25.550 ms。所有范围及分配保存在 `geometry-full-summary.json`，完整日志为 `geometry-full-{master|geometry}-{1..3}.log`。这一轮 master 本身比历史结构测量慢，禁止跨轮直接相减，把差值全部归给几何。

**多船结算并非逐位相同**，不能把上表完全解释为同工作量纯算法加速。独立计数日志 `geometry-full-count.log` 对照 `structure-master-count/results.log`：

- 两船四场景的接触、伤害调用、射线数和损伤一致，位移有浮点／几何小差；正撞累计 travel 0.10020657→0.10033390 格。
- 8 船破口接触 93、伤害调用 315、墙数 313、损伤 6260 均一致，残存基架 1516→1520；8 船凹形接触 76→78、损伤 497106→497400。
- 24 船正撞接触 262→264、损伤 1169384→1171924（约 +.217%）；破口接触均 285，墙数 573→574、残存基架 1896→1893。
- 24 船凹形接触 257→265、伤害调用 131→142、残存基架 6→2、损伤 1102796→1101957，travel 376.86387→381.08796 格（约 +1.12%）。接触边界变化可经过连续冲量／战损放大；本组不构成误差上界，需游戏验收。

24 船破口测量分配 79.625 MB→9.434 MB，混合 4.518 MB→2.476 MB；这些包含真实后效及夹具分配，不能当成常驻内存或全部归因于几何。

### 内存及 SIMD 取舍

实际 x64 布局：SpacePose 从 40 B 增至 **80 B**，数组步长同为 80 B；20000 个位姿载荷从 .8 MB 增至 1.6 MB，未计数组头。PairTransform 实测 56 B，Frame 按三个 double3 字段估算 72 B；两者按调用临时值使用，未增加长期船对／采样点缓存。需要按实际对象数和快照数乘以每份新增 40 B，不能宣称总常驻内存下降。

边表延续结构阶段：47×47 图数组 312 B，24 图 7488 B；32×32 生产检查为 152 B。真实 `Forget` 后缓存计数 1→0，Surface 弱引用经 GC 释放。该检查不证明整个 Map、渲染资源或 GPU 已释放。

离线 SIMD 原型计入真实 Pair 准备、数据打包、标量尾部和平面盒求交消费，三轮见 `simd-final-{1..3}.json`。3 点批次中位数标量 149.34 ns、SIMD 分派 145.64 ns，**两者实际上都走标量尾部**，差异不足以证明向量收益。300／1200 点为 8903.73→5492.51 ns、37072.84→22613.38 ns，约 1.62–1.64×；这是离线盒预筛微基准，不含格网和副作用，当前样本是被拒绝的射线。生产逐边只有 3 点，未证明重排为大批次后端到端仍获益，因此没有新增 `SpaceTransform.Batch.cs` 或无调用生产内核。原型仅保留在实验入口供复现；不设玩家开关。

### 功能证据、产物与剩余项

- 1.7 `production` 直接调用实际 DLL，**6998 项断言**通过，覆盖仿射、显示矩阵、点速度、极区、重复换锚、Scribe、真实敌对导弹／普通最早命中／指定目标／反射例外、混合 Map 中实际建筑派系，以及缓存释放。最终结果 `geometry-production-npc-1.7.json`；不宣称完整 1.7 战斗或 Harmony 已运行。
- 新增实际 `CombatWeaponThreat` 检查：R=1000000 格、六个纬度（含 89.94／89.96／±90°），300 格/s、.23 rad/s，三秒预测对照 180 次生产推进。预定位置／角度／速度容差为 .1 格／.0001 rad／.01 格/s；同一局部目标布局的评分跨纬度偏差小于 .5%、首击时间偏差小于 .005s。全部通过。输入转换只统一参考帧，未调整原有评分公式、射程或目标资格。
- NPC／威胁预测追加后的最终 1.6 DLL 默认功能组 **119/119** 通过，含撤退、舰队、舰顶、火控、导弹、护盾、无人机、对接、切图、归档、刚体运动和 cruise；日志 `Source/obj/NpcRetreatRegression/Run-39097e3630364484804ef6427fd2ee49/functional-bed2f4d337b044b5afc72c455c9e6902`。CombatManeuver 专项再次通过，日志 `Run-1c36d1acf23846168b3770d1cc0317c9/functional-abab240fd0b54a2881be8fd8223d57dd`；轨迹导数最大速度／自旋误差 .004353 格/s／.000458 rad/s。此前 MPC 严格组 29/29、Tractor 5/5、PawnSpaceflight 4/4、拓扑 9/9 通过；两文件追加未改变这些模块的生产实现。EVA 几何修正后通过，但 effects 仍有旧失败。
- `eva-effects` 的太阳能板断言在冻结 master 和候选均失败：期望面板 300→120 HP、基架保留；实际面板 300 HP、基架被切掉、未产出。未弱化断言，也未修改命中后效规则来掩盖。基线日志 `structure-final-master-1/functional-1b4c9867c51e49848646e48d0ddeb457/eva-effects.log`。
- 按 AGENTS 数据模型例外修正了 FleetFormation、DockingSystem、MapPool、Eva 的不同锚点地理角／自旋比较；NonCombatCruise 补齐真实武器与缓存失效，Eva 补齐真实结构发布。原有位置、速度、策略和伤害保障保留。
- 最终标准构建两版均零警告、零错误，游戏开发版链接所见哈希一致。1.7 DLL SHA256 `44AE12AACEDA54119FDF5BA0D44BD55365E2E693DA392C9CE5741AD1A6652405`；1.6 `27FD868BD6219F947655B4C858F97681F67811D7CC19C963313B4A327BA32596`。性能冻结 DLL 与最终 DLL 的差异为显示矩阵收口、删除无调用 Pair.Vector，以及 NPC／威胁预测姿态适配；不改变上述扫掠基准的生产调用链，不把已有计时描述成整套 AI 性能测量。未改版本号、提交或推送。
- 待完成：用户新档游戏内驾驶、切图拾取、火控、NPC 撤退守卫、导弹穿友舰、混合派系、护盾、对接、战损和存读档验收。当前不标记 Shipped。

当前复现（从仓库根目录，计时期间不并行运行其他工作负载）：

```powershell
just build
& .local-tools/dotnet/dotnet.exe build scripts/RigidGeometryExperiment/RigidGeometryExperiment.csproj -c Release
$runner = 'Source/obj/RigidGeometryExperiment/bin/RigidGeometryExperiment.dll'
$game = 'D:/SteamLibrary/steamapps/common/RimWorld'
$out = 'Source/obj/RigidGeometryExperiment/ProductionMigration'
& .local-tools/dotnet/dotnet.exe $runner $game production "$out/recheck.json"
$env:DOTNET_TieredCompilation = '0'
foreach ($round in 1..3) {
    & .local-tools/dotnet/dotnet.exe $runner $game collision-bench "$out/rebench-$round.json"
    & .local-tools/dotnet/dotnet.exe $runner $game production-bench "$out/resimd-$round.json"
}
```

冻结基线驱动编译时以 `-p:ProductionDll=<冻结DLL绝对路径>` 指定引用，设置独立 `-p:OutputPath=<输出目录>`；运行前令 `RIGID_EXPECTED_DLL` 指向该冻结文件。不要把新版本编译输出覆盖旧驱动目录。1.6 完整结算沿用上方 `-HullCollisionPerformance` 入口，计数和计时分进程执行。

## 弹体专项优化（2026-12-09）

### 范围与基线

此次对照的是**本分支几何完成版 → 弹体优化版**，不是 master，也不是参考作者的台架。冻结 A 为 `44AE12AACEDA54119FDF5BA0D44BD55365E2E693DA392C9CE5741AD1A6652405`，B 为 `B073C66907711266710B12B51D8BAE5E63F93F1D1A11014692E4D0BE7B81CD86`。实际加载的 DLL、原版／REF 哈希、.NET 10 环境与驱动源码哈希随每份 JSON 保存。没有开启 SIMD。

生产变更为候选分桶、精确扫掠才绑定回调、尾迹对象池、点质量纯漂移快路径，以及当前平面投影下的保守激光预筛。目标位置／结构半径仍在消费时读取，没有额外复制整套姿态／几何快照，避免战损后使用旧事实。候选分组复用原有每轮目标扫描；Map 不按容器派系整体排除，`hostileTargetsOnly` 保留真实受击所有权判断。

本节 2026-12-09 的历史版本尚未移植三维弦线预筛和厚度命中，使用弧长运动预算与角平面激光筛选；这些路径已被后续贡献者三维迁移取代，不能作为当前机制说明。历史点质量快路径与一般积分在赤道／极点等三种方向运行 600 tick，最大位置差 .000240 格，速度差小于预定 .01 格/s；没有借此放宽命中容差。当前机制与回归以本文开头的单位补充迁移为准。

### 测量方法与结果

`ProjectileChecks` 对实际 1.7 DLL 进行绑定，不注入另一份几何实现。每场景预热 90 次、测量 240 次，2／300 发，固定 `DOTNET_TieredCompilation=0`，三轮独立进程串行 A/B、B/A、A/B，期间没有其他本任务基准／构建。下面是毫秒／台架 tick 的中位数；方括号为三轮范围。

- 飞行组调用生产 `Tick → AdvanceDrift → ResolveCollisions`，包含共享候选准备、证明消费、回调与烟迹维护；`closing` 的测量窗口每轮实际产生 99 个服务接触，A/B 接触数和守方 ID 累计一致。此夹具未配置地图伤害后效。
- 求交组使用 40 个实体目标；生产刷新候选并调用 `SweepAndResolve`，实弹和激光为相同长段，以便隔离预筛；mixed 一半为激光。命中组每轮为 480／72000 次真实接触，命中数与守方 ID 累计一致，终止在原生弹丸 `onStructureImpact` 交接边界。这里不计地图伤害、Unity 视听或真实激光发射／销毁。实弹长段不是普通一 tick 飞行距离，不能用它替代飞行组。
- 离线 Harmony 仅跳过 `RegisterImpactFx` 的 Unity 视听端点，统计其接触数；没有更改碰撞、资格、积分或调度。未启动游戏或图形后端。

| 300 发场景 | A ms/tick | B ms/tick | B 分配 B/tick（A） |
| --- | ---: | ---: | ---: |
| 远离目标 | .3329 [.3059,.3492] | .2308 [.2141,.2834] | 26856（94056） |
| 接近目标 | .5079 [.4773,.5251] | .2714 [.2627,.3396] | 29166（94157） |
| 同派弹群 | .3272 [.3113,.4159] | .2033 [.2010,.2504] | 26856（94056） |
| 双派弹群 | 12.8216 [11.2833,15.1008] | 10.1159 [10.0481,14.2267] | 49256（94056） |
| 冷发射烟迹 | .5714 [.5414,.6885] | .3586 [.3451,.3819] | 26856（98056） |
| 实弹长段／未中 | 6.6174 [6.1758,9.2205] | 6.7067 [6.4475,6.9430] | 0（0） |
| 实弹长段／命中 | 6.9471 [6.5553,9.4070] | 6.6932 [6.6690,7.0448] | 0（0） |
| 激光／未中 | 6.5318 [5.6813,8.1041] | 3.6842 [3.5642,3.8538] | 0（0） |
| 激光／命中 | 6.8643 [6.6767,7.8528] | 3.8553 [3.4594,4.3146] | 0（0） |
| 混合／未中（补充测量） | 3.2569 [3.2223,3.5892] | 2.7898 [2.5475,2.8260] | 0（0） |
| 混合／命中（补充测量） | 4.5840 [4.0937,4.7764] | 2.9014 [2.8580,2.9339] | 0（0） |

双派组每轮成对改善，但绝对耗时波动较大，不能只引用一次最快值。普通实弹精确长段没有稳定改善；未中中位数约慢 1.3%，范围重叠，不宣称该路径提速。混合组在独立补充窗口计时，不与前面不同窗口绝对值相减归因。

| 2 发场景 | A → B 中位 ms/tick |
| --- | ---: |
| 远离／接近 | .0031→.0024 / .0030→.0023 |
| 同派／双派／烟迹 | .0026→.0020 / .0030→.0025 / .0028→.0022 |
| 实弹未中／命中 | .0273→.0280 / .0291→.0290 |
| 激光未中／命中 | .0282→.0176 / .0296→.0196 |
| 混合未中／命中 | .0262→.0241 / .0280→.0241 |

小样本普通实弹差异也处于波动范围；未增加只有大批次才生效的 SIMD。此轮不能宣称整体游戏 FPS/TPS 按相同比例提高，尤其没有优化用户日志中 `CombatPlan` 的搜索峰值或火控策略。

### 内存与释放

远离／同派 300 发的每 tick 分配下降 71.4%，烟迹下降 72.6%，双派下降 47.6%。其中跳过检测时少建回调是主要来源，烟迹池另省约 4000 B/tick。第一轮 240 tick 内，远离组 GC 代数由 [2,1,0] 到 [1,0,0]，同派／烟迹由 [2,0,0] 到 [0,0,0]；GC 受整个进程历史影响，只报告观察，不把次数当保证。

常驻内存不是下降：301 个目标的索引经三次构建后有 1024 个引用槽，槽载荷 8192 B。将同输入的 1000 个实际生产索引持有至完整 GC，平均保留增量约 **8823 B/索引**（包括桶、集合与容量；是托管堆测量，不是游戏工作集）。重置后目标引用槽为零，独立索引弱引用在解除持有后可回收。

尾迹对象通过 1000 次实际构造测得 **40 B/个**，空闲上限 480 个，即最多额外保留 19200 B 对象载荷，另有 Stack 引用数组／对象头。300 发稳定烟迹场景为 480 活动＋1 空闲；2 发为 16 活动＋2 空闲。活动上限保持原来的 480。`ResetFlow` 检查确认活动与空闲数都清零；空集合可能保留小型容量，不等同于进程工作集归零。既有 80 B SpacePose 本轮不再扩大。

### 验证、产物与复现

- 1.7 弹体 **2425 项**检查通过：候选筛选、敌对／实际实体派系、反射例外、指定目标、无阵营、删除重建、混合 Map、2400 个不同尺度和长距离激光对拍、纯漂移、烟迹上限、重置与索引回收。激光对照禁用预筛后走同一实际精确求交。另有已有几何／资格 **6998 项**检查通过。
- 当前 1.6 DLL 默认功能组 **119/119** 通过，覆盖现有弹体、护盾、原生弹丸、引信、舰队安全、侵入、结构后效和刚体回归。日志 `Run-549539a367ca4c2883a9433bed92c43d/functional-2a6d54ca51524a09a35242f5f9503d38`。不把 1.6 后效回归写成完整 1.7 运行时验收；历史 EVA effects 独立失败仍未修复。
- 原始产物位于 `Source/obj/RigidGeometryExperiment/ProjectileOptimization/`：`baseline/DeltaV.dll`、`baseline-run`、`candidate-run`、`final-{baseline|candidate}-{1..3}.json`、`mixed-{baseline|candidate}-{1..3}.json`、`summary.json`、`checks.json`、`geometry.json`、`regression-1.6.log`。最早 `baseline-1.json/candidate-1.json` 是试跑，烟迹尚未真正发射，不能引用为最终数据。
- 1.7 与 1.6 均零警告／零错误。1.6 DLL 为 `682848FBCC9AC7769CCE2E40998D6C1FDF0C6CC1050C08FAAE39A27119BF0672`；1.7 身份见本节开头。游戏内验收项在 TODO；不提交／推送、不改版本号。

```powershell
$out = 'Source/obj/RigidGeometryExperiment/ProjectileOptimization'
$game = 'D:/SteamLibrary/steamapps/common/RimWorld'
& .local-tools/dotnet/dotnet.exe build scripts/RigidGeometryExperiment/RigidGeometryExperiment.csproj -c Release
& .local-tools/dotnet/dotnet.exe Source/obj/RigidGeometryExperiment/bin/RigidGeometryExperiment.dll $game projectile-checks "$out/checks.json"
# 每个驱动目录的 DeltaV.dll 必须与 RIGID_EXPECTED_DLL 一致；保留已冻结的 A。
$env:DOTNET_TieredCompilation = '0'
foreach ($round in 1..3) {
    $order = if ($round -eq 2) { @('candidate','baseline') } else { @('baseline','candidate') }
    foreach ($kind in $order) {
        $env:RIGID_EXPECTED_DLL = (Resolve-Path "$out/$kind-run/DeltaV.dll").Path
        & .local-tools/dotnet/dotnet.exe "$out/$kind-run/RigidGeometryExperiment.dll" $game projectile-bench "$out/recheck-$kind-$round.json"
    }
}
```

最终驱动默认也包含混合组；单独补测可设置 `RIGID_PROJECTILE_MIXED_ONLY=1`，它只影响离线场景选择。正式复测时应从同一已编译驱动复制到两目录，再分别放入对应的已冻结生产 DLL；不能让默认编译覆盖基线 DLL。

## 战术搜索与火控去重（2026-12-09）

本轮 A 是上一节弹体优化完成版，不是旧 master。1.7 A 为 `B073C66907711266710B12B51D8BAE5E63F93F1D1A11014692E4D0BE7B81CD86`，最终 B 为 `3BC2FA05E89CE8B2347BB0713C85F75D8AF62993717B7922F0F86964530EBF87`。1.6 A 为 `682848FBCC9AC7769CCE2E40998D6C1FDF0C6CC1050C08FAAE39A27119BF0672`，B 为 `314ABEF3DD962FF5B0F8A876A212B6CFAFD0FFB8B82E92F9B673DB313282C251`。原始产物统一位于 `Source/obj/RigidGeometryExperiment/CombatOptimization/`。

### 代码证据与实施内容

- 搜索原先在方位／距离／朝向三层循环中重复算位置、传输速度、转移时间，在各方位重复排序武器和求相同提前角。现在按依赖层级外提，保留候选顺序、评分表达式、精评和决策时钟。
- 友军安全原先每豁免一个接触便从射线原点重新查询。现在共同 RayQuery 在同一次遍历中跳过豁免建筑，并重新解析其所在格的其他实体；不以整图派系或整格排除替代真实归属。
- 同观察的八档掩码原先反复解析相同弹种的命中概率。现在概率表只建一次；分数概率仍逐格哈希，0／1 不采样，全部确定时八个键共享同一只读掩码。初版只缓存概率时，小型全透明场景退化约 18%，随后以确定性掩码复用消除，初版数据不作为交付结果。
- 点防弹幕预估关闭未使用的 cover 收集，半径与炮口朝向移出逐发循环。受射界约束的点防资格检查所得提前量沿当前同步调用传给执行端，失配回退实际求解；不跨 tick 保存，不省略冷却、资源、友军安全或转向后的炮口复核。
- 本轮没有新增几何近似、降低采样数、取消精评或引入 SIMD；选择性命中规则不变。

### 1.7 局部路径计时与内存

同一驱动源码调用冻结生产 DLL，.NET 10.0.14/x64、`DOTNET_TieredCompilation=0`，A/B、B/A、A/B 三轮独立进程串行。功能检查和其他基准结束后才计时。每组先预热 80 次；射线每轮 1500 次，观察／八档掩码每轮 180 次。准备反射、地图和表达式委托不计时；每次查询或新观察的实际创建、八档掩码、查询调用均计入。

射线场景穿过 N 个前置透明建筑，末格另有一个透明建筑与一个阻挡建筑重叠；无透明组没有该重叠成员。表为每次查询的三轮中位数，括号为最小～最大值，单位 ms。两版最终命中建筑一致，夹具还检查未过滤的首个接触确实是预期透明／不透明建筑。

| 前置透明建筑 | A ms | B ms | 耗时变化 | 分配 B/次 A → B |
| --- | ---: | ---: | ---: | ---: |
| 无透明接触 | .000567 (.000551–.000613) | .000607 (.000601–.000622) | +7.0% | 760 → 832 |
| 0＋同格透明成员 | .000963 (.000918–.000990) | .000865 (.000836–.000888) | −10.1% | 1016 → 984 |
| 4＋同格透明成员 | .003354 (.003323–.003433) | .001674 (.001646–.001680) | −50.1% | 1928 → 1336 |
| 32＋同格透明成员 | .080333 (.079810–.087959) | .007950 (.007835–.008263) | −90.1% | 26072 → 3640 |
| 128＋同格透明成员 | 1.133833 (1.113088–1.152492) | .025357 (.023818–.025444) | −97.8% | 348696 → 13304 |

无透明组有约 40 ns 和 72 B 的额外开销：携带过滤器的查询建立临时排除集合，但没有接触可豁免；保留该小场景成本，不宣称所有射线都加速。未携带过滤器的普通查询不创建该集合。128 组的 1500 次测量内 GC0 三轮均为 A 42 次、B 2 次；这是进程观察，不是游戏内 GC 保证。

掩码场景含 64／1024 个建筑及同数基架格，建筑／基架命中概率分别取 0、.35、1。每次新建完整观察并调用八次生产 `Fire`；射线朝外射失，以隔离观察／掩码成本，**不是完整毁伤或完整搜索计时**。八档的建筑集合、基架格集合、skipFloor、skipHull、uncertain 六轮全部逐项一致。

| 建筑数／概率 | A ms 范围 | B ms 范围 | 中位耗时 A → B（变化） | 分配 B/次 A → B | 保留 B/观察 A → B |
| --- | ---: | ---: | ---: | ---: | ---: |
| 64／0 | .057076–.060686 | .014529–.015033 | .057642 → .014769（−74.4%） | 76016 → 24376 | 41672 → 12760 |
| 64／.35 | .066628–.068987 | .048056–.049368 | .067740 → .049175（−27.4%） | 74184 → 74624 | 40632 → 41064 |
| 64／1 | .027368–.027976 | .010530–.011571 | .027803 → .010891（−60.8%） | 17840 → 17104 | 9480 → 8736 |
| 1024／0 | .785816–.853139 | .162596–.164415 | .795469 → .163989（−79.4%） | 1494224 → 372176 | 789974 → 197584 |
| 1024／.35 | .662477–.748044 | .520793–.531183 | .672266 → .528430（−21.4%） | 813648 → 817928 | 433768 → 438040 |
| 1024／1 | .377606–.441534 | .109357–.135972 | .378571 → .110724（−70.8%） | 208336 → 211440 | 109416 → 112510 |

保留内存在计时之外持有 120 个观察，完整 GC 后取差，再取三轮中位数；包括观察、八档索引和预测工作区，不等于进程工作集。分数概率组额外保留约 432／4272 B，主要是每建筑 4 B 的概率数组及容器；因此本轮不能概括为“内存全面下降”。全透明组则因掩码共享明显降低保留量。1024／0 的 GC0 从每轮 21 次降为 6 次。释放后的概率列表弱引用可回收，缓存只活在同步观察期间。

`WeaponControlCommand` 实测从 296 B 增至 376 B（+80 B），是同步调用中传递的值类型，不是每炮新增常驻对象；其拷贝成本已进入下面的整体路径计时。未引入持久概率缓存、静态游戏状态或新对象池。

### 完整搜索与火控的实际边界

复用现有 1.6/.NET 8 静态完整搜索入口，普通组每船 25 结构／4 炮，密集组每船 1521 结构／16 炮、混合弹种与护盾。每进程 1200 tick，两船共 6 次搜索；首 tick 两次冷搜索单列，后续只有 4 个热搜索 tick。三进程串行计时如下，**样本量有限，未证明完整搜索有稳定的大幅加速**：

| 场景 | 三轮热搜索 p50 A → B（ms） | 冷搜索三轮中位数 A → B（ms） |
| --- | --- | ---: |
| 普通 | [1.2676, 1.2446, 1.1487] → [1.3563, 1.2547, 1.2411] | 240.7758 → 243.9176 |
| 密集 | [6.4402, 6.9092, 6.3126] → [6.0312, 6.4587, 6.0537] | 256.7646 → 254.4159 |

普通组热态中位数约 +0.8%，密集组约 −6.0%，范围重叠；冷态基本持平。没有取消真正的毁伤精评，所以局部掩码加速不能直接当作整个 CombatPlan 加速。普通／密集各 6 个决策、442／646 个候选评分、采样轨迹及射程门禁日志逐字节一致。没有通过少评候选或推迟搜索获得数字。

另以原有 1／4／12／24 舰小型火控台架检查：三轮决策记录 SHA256 均为 `4EFBDAE0836D72D59FFE374F3B705E12BBF80DD85DC34872932C0FB4FC1E3691`，整体火控时间无稳定的大幅改善；该试跑未覆盖密集点防，也不作为最终 B 的整体性能承诺。资格／执行复用回归确认执行端重复 `TryAim` 从一次降为零，弹速失配重新求解、跨 tick 失效和冷却保持；点防弹幕的独立端到端收益尚未单独测出。实战火控回退和搜索峰值仍待用户验收，不能写成已经解决。

### 回归、产物与复现

- 最终 1.7：新专项 59 项断言（每轮）、几何 6998、弹体 2425 通过。1.6 最后一轮默认并发 118/119；唯一失败是新增夹具调用 `Building.SetFaction` 时缺少原版地图设施，改为夹具直接设定派系后 `ship-fire-control` 单例通过，AutoVolley 另行通过；没有修改生产规则迁就测试。此前绑定修正后的完整组为 119/119。历史 EVA effects 的独立失败仍保留。
- 其他检查修正仅为旧反射构造签名、旧搜索计数探针入口，不删除或降低既有断言。同格检查覆盖同舰队成员被放行后，其他友舰仍阻挡、敌舰可命中；并保留原有顶置／低位、混合派系、仅敌对与舰队解散检查。
- `just build 1.6` 与最后 `just build` 均零警告、零错误。实际启用 `rimexodus.deltav.dev`；`D:/SteamLibrary/steamapps/common/RimWorld/Mods/RimExodus_Delta-V` 链接到本仓库，1.7 DLL 哈希与本节 B 一致。不启动游戏、不提交／推送、不改版本号。
- 主要原始文件：`final-{baseline|candidate}-{1..3}.json`、`static-{baseline|candidate}-{Normal|Dense}-{1..3}/static-time.json`、`static-*-parity/{fleet-parity.json,range-gates.txt}`、`geometry.json`、`projectile.json`、`regression-final.log`、`fire-final.log`、`auto-volley.log`。无 `final-` 前缀的早期局部数据是被替换的试跑。搜索静态入口源码未改；1.6 基线使用改动前已编译驱动以绑定旧 RayQuery 构造签名，候选使用当前驱动，测量方法和场景完全相同。

```powershell
$out = 'Source/obj/RigidGeometryExperiment/CombatOptimization'
$game = 'D:/SteamLibrary/steamapps/common/RimWorld'
# 构建同一份 1.7 驱动；基线另传 -p:ProductionDll=<冻结的 baseline/1.7/DeltaV.dll 绝对路径>
& .local-tools/dotnet/dotnet.exe build scripts/RigidGeometryExperiment/RigidGeometryExperiment.csproj -c Release `
  -p:OutputPath=../../Source/obj/RigidGeometryExperiment/CombatOptimization/candidate-run/
$env:DOTNET_TieredCompilation = '0'
foreach ($round in 1..3) {
    $order = if ($round -eq 2) { @('candidate','baseline') } else { @('baseline','candidate') }
    foreach ($kind in $order) {
        $env:RIGID_EXPECTED_DLL = (Resolve-Path "$out/$kind-run/DeltaV.dll").Path
        & .local-tools/dotnet/dotnet.exe "$out/$kind-run/RigidGeometryExperiment.dll" $game combat-bench "$out/recheck-$kind-$round.json"
    }
}
# 不与其他基准并行。各独立输出目录分别运行 Normal / Dense、Parity / Time。
$env:DELTAV_ENGAGEMENT_OUTPUT = "$out/static-recheck-candidate-Dense"
& dotnet "$out/plan-candidate/NpcRetreatRegression.dll" `
  'D:/SteamLibrary/steamapps/common/RimWorld_1.6/RimWorldWin64_Data/Managed' `
  'D:/SteamLibrary/steamapps/common/RimWorld_1.6' --engagement-static Dense Time
```
