# 开发脚本索引

`TutorialRegression/run.ps1 -Version 1.7 -HarmonyPath <Lib.Harmony net10.0 DLL> -Case berthed-scenes`：经真实文档读取入口检查两份完整组合 prefab，保留缺失通道耐久字段的反例，并检查独立基架域、身份引用、原版占地、真实批量 Scribe、重复导入 ID、通道四向重映射及课程生成队列。原 `berths` 保留独立组件几何保障。`-Case departure-fog` 调用真实剥离入口与 FogGrid，验证实体移除前的源图清雾、四向格集和不搬地形的分支。队列测试隔离实际建图，通道测试隔离完整 SpawnSetup，清雾测试停在实体移除前；这些离线检查不替代完整游戏流程验收。

1.7 游戏集成验证使用 [官方 GABS MCP 测试与 CI 配置](RimBridge/README.md)。同一批次复用一个游戏实例，测试项不关游戏，外层仅在整批成功后关闭自己启动的实例；异常保留现场。无游戏检查为 `pwsh -NoProfile -File scripts/RimBridge/check.ps1`。自建宿主与测试 Mod 已删除；实际交火和性能覆盖见 [CombatRuntimeResults.md](RigidGeometryExperiment/CombatRuntimeResults.md)。

[Codex 对话导出工具](../tools/export_codex_thread.py) 从本机活动或归档缓存读取指定聊天，按从旧到新的顺序输出完整问答。每轮保留用户原文、Agent 的可见进度和最终答复，跳过中断和进行中的轮次。`-n` 或 `--turns` 指定最近几轮，取正整数，默认为 6。可用轮数不足时全部输出。默认在终端显示 Markdown，`-o` 或 `--output` 可指定 UTF-8 输出文件。输入支持聊天链接和 UUID；缓存目录取自 `--codex-home`、`CODEX_HOME` 或用户目录下的 `.codex`（按优先级排列）。

在仓库根目录用 Windows 批处理入口或直接用 Python 3.8 及以上版本运行：

```bat
.\tools\export_codex_thread.bat "codex://threads/01a23546-2fcf-7c63-b061-264cd973e206" -n 10 -o conversation.md
python tools/export_codex_thread.py 01a23546-2fcf-7c63-b061-264cd973e206 --turns 3
```

`ExtractCodexThreadRequirements.ps1` 从本机 Codex 的 JSONL 会话记录中提取指定聊天的全部用户消息，按消息 ID 去重、按时间排序，并把修正／架构定案、需求候选、简短批准和上下文分别列入可追溯 Markdown。参数可使用 `codex://threads/<UUID>` 或 UUID；默认输出到忽略目录 `Source/obj/ThreadRequirements/<UUID>.md`。脚本不调用模型，也不自行裁决互相冲突的需求；正式计划仍须人工按时间与原文确认覆盖关系。本地会话可能包含敏感信息，输出不得在未经检查时提交或分享。

```powershell
& scripts/ExtractCodexThreadRequirements.ps1 'codex://threads/01a22245-bb87-7ef3-a668-5f39845fd575'
```

`NpcRetreatRegression -HullContactOnly` 新增 `CollisionTargetChecks.cs`：真实 Map／无图导弹的坐标、法线、射线及实际受伤契约；舰体撞静止导弹、相向／旋转接触、工作表顺序、战斗部单次后效、销毁门禁、来源损毁后的结构失效与后续弹体续算。`-ProjectileFullOnly` 的 `MaplessMissileChecks.cs` 同时核对实体命中点与视觉快照、同 tick 击毁跳过及下一 tick 爆炸伤害。`CollisionTargetChecks.cs` 另检查生产 DLL 接线和旧入口删除，`FireControlContractChecks.cs` 对照五束散射在地图／实体上的预测和真实命中；`MaplessMissileChecks.cs` 验证延迟伤害只执行一次、换表示后作废及击毁／移除后的剩余记录释放。爆炸仅观察 Unity 场景端点的参数与归因，直接伤害执行原版 `TakeDamage`；不替代游戏内新档验收。契约见[受击结构适配](../doc/太空战架构.md#受击结构适配2026-11-19)。

`NpcRetreatRegression/run.ps1 -HullContactOnly -GameRoot <1.6 游戏目录> -HarmonyPath <Lib.Harmony net8.0 DLL>`：实际舰体对检测、一次性弹体后效请求及统一目标链，覆盖开关组合／反向来撞、双方同量损伤、旋转随动、增量破损／修复、战斗 MPC 避让和其他驾驶模式的门禁。场景仅隔离 Unity 视听／地图通知，不替代游戏内战损拆图、存读档或侵入落地；见[舰体接触](../doc/太空战架构.md#舰体主动撞击与碰撞规避2026-11-18)。

`NpcRetreatRegression/run.ps1 -HullCollisionPerformance -GameRoot <1.6 游戏目录> -HarmonyPath <Lib.Harmony net8.0 DLL>` 测量现行单层碰撞的 2／8／24 艘正撞、密集破口、凹形三体和混合实弹。`DELTAV_HULL_FILTER` 可按场景名过滤，`DELTAV_HULL_SAMPLES` 控制每场景的 tick 数。单独设 `DELTAV_HULL_COUNT=1` 可查看逐 tick 毁伤、位移和候选工作量。


`NpcRetreatRegression/run.ps1 -GameRoot <1.6 游戏目录> -HarmonyPath <Lib.Harmony net8.0 DLL>` 默认全套包括 `NonCombatCruiseChecks.cs`：无敌舰快照早退与首次／零推力基线、敌舰进出、展示读取不检查硬件、实执行重新检查动力，以及批内距离复用／当前位姿／失效和恢复门槛。舰队专项另由 `FleetFormationChecks.cs` 检查不限数量的布局、可调船壳净距、真实主舰而非共享容器几何、前后软排位、静止保持航向和运动平滑转向；`FleetCommandTreeChecks.cs` 检查跨 Personnel／飞船类型关系及布局净距随树操作保持；`FleetLaunchFollowerChecks.cs` 检查共享人员出口不做排他预约；`FleetBehaviorGraphChecks.cs` 检查内建目录图、各行为组独立目标／距离、递归用户覆盖、Scribe 复制／粘贴及逐引用失效回退；`ShipControlSlotChecks.cs` 从玩家控制器的确定性齐射意图运行真实控制 tick，并观察从舰提交给 `SpaceWeaponService.ApplyControl` 的命令，成对检查协同／无视敌人、舰队自动任务门禁、同步成员的主副组和无人机持续标定。`personnel-live-fire` 运行两名人员的真实装备 Verb 并逐射手检查宇宙弹体、松键后的点射数与友军挡线。`fighter-pursuit-shot` 让普通固定炮 shuttle 从射程外追击指定敌舰，检查实际出弹时的距离和射向。舰队专项同时断言同步准星的成员保持普通编队航行对象，自动策略的跟随机动与协同火控资格互相独立，相同机动不重建 MPC，切换为手动火控会淘汰旧策略输出，不再以内部方法调用关系或规划器字典代替行为验收；`FireControlContractChecks.cs` 检查火控命令不携带舰队专用安全标志、整船开关下自动火控拒绝同阵营挡线且手动火控不增加跨船门禁；`PawnSpaceflightChecks.cs` 检查人员支持自动火控、把共同目标换算到本地图并调用真实武器、纯自动瞄准复用手控四向转身且只在当前命令 tick 压过原版空闲旋转、自动射击使用整船安全门禁、硬对接参考所有权、共同升格自动征召与活动飞行空闲自动解征召门禁。这是 1.6 DLL 的离线场景检查，两版编译及游戏内验收分别记录。

### 离线功能回归的并行运行

重型机库专项使用 `NpcRetreatRegression/run.ps1 -Case drone-hangar-workshop,heavy-drone-sortie,heavy-drone-shield`。覆盖三机位整备、无盾出击、带盾目标与还击、突入阶段读档，以及固定轨道炮的四个偏角对照。

**日常验证优先并行运行。** 直接运行相关功能专项，默认最多同时执行 4 个场景。PowerShell 入口用 `-Jobs` 调整并发数。失败后在同一专项追加 `-Case 场景名` 单独复跑，也可选择多项，例如 `-EvaOnly -Case eva-cargo,eva-focus -Jobs 2`。排查执行顺序或资源争用时使用 `-Jobs 1` 做串行对照。直接运行 CombatStrategy 或 GuardShield 项目时，在 `dotnet run` 参数末尾使用 `-- --jobs=2 --case=场景名`。

每个选中的场景使用独立进程和临时目录。父进程等到所有场景结束，逐项报告通过、失败或超时，有失败时返回非零。终端输出本轮日志目录，其中每个场景有一个同名日志。功能回归脚本每次调用生成独立的构建目录，同一专项也可以同时启动两轮。独立计时基准、审计导出和教程的 `-CompileOnly` 保留各自的输出约定。交战位置功能回归的 `position-*.json` 随各场景日志保存在本轮目录中。

在仓库根目录运行 `./scripts/NpcRetreatRegression/run.ps1 -FleetOnly -GameRoot <1.6 游戏目录> -HarmonyPath <net8.0 的 0Harmony.dll>` 即可并行验证舰队。终端会打印 `Fleet logs` 目录，打开其中的 `<场景名>.log` 可查看断言和异常。例如，追加 `-Case launch-gate` 复跑起飞门禁。舰队场景超时为 120 秒，`-FleetCase` 和 `-FleetJobs` 仍可使用。全部场景名见 [FleetRegressionCases.cs](NpcRetreatRegression/FleetRegressionCases.cs)。

`MapTransitionBoundaryChecks.cs` 随 `NpcRetreatRegression` 默认全套运行，核对统一地图事务入口、外部 `CurrentMap` 交接、连续相机恢复、REF 原样宿主 identity 计划、非聚焦显示开关分别进入 REF 原样地图和 REF 自定义船壳路径，以及共享搬运核心的事务门禁；同时断言该开关不控制宿主帧。它只验证生产接线和离线边界，不替代两版游戏内镜头连续性验收。

`ShipCapabilityChecks.cs` 同时读取 1.6／1.7 跳帮艇 Def，确认其继承原版穿梭机的地形承载与科技要求，同时保留专属建造工时、材料造价、质量、飞行及战术组件。

`ShuttleLifecycleChecks.cs` 的战略地址专项验证口袋图不取得 world tile、确认时冻结来源、`TryLaunch` 提交一致，以及按源 Map／原版运输组登记的短期离图地址只能消费一次并会在 2500 tick 后惰性清理；同时覆盖空 worldtile 的多舰目的地枚举、逐舰身份到达重解析及 Delta-V 口袋图不被 `ShipJob_Arrive` 改投宿主图。`EnvironmentLayerChecks.cs` 对两版真实 `FlyShipLeaving.LeaveMap` IL 断言最终 `TravellingTransporters` 来源也进入同一地址服务，并确认逐舰选项和运输船到达补丁目标在当前程序集上存在；真实 `FloatMenuOption` 依赖游戏 UI 运行时，丢失选项移除与逐舰落格交互留给游戏内验收。

隔离微基准在已编译的同一驱动上设置环境变量 `DELTAV_CRUISE_BENCHMARK=1`，然后运行 `dotnet <本轮构建目录>/NpcRetreatRegression.dll <1.6 Managed目录> <1.6 游戏目录>`；正式全套不设该变量。旧 DLL 与新 DLL 分目录运行，各自预热三轮、串行计时三轮，比较时统一关闭分层编译（`DOTNET_TieredCompilation=0`）。原始输出在忽略目录 `Source/obj/NonCombatCruiseBaseline/`，场景、结果与限制集中于[轮询审计](../doc/轮询审计.md#非战斗巡航前三项优化2026-11-18)。

`NpcRetreatRegression/run.ps1 -CombatManeuverOnly -GameRoot <1.6 游戏目录> -HarmonyPath <Lib.Harmony net8.0 DLL>`：生产持续意图／飞行参考／MPC／真实分配与积分的三分钟闭环，覆盖周期刹车、无收益反向、强轴／弱转向、显式朝向、途中动力下降、极区参考导数、旋转预测模型，以及 AI 日志逐 tick 对拍和设置 Scribe。`MOTION_PERF` 输出规划、QP 和驾驶总耗时；旧 DLL 基线与最新结果集中在[持续机动重构记录](../doc/持续战斗机动重构计划.md)。无武器闭环和独立火力约束检查不能替代实弹交火验收。

有利射位重构使用独立专项，统一传 `-GameRoot <1.6 游戏目录> -HarmonyPath <Lib.Harmony net8.0 DLL>`：

- `NpcRetreatRegression/run.ps1 -AutoVolleyOnly`：高速同向漂移下的动能炮与激光炮，核对逐 tick 瞄准次数、转速、冷却后的发射、对准拒绝与火控耗时。
- `NpcRetreatRegression/run.ps1 -EngagementRegression`：冻结几何的三分钟占位、共用策略配置、风险曲线、单发相对碰撞速度、暂时冷却和供电／弹药门禁，以及真实混装武器／防护改变评分与规划方位。该运动专项不发射实弹。
- `NpcRetreatRegression/run.ps1 -EngagementBattle`：实际火控、发射、激光碰撞和原版建筑／基架毁伤下，固定方位与自动策略的成对比较；另含 2048 次原生基架拦截／破坏对照。固定目标与给定驱动，不含拓扑拆图、船员或完整电网 tick。
- `RailgunRegression/run.ps1 -EngagementForecast`：只读毁伤对照生产碰撞与原版扣血，覆盖不同防护、单发脉冲供能、多格脚印及 2048 发分层掩体统计。
- 编译 NPC 驱动后，直接运行 `dotnet <本轮构建目录>/NpcRetreatRegression.dll <1.6 Managed目录> <1.6 游戏目录> --engagement-fleet-regression`，串行测 1／4／12／24 舰的完整驾驶决策；可追加 `--engagement-profile-window` 获取四舰阶段剖析。有限值检查不代表性能通过，门槛比较仍需三轮串行中位数。

实弹比较和毁伤预测的结果写入 `Source/obj/EngagementForecast`，位置回归的结果位于本轮场景目录。原 `-EngagementBaseline` 与 `--engagement-fleet-baseline` 只用于保存的旧 DLL，不能拿新实现覆盖基线；冻结参数、已通过与未过关项目统一记录在[实施计划](../doc/有利射位与交战收益规划.md#工作树实施检查点2026-11-08尚未交付)。

`GuardShieldRegression/GuardShieldRegression.csproj` 直接编译生产护盾贴图裁剪算法，对拍随机覆盖、UV 范围与退化几何，并测量裁剪重建耗时；运行和验证边界见[守卫盾裁剪检查](GuardShieldRegression/README.md)。

`TutorialRegression/run.ps1` 默认检查教程使用的 prefab、教学流程及委托接线，并验证地面基架主台建立 Ground FoundationShip 身份、原版 Gravship 捕获保留定制主台且不创建 SpaceObject。`-SectorOnly` 独立检查星区资源、12 个叶子类型的默认池、舰船机动、电网、维生及泊位。用 `-Version 1.6` 或 `-Version 1.7` 选择环境，并通过 `-HarmonyPath` 传入对应的 Lib.Harmony .NET 运行时 DLL。

`TutorialRegression/run.ps1` 默认流程包含 `EnvironmentLayerChecks.cs`：对当前版本的游戏程序集逐个解析 `Patch_SpaceEnvironment`、逆重驾驶台与 `CompLaunchable` 战略地址补丁的目标并运行生产 transpiler，断言限定的 `Map.Tile`／`Thing.Tile` 读取全部被替换、补丁目标均能解析。`-Version 1.6` 与 `-Version 1.7` 分别覆盖两版 IL；行为本身留待游戏内验收。

`TutorialRegression/run.ps1 -RangeOnly` 检查试验平台与靶舰的电网、轨道炮连接、自瞄插件、嵌套枪械、武器与终端存读档、护盾预设及射界。可用 `-Case rail-WeaponRange` 单跑轨道炮连接。正式 prefab 由 `TutorialContent/build.py --only WeaponRange ShieldTarget` 生成。

`PrefabRegression/run.ps1` 默认执行原有 Scribe 回归。用 `-PrefabPath` 传一个或多个文件或目录即可检查指定 prefab，目录内递归读取 XML。默认验证 REF 环境数据及原版数字 ID。可独立组合以下要求。

| 参数 | 检查 |
| --- | --- |
| `-RequireEnvironment` | 至少存在一组环境采样 |
| `-RequireRoofCoverage` | 采样格与屋顶及月池格集合一致 |
| `-ExpectedTemperature 21` | 已有的每组采样温度等于 21°C |
| `-ExpectedVacuum 0` | 已有的每组采样真空度等于 0 |

```powershell
$game = 'D:/SteamLibrary/steamapps/common/RimWorld_1.6'
$harmony = '<Lib.Harmony/lib/net8.0/0Harmony.dll>'
& scripts/PrefabRegression/run.ps1 -GameRoot $game -HarmonyPath $harmony -PrefabPath Common/Prefabs/Special
& scripts/PrefabRegression/run.ps1 -GameRoot $game -HarmonyPath $harmony -PrefabPath Common/Prefabs/Tutorial/PrototypeShip.xml -RequireEnvironment -RequireRoofCoverage -ExpectedTemperature 21 -ExpectedVacuum 0
```

教程内容由 [`TutorialContent/build.py`](TutorialContent/README.md) 生成。`TutorialRegression/run.ps1` 使用所选版本的游戏程序集验证课程存档和信号、休眠舱与货架实例化、通讯、飞行控制、公共设施权限和资源路径。模块内容、供电和武器连接可直接用发布 XML 复测。飞行质量、推力和维生模拟仍使用制作记录作为输入。

这些脚本不随游戏执行，也不影响游戏性能。标准构建入口是根目录的 `just build`（1.7）及 `just build 1.6`；共同地图能力的 1.7 回归走 `just test-ref`。保留 1.6 支持期间，不能仅因脚本引用 Unity 或 `Assembly-CSharp.dll` 就认定无用。

| 入口 | 用途与边界 |
| --- | --- |
| `TopologyBenchmark/run.ps1` | 250×250 基架连通性离线对拍与性能比较：原样 TopologyLab、HLT 分层 Euler-tour tree、全量 BFS；[方法与复现](TopologyBenchmark/README.md)、[实测结论](TopologyBenchmark/RESULTS.md)，不代表游戏 TPS |
| `FoundationTopologyRegression/run.ps1` | 直接编译生产拓扑／归属计数／地图服务，与独立 BFS 对拍，含 250×250 场景和缓存生命周期；[接入回归说明](FoundationTopologyRegression/README.md) |
| `WeaponTuningRegression/run.ps1` | 当前 1.7 武器数值／伤害回归；`-OutputAudit` 扫描全部调校组合及现行盾；`-ShieldDurationAudit` 追加候选盾容／恢复、多炮齐射与间歇交火时长对照，均调用生产组件、不改游戏数值，详见其 README |
| `RailgunRegression/run.ps1 -RailgunOnly` | 1.6 轨道炮开火、冷却存读档、共享电网扣费、欠费跳段、回收与电容混装、长炮标定；装弹机与加速段的四向占格和侧槽由两版 `TutorialRegression -RangeOnly` 验证 |
| `RailgunRegression/run.ps1 -EquipmentOnly` | 1.6 电池隔离与短路、反应堆、货柜温控和生命周期、ASF 图形与库存、终端交易、覆盖挂件施工。地面货柜夹具用真实基架 owner 和生产 `PlaceWorker_SpaceWeaponAttachment` 验证温控模块只在声明槽位放行；交易夹具提供真实 Map 必备状态、动态物理域与信标覆盖，使用生产选船、原版信标枚举和成交复核，覆盖货源断开、主台或派系变化及库存离开信标覆盖；覆盖挂件检查用原版 `XmlInheritance` 解析真实 XML，验证两版 Def 一致、全部挂件继承 `DeltaV_SpaceWeaponAttachmentBase`，并用原版 `GenConstruct.BlocksConstruction` 核对蓝图与框架不把炮塔宿主判为阻挡，默认值对照复现阻挡 |
| `RailgunRegression/run.ps1 -EnergyOnly` | 兼容入口，一次选择轨道炮组和设备组，默认并行执行 |
| `CombatStrategyRegression/` | 使用 1.6 生产 DLL 和原版运行时检查策略、曲线和 XML 往返，可用 MSBuild 属性 RimWorld16Dir 指定游戏目录；不替代游戏运行时验证 |
| `NpcRetreatRegression/run.ps1` | 1.6 的战斗、驾驶、结构和生命周期专项；已接 REF，名称不代表只测撤退；`FoundationLifecycleChecks` 验证运行模式 Scribe／主台继任，以及 Ground→Space→Ground 时双模式设备同步且地面无 Frame；`-PlayerFlightOnly` 验证驾驶权限、显式驾驶和原版按键抑制边界、导航参考与任务替换（2026-11-02 共 72 项通过；模拟焦点／按键绑定环境，不启动游戏）；`-SeparationOnly` 验证实际 Mod DLL 的归属、增量断裂检查与出力分离门禁；`-DockingOnly` 验证作业图、对接、地图事务在 REF 计划收集前消费、表示版本失效拒绝、战略选点两处 Map.Tile 的限定改写、地面降落归属会话的幂等收尾，以及战略离场只选择实际 worldtile 源图、不把口袋源的星区地址 POI 当成弃置目标；`-TractorOnly` 验证自动跨船独占与过滤、手动叠力、残骸分离请求、点防伤害分配及坐标／存读档 |
| `MpcRegression`、`EngineeringRegression`、`RailgunRegression` | 1.6 控制器、工程与碰撞链回归；工程专项校验小型／中型采矿光束的无人底座、专用槽、射程／DPS、货箱 8 堆、默认低优先级与默认岩块过滤，以及目标识别 Gizmo 接线；轨道炮数值现状以武器基线及 1.7 回归为准 |
| `RailgunRegression/run.ps1` 默认入口 | 守卫归属使用原版建筑登记和实际基架拓扑。以扣容前后的差值检查同图隔离、断裂与接回、失去与替换主台、归属转移及发生器移除 |
| `PrefabRegression`、`MoonPoolRoofRegression`、`SubstructureDamageRegression` | 1.6 的 prefab、屋顶及基架破坏检查；公共 prefab 实现已迁入 REF |
| `PrefabMarkerRegression/run.ps1` | 直接引用生产 DLL，验证精确／批量 SpaceObject 标记的密度、配置上限、`clusterChild` 产生与后代继承、确定性、带权分布、面积均匀环带、最小间距、重掷种子及单一朝向来源；不启动游戏，也不替代实际 prefab 导出、半透明预览、懒物化和归档恢复验收 |
| `verify_docking_contract.ps1` | 1.6 对接原版签名、XML 字段与翻译核对，不适用于 1.7 API |
| `CombatManeuverSimulation/` | 仅保留历史研究报告与结果；实验驱动已退役，不能把旧数值当成现行武器标定 |
| `align_turret_layer.py` | 按指定转轴整数平移到画布中心，校验源像素完整 |
| `build_weapon_icons.py` | 从正式分层贴图合成舰炮、护盾、轨道炮、导弹蓝图、工程炮塔与牵引器的生产图标；`--rail-loader` 只生成装弹机图标 |
| `build_weapon_heat_masks.py`、`build_shield_prism_mask.py`、`build_cargo_masks.py` | 生成正式蒙版并检查像素与通道 |
| `build_docking_icon.py`、`generate_vacuum_barrier_atlas.py` | 生成正式对接口图标和真空屏障连接图集 |

2026-10-31 按用户选定范围删除 `CombatManeuverSimulation` 的 10 个历史实验文件（5 个 C# 探针、4 个 Python 实验／输入脚本及 `run_mpc.ps1`），保留该目录的 README 和全部结果。它们仅在旧实验驱动内部相互依赖，构建及上述有效回归不引用这些文件。删除前已将当前文件（含 `TacticProbe.cs` 未提交的轨迹记录改动）备份至本地忽略目录 `Source/obj/ScriptCleanup-20261031-042309/historical-experiments.zip`，旁附 SHA256 清单并逐项核验；已提交版本亦可从 Git 历史找回。Python 缓存已清理并忽略。1.6 驱动未在本轮逐个重跑，保留不代表已通过 1.7 运行时验证。

`build_shield_prism_mask.py`：按固定原图生成护盾北侧与中央棱镜灰度图、红通道 `_m` 遮罩；只修改棱镜像素，验证 alpha 与遮罩外像素不变。正式蒙版和材质规则见[武器与护盾绘制](../doc/太空战架构.md#combat-art)。

`doc/art` 保存原稿、各独立版本的代表美术和生成 prompt。合成图承担迭代记录时也按美术归档，文件名中的 `preview` 不决定去留。按版本查阅[美术归档索引](../doc/美术资源施工表.md#art-iterations)。正式生成器只写生产资源。

小型护盾图标的整批重建仍有已知差异，重生成结果与现行 `ShieldGeneratorSmall_MenuIcon.png` 不同，需独立核对。

### EVA 回归

`NpcRetreatRegression/run.ps1 -EvaOnly -GameRoot <1.6 游戏目录> -HarmonyPath <Lib.Harmony net8.0 DLL>` 使用构建后的生产 DLL，覆盖虚拟挂载身份／Scribe／分组隔离、自动／手动／停火三态火控、聚焦不改武装、旋转相机投影、零角速度与接触点速度、0/1/12 外延和多格旋转边界、原版拆除材料链、焊接后效、货舱部分接收／拒收回滚／帧边界取消。仅替代 Unity 场景端点，接收、容量、请求生命周期及后效使用生产实现。`-TractorOnly` 保留月池与点防专项；`EngineeringRegression` 增加 EVA 实际 XML 字段、枚举和继承验证。完整游戏起降、归档恢复及手感由新档验收覆盖。

`NpcRetreatRegression/run.ps1 -SalvageOnly` 保留舰载／EVA 采矿返料、原版拆除链和战损散落检查，并验证未装目标识别器时全部回收、双识别器过滤并集、目标过滤 Gizmo 合组及多选过滤传播；`-EvaOnly` 另检查矿物与拆解返料各自速度范围内的逐堆出射角和速度差异。货箱夹具直接检查真实 SlotGroup 的 8 堆容量、非货箱格保持原版路径、防变质保护及原版过滤设置。`EngineeringRegression` 另检查 `Building_Storage`、岩块允许与默认过滤、默认优先级和源码接线契约；主动 Direct 入箱、原版 Pawn 搬运、满箱落地和存读档仍需游戏内新档验收。

2026-11-04 历史问题专项：`NpcRetreatRegression -EvaOnly` 增加起飞能力／原版门禁转接、同格钢铁捕获差异、激光脉冲复用／相对端点／反射段／重复聚焦／停火和销图清理；`SubstructureDamageRegression` 增加切割十字清顶及建筑保护；`EngineeringRegression` 校验切割器基架必中。`RailgunRegression` 的持续束耗能夹具改用当前 XML 逐 tick 费用，避免沿用旧数值。用户本轮确认历史问题修复效果正常并授权提交。

本轮检查结果：1.6／1.7 构建均零警告、零错误；EVA 77、玩家驾驶 72、牵引 165、对接 142、基架／屋顶 149、弹道／光束 200、工程 8560 项离线检查通过。本轮修改文件的 whitespace 检查和两种语言新增键检查通过；未启动或操作游戏。


星区地图专项：`NpcRetreatRegression/run.ps1 -GlobeOnly -GameRoot <1.6 游戏目录> -HarmonyPath <Lib.Harmony net8.0 DLL>` 验证构建后的生产投影、固定距离缩放、同屏与标签边界、球背／极点、真实剪影尺寸、聚合、独立于缩放的列表、跨容器目标与归档摘要、课程导航角色、书签 Scribe、聚焦坐标不变量及原版窗口输入阻挡；另覆盖原版世界地图按 worldtile 的玩家舰船归组、同区去重、稳定成员顺序，以及公共盟友船可操作但不进入玩家星区枚举。`GlobeFilterChecks.cs` 增加多维组合、任务豁免、草稿隔离／应用、偏好 Scribe、弹体仅投影／散落点、池租约资源复用与换弹种、激光／侵入艇去重和条目回收；真实 Mesh 描边、动态 Gizmo 布局、原版 POI／空 tile 选择及交互手感由游戏内验收覆盖。

2026-11-08 结构失效优化专项：`NpcRetreatRegression/StructureVersionChecks.cs` 随全套回归验证 Map 隔离、事件合并、转图／池复用；选位专项额外检查连续结构／动力通知不提前搜索、不延后期限和不消耗随机流。多舰夹具增加完成工作量、版本发布、分配量与实际 GC 暂停数据，原全局失效时点及性能门槛保留。阶段范围和未完成项以[优化实施检查点](../doc/有利射位与交战收益规划.md#优化实施检查点map-级失效与事件抢占2026-11-08)为准。

武器两档功耗回归位于 `NpcRetreatRegression/WeaponExecutionChecks.cs`，检查可配置待机、原战时功耗、组事件、原版功耗重设与稳定 10000 tick 的同步次数；`RailgunRegression/BatteryIsolationChecks.cs` 检查真实充电额度和余电分配、未武装颜色及电容策略。沿用现有运行入口。
