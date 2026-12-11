<!--
维护者编写要求（保存前逐项检查）：
1. 本文件面向玩家，只记录玩家可见的结果；不是实施手册、调查记录、测试流水账或事故复盘。
2. 已实现内容归入“已完成 / Shipped → 未发布 / Unreleased”的对应分区；尚未实现内容才进入“下一版本计划 / Next version plan”。同一事项不得同时存在于计划和完成分区。
3. 自发完成的修复或体验改进归入“自发常规机制打磨 / General refinements”；用户反馈修复归入“用户反馈解决 / User feedback resolved”，并保留反馈者与原始问题。
4. 中英文紧邻且语义一致。每项只写简洁的玩家结果，原则上每种语言一至两句；删除类名、服务名、缓存、调用链、内部地址或状态、实现步骤和验证过程。
5. 机制细节写入对应专题文档或代码注释；未完成和待验收事项写入 `TODO.md`。完成项不得保留过时进度、调查对话或验证清单。
6. 保存前确认章节归属、唯一性、双语对应和篇幅。
-->

# 更新记录 / Changelog

本文件记录已发布版本的玩家可见变化，并列出下一版本的近期计划。计划项不是已实现功能，也不承诺固定发布日期；完整路线与待验收项分别见 [开发路线](doc/SteamWorkshop/discussions/开发路线%20-%20Development%20Roadmap.txt) 和 [TODO](doc/TODO.md)。
This file records player-visible changes in released versions and the near-term plan for the next version. Planned items are not implemented features and have no guaranteed release date; see the [development roadmap](doc/SteamWorkshop/discussions/开发路线%20-%20Development%20Roadmap.txt) and [TODO](doc/TODO.md) for the complete roadmap and pending verification.

## 下一版本计划 / Next version plan

火控与准星精度（待游戏内验收）：修正大尺度下瞄点、炮口和友军挡线判断的舍入误差，减少普通弹与扇射的重复坐标转换。保留现有开火、资源和冷却规则。
Fire-control and reticle precision (pending playtest): reduces rounding errors in aim points, muzzles and friendly-fire checks at large scales, and removes redundant direction conversions for ordinary and fan shots. Existing firing, resource and cooldown rules remain.

战术搜索与火控优化（开发分支，待游戏内验收）：默认 AI 根据附近火力、炮塔转向和冷却选择射位，以船体中心为瞄准目标，并倾向利用机动优势绕侧。玩家指定部位、自定义精细策略和实际命中、开火规则保留；搜索卡顿与战斗体验待新档复测。
Tactical search and fire-control optimization (development branch, pending playtest): default AI chooses positions using nearby firepower, turret traverse and cooldown, aims at hull centers and favors flanking with a mobility advantage. Explicit part orders, custom detailed strategies, hit rules and firing checks remain; search stalls and combat behavior need a new-game playtest.

弹体性能与三维命中迁移（开发分支，待验证）：采用贡献者的弹体筛选、有厚度目标与球形守卫盾命中规则，清除迁移过程中另加的回退。修正尺度换算导致的短线段误排，实际交火流畅度仍待验证。
Projectile performance and 3D hit migration (development branch, pending validation): adopts the contributor’s filtering, finite-thickness targets and spherical guard-shield hits, removing fallbacks introduced during migration. Corrects short-segment rejection caused by scale conversion; battle performance still needs validation.

大船碰撞与战损性能优化（开发分支，待游戏内验收）：使用连续世界朝向和球壳平面近似，减少船体接触与局部破损的重复计算，保留选择性命中规则。NPC 撤退守卫与威胁预测已适配；换锚误差、耗时和内存代价单独记录，SIMD 未接入生产。
Large-ship collision and damage optimization (development branch, pending playtest): uses continuous world-space orientation and a planar shell approximation to reduce repeated hull-contact and damage work while preserving selective-hit rules. NPC retreat, guard orientation and threat prediction use the same pose model. Reanchoring error, runtime cost and memory are documented separately; production SIMD is not enabled.

舱口显示与起飞提醒（待游戏内验收）：去除维护直梯与舱口贴图外围留白。舰顶仍存在时，逆重起飞确认窗口会提醒舰顶结构未固定、飞行时将丢失，需先检查重要人员与物品。
Hatch visuals and takeoff warning (pending playtest): removed outer padding from maintenance ladder and hatch sprites. When a roof map still exists, the gravship confirmation dialog warns that unsecured roof structures will be lost in flight and asks players to check for important personnel and items.

维护舱口（待游戏内验收）：针对开发者反馈的舰顶往返繁琐、机械体尸体无法搬回舰内的问题，新增舰内维护直梯与舰顶维护舱口，通过原版入口窗口双向转移人员和货物。舰顶按实际内容变化自动回收；修复最后一名被选中的人员从舰顶出舱后丢失聚焦的问题。
Maintenance hatch (pending playtest): addresses the developer's feedback about cumbersome roof access and retrieving mechanoid corpses. An interior ladder and roof hatch use the native portal dialog for two-way personnel and cargo transfers. Empty roofs are reclaimed as their contents change; focus follows the last selected pawn departing into space.

@mikechu：反馈一个问题，不知道是不是我没找到正确的使用姿势，但是我在原版地面上发现迫击炮无法强制攻击了，炮弹上膛了，人就一直坐在那里，瞄准的扇形都出不来。开启了地面模式，没开点防，没动过角度设置。并且我disable这个模组之后就能用了。希望能有所帮助。
- 这个应该是做兼容的时候引入的bug，这两天我尽快修……

登舰测试平台（待游戏内验收）：双船测试和 POI 可选空置的轨道中继平台。God 模式可配置人员和机械体的机型、派系与主武器，并从高级驾驶面板将船员及其编队保存为可复用的 prefab。人员标记可与门、电线同格，编辑时保留原位，展开时优先在该格生成人员。
Boarding test platform (pending playtest): an uncrewed orbital relay is available for two-ship tests and prefab POIs. God mode lets authors set crew and mechanoid kinds, factions and primary weapons, then export the crew and their formation from the advanced piloting panel. Crew markers can share a cell with a door and a conduit, stay there during editing, and spawn their pawn there when the cell is available.

- 为跳帮艇被击毁时的乘员死亡补充明确通知？单纯爆开把乘员无伤扔出来？

## 基于收集的用户反馈的正在排期的需求（排名不分先后）

@某光头的神棍先知（bilibili）：希望能兼容VGE，我要造10000格以上的超级大飞船去肘击敌人，最好把VGEC2的敌方飞船和战斗空间站也做成可以这样战斗[doge][doge][doge]
- 考虑禁用VGEC2的飞船战斗机制，但是适配其武器，将其事件触发转接到DeltaV的类似袭击事件生成上——需要明确VGE的飞船推进器可能不足以承担DeltaV的战斗要求，可能会在转向能力限制下做出愚蠢的行为

@亚空间魔丸丰川祥子（bilibili）：可以弄成对30以下的伤害免疫?（指毁伤效果）
- 我搞完手头这些会考虑给个可以调的设置阈值，默认0
- 不对，我得考虑点防……只让墙有这种特性？

@悲鸣的行间距（bilibili）：弄个反跳帮护盾出来?范围小而且精贵，在敌舰上有限分布给玩家弄些漏洞出来，然后给跳帮船上个技能检测，设定上高xx的驾驶员能辨认出这种护盾并且做紧急机动，让跳帮艇只被护盾弹飞，然后船员只受轻伤(环世界设定上还是有z轴可用的），技能值太低就机毁人亡，manba几率高就出发前给警告，顺带能解决不同玩家面对敌人跳帮的问题(后期铺满反跳帮护盾，中前期用事件给一两个来保护核心区域)

@某光头的神棍先知：只要跳帮艇能否着陆是按照血量来判断而不是强行取代原建筑，撞上血量极高的外墙建筑会导致跳帮艇自己被撞毁就行[doge]

@Alexquiet：could you please increase the quantity of goods available at stations?
- 这个功能现在其实有点占位的感觉……目前其核心机制其实是直接调用原版商人库存生成器，所以原版商人卖多少它就在补货时使用多少货物替换供货的锁定货柜的内容（会强制预留1/3的空间用来放玩家卖出的货物，所以总是不会满）。实际数量我还没有做好平衡。贸易系统仍是一个占位符，仅在此处用于演示。除了这个空间站，其他所有贸易站都有自动生成的布局和货柜接线，不保证能正常工作。我们还计划在“空间站自给自足”开发目标完成后，对贸易系统进行大幅重构，替换掉目前这种实际上只是原版商人的机制

@jeff_steveng之前报告的归档空间站无法还原的问题已在未发布版本修复。但还有个遗留计划：空间站自维持尚未实现，在那之前玩家离开后 NPC 船员仍可能饿死。

@C鼬柠檬茶（bilibili）：空间站仓库里的东西免费拿真的没问题吗，我前期就靠这个苟着
- 当前空间站仓库里的物品可以直接拿。考虑给非封存态的货仓也加基于派系的去用判断，应该不需要影响其他储物设备，否则一些mod给玩家的“来自盟友的战前补给”就会很黑色幽默
- 最好把空间站自维持搞定后再做

@C鼬柠檬茶（bilibili）：当前空间站的地板和地基没有拆除鉴权
- 最好把空间站自维持搞定后再做

## 一些低优先级优化类
目前这个开局是重脚本做的，还不是很通用……

## 一些俺寻思

一些不在计划里，也不一定会做的突发灵感。但如果大家特别喜欢里面某些想法的话可以说一声，我会进一步进行实现成本调研，如果不会带来很多麻烦的话我会在推进计划的空档将其做出来

- 缴获海盗通讯器，诱骗海盗货船到埋伏点
  - 相同逻辑也可以做“盟友通讯器呼叫盟友飞船增援”的玩法
- 在某些任务里搭乘盟友的跳帮艇，和十几个其他盟友跳帮艇一起进行饱和式跳帮
- 类似红警3的日冕mod里的神州阵营的建造机制，让逆重核心可以以飞行姿态无线从货柜取货，快速建造飞船上的蓝图，以此让玩家可以快速修复外壳、更快恢复战斗力（Nostos-Frame转生了属于是）。不过也可能单纯给EVA工程框架提供类似的能力，这部分暂时还没做详细规划

## 已完成 / Shipped

### 未发布 / Unreleased

#### 核心开发路线进度 / Core development progress

机械体出舱适配：按重量等级默认启用轻型、中型，重型和超重型默认关闭。新增「机械体适配」设置页，可按重量、Mod 来源或逐机型配置出舱攻击与登顶钻孔能力，修改需重启游戏。
Mechanoid sortie adaptation: light and medium classes are enabled by default; heavy and ultraheavy classes are disabled. A new Mech adaptation tab lets players configure sortie attacks and roof drilling by weight class, source mod or individual type. Changes require a restart.

- 机械体袭击者可编队登顶，钻穿船壳进入舱内。舰炮击伤守卫时，听到警报的同阵营机械体各自出舱，起飞后按本机预设追击最近的合法目标。舰队可指定第一艘直属子舰在主舰被毁后接任。
  Raiding mechs can board in formation and drill through the roof. When ship fire wounds a guard, allied mechs that hear the alarm launch independently and respond to the firing vessel according to their own orders. A fleet can promote its first direct subordinate when its leader is destroyed.

- 机械体钻出的裂口会缓慢扩大，可派建筑人员上舰顶修补，也可在舰内拆除该格屋顶后重建。
  Hull fractures continue to spread after drilling stops. Send a builder onto the roof to repair one, or replace the damaged roof tile from inside.

#### 用户反馈解决 / User feedback resolved

本次反馈：「人员精确打击敌方机械体后，机械体起飞反击，但打掉人员后不再索敌附近的飞船，与敌对基架飞船的行为差异很大」。

- 受击现在只触发出舱；起飞后进入状态机的追击策略，由本船执行器自动攻击最近的合法目标（人员与穿梭机用个人火控，可钻孔的机械体对基架舰登舰），不再依赖受击事件或锁死单一攻击者。所有非玩家船都由状态机执行追击并默认使用自动舰队任务；没有作者行为图的船在实例化时获得默认追击策略并建立运行时，作者明确设置的忽略仍生效，Flee 节点按设定距离自主撤离；NPC 撤退与守厂仍是独立覆盖节点图的生存逻辑（待游戏内验收）。
  Being hit now only triggers a sortie. After launch the ship follows its state machine's pursuit policy and attacks the nearest legal target with its own executor: personal fire control for personnel and shuttles, and roof boarding for drilling mechs against foundation ships. It no longer depends on the damage event or a single attacker. Non-player ships without an authored behavior graph receive a default pursuit policy when instantiated, while explicit Ignore or Flee settings are preserved. NPC retreat and shipyard guard remain independent survival logic that overrides the node graph.
#### 用户反馈解决 / User feedback resolved

@Scary Terry：Issues getting into the training ship right at the start. There is no soft dock area or exit into space. I do not understand how to get on the training ship due to no actual air lock. The guide says get your suit on and go through the air lock into the training ship. Any help would be great
@Reestock：I'm getting the same thing as @Scary Terry. Spawning a moon pool with dev mode is the only way to get my colonist to enter EVA, and even when I get to the ship it doesn't have any interactions to continue the quest.
- 这个问题很可能源自 0.2.0 版本。该版本对地图处理方式进行了重大调整，旨在提升兼容性，但我却忽略了针对入门教程的回归测试。已修复，同时优化了健壮性
  This issue likely stems from version 0.2.0. That update included a major overhaul of how maps are handled to improve compatibility, but I overlooked the regression testing for the introductory tutorial. Fixed, with improvements to robustness.

- 教程改用残骸＋教练机、船厂＋原型机两份组合 prefab，保留四份独立资源；修复初始泊位生成失败及组合通道缺少耐久字段导致的开局中断。
  The tutorial now uses combined wreck/trainer and shipyard/prototype prefabs while retaining all four standalone resources. Fixed initial berth generation failures and new-game generation interrupted by missing passage health fields.

本次反馈：「有fog的飞船起飞后留下一片fog」。

- 飞船搬离前清除搬走区域的源图迷雾，避免原处留下迷雾块。
  The departing area is revealed on the source map before the ship is removed, preventing leftover fog patches.

本次反馈：「会报有基架上有玩家归属建筑但没有驾驶台的持续警告」。
- 同一飞船各地图层共享船体归属和主驾驶台，维护舱口不再误报缺少驾驶台；真正没有主驾驶台的结构仍会警告。附加层归属随主图更新，仅主图允许玩家改划。
  Ship layers now share vessel ownership and a primary console, removing false missing-console warnings from maintenance hatches while preserving warnings for structures without a primary console. Additional layers follow primary-map ownership; only the primary map allows ownership editing.

本次反馈：「月池力场顶需要渲染成半透明蓝色（也就是原本的材质），同时也要和常规基架一样有高光和阴影」。
- 月池力场顶恢复半透明蓝色、实色连接外沿及高光阴影；普通屋顶与力场顶均按下方实际地形绘制，使用相同的连接规则。
  Moon-pool force-field roofs now show translucent blue surfaces, opaque connected rims, highlights and shadows. Ordinary and force-field roofs both render the terrain beneath them with the same connection rules.

本次实测反馈：「屋顶地形做成基架子类，但是不提供承载能力」；「基架化让其渲染变得很奇怪」。

- 切割炸弹背包的破基架模式可切开舰顶，同步移除下方天花板并让人员和物品落入舰内；破墙模式保留舰顶。屋顶可行走，但不支持建筑建造。新生成舰顶使用太空底层，避免逐格岩缘图案；保留旧版虚空地形定义。
  Cutting bombs in foundation mode can open ship roofs, remove the matching ceiling and drop pawns and items inside; wall mode preserves the roof. Roofs remain walkable but cannot support buildings. Newly generated roofs use a Space base to avoid per-cell rock borders, while the legacy Void terrain definition remains available.

本次实测反馈：「当前在屋顶上爆炸反而没有摧毁屋顶。」

- 手榴弹可炸开完整舰顶；屋顶地形消失时，同格天花板同步移除，人员和物品沿原流程下落。裂口被炸毁、钻穿或自行扩大至贯穿也会打开屋顶，修满则保留。
  Grenades can break intact roof sections. Losing a section removes the matching ceiling and triggers the existing fall handling for people and items. Fractures open the roof when destroyed, drilled through or fully widened; full repairs preserve it.

本次实测反馈：「目前在无顶的小行星地形和紧邻真空的小行星地形仍然无法出舱。」

- 人员可以从露天岩面或紧邻真空的岩缘手动出舱。自动出舱会优先使用脚下的出口，也能寻找可达的岩缘；舱外人员可以落回选定的岩面。
  Personnel can launch from uncovered asteroid ground or a rock edge directly beside vacuum. Automatic EVA uses the current cell when possible or finds a reachable exit. Returning personnel can land on the selected rock surface.

- 修复机械体钻孔声难以辨认、舰顶火花微弱、舰内看不出受钻位置的问题。钻孔时能听到一重一轻的金属双敲，舰顶可见钻头前方的喷溅，舰内可凭顶板落下的火星定位受钻格。
  Mech drilling now produces a distinct heavy strike followed by a lighter tap. Sparks spray ahead of the drill on the hull and fall from the affected ceiling tile inside, showing the crew where the breach is forming.

- 修复开启「查看船壳」后露天平台上的设备和机械体消失的问题。本船及邻船都保留真实主图。查看船壳无需生成舰顶图，搬走最后一件舰顶载荷后，镜头和驾驶仍在原船。
  Fixed equipment and mechanoids disappearing from open platforms in hull view. Each ship keeps its live map. Viewing a hull creates no roof map, and clearing its last occupant or item preserves the camera and helm on the same ship.

- 修复在舰内或舰顶点击另一艘船露出的船壳无法切图的问题。点击后相机对准被点中的位置，按住鼠标期间切层或切图会取消这次点选。
  Fixed clicks on another ship’s visible hull failing to switch maps from the interior or roof. The camera centers on the clicked point. Switching layers or maps while holding the mouse button cancels the click.

- 修复舰顶缺少船壳光影、炮塔头、护盾和推进火焰，以及邻船在真实地图模式下遮住聚焦船的问题。两种模式下，舱外人员和独立飞行的穿梭机都显示在聚焦船上方。
  Fixed missing hull lighting, turret heads, shields and engine plumes in the roof view. Neighboring ships now stay behind the focused ship in both display modes, with spacewalking pawns and free-flying shuttles in front.

@mikechu：反馈一个问题，不知道是不是我没找到正确的使用姿势，但是我在原版地面上发现迫击炮无法强制攻击了，炮弹上膛了，人就一直坐在那里，瞄准的扇形都出不来。开启了地面模式，没开点防，没动过角度设置。并且我disable这个模组之后就能用了。希望能有所帮助。

- 修复原版迫击炮在地面模式下装弹、有人操作后仍无法强制攻击的问题。舰炮在地面模式下按原版炮塔逻辑索敌和开火，由炮塔自己的停火开关控制。舰船解除武装、停用武器组或下令停火时，地面炮手仍会留岗。
  Fixed an issue that prevented a loaded, manned vanilla mortar from firing at a forced target in ground mode. Ground-mode ship turrets now acquire targets and fire using vanilla turret behavior and obey their own hold-fire toggle. Ground gunners stay at their posts when the ship is disarmed, their weapon group is disabled, or the ship is ordered to hold fire.

本次实测反馈：「当前似乎导弹发射架总会把自己炸掉？」

- 导弹架炮口前移半格。舰载导弹只追踪和命中敌对目标，离架或掉头穿过母舰时均可安全通过。命中敌舰后的爆炸仍可能波及附近友军。
  Moved the missile launch point half a cell forward. Ship-launched missiles track and hit only hostiles, so they clear the launcher and can turn back through their own ship safely. Explosions on enemy ships can still damage nearby allies.

本次实测反馈：「当前似乎人员出舱可以自动切换屋顶显示模式，但是人员登舰却没有」。

- 显示层与船壳模式改由同一策略决定：聚焦舱外人员或独立飞行的小艇时固定显示其飞行图并开启「查看船壳」；从殖民者栏跳到某个人时，按他所在图决定模式（舱内看舱内，舰顶及舱外看船壳），人员经过维护舱口换层时也跟随其新层；人员登顶、登舰到无顶区域，以及跳帮艇硬对接（含撞击侵入）和基架船对接完成时，显示实际落点所在层——舰顶图开启船壳，舱内主图关闭。点击另一艘船的外壳或使用星图聚焦不改变模式；玩家手动切层或切模式仍即时生效，直到下一次这类事件（待游戏内验收）。
  Display layer and hull view now follow one policy: focusing spacewalking personnel or a free-flying shuttle always shows its flight map with View ship hulls on. Jumping to a pawn from the colonist bar uses the pawn's own map (interior view inside, hull view on the roof or in space), and crossing the maintenance hatch follows the pawn's new layer. When personnel step onto the roof, board through an uncovered area, or a shuttle completes hard docking (including ramming intrusion) or a foundation ship docks, the layer actually landed on is shown - the roof map with the hull view on, or the interior map with it off. Clicking another ship's rendered hull or focusing from the globe keeps the player's mode, and manual layer or mode switches still take effect immediately until the next such event.

#### 自发常规机制打磨 / General refinements

- 侧栏操控区改为可组合控件：人员不再显示炮手重派和战斗命令，shuttle/EVA 保留硬对接操控；基架船、shuttle、EVA 与舱外人员共用同一套火控模式与武器组面板。
  The sidebar controls are now composed from reusable widgets: personnel no longer show gunner reassignment or combat orders, shuttles and EVA keep hard-docking controls, and foundation ships, shuttles, EVA and personnel share the same fire-control and weapon-group panel.

- 「手动集火」的“常规／精确打击”现在也提供给 shuttle、EVA 和舱外人员；人员精确打击按真实武器炮口到瞄点的距离设置定时引信。
  Manual fire’s Standard and Precision Strike modes are now available to shuttles, EVA and personnel as well; personnel precision strike uses the real weapon muzzle-to-aim distance for its timed fuse.

- 舰队行为图的 Flee 节点新增独立的“撤离触发距离”（0 = 自动：POI 加载距离 + 100），悬停标签或输入框可看到当前自动值；不再复用“建议交战距离”。
  Flee nodes in fleet behavior graphs now have a separate flee trigger distance (0 = auto: POI load distance + 100), with a hover tooltip showing the current automatic value; the suggested engagement distance is no longer reused.

### 0.2.0 — 2026-12-05

#### 核心开发路线进度 / Core development progress

- 添加舰队系统，可以在底部「舰队」标签中以树状视图管理飞船的主从关系
  Added a fleet system, allowing you to manage the hierarchical relationships between ships via a tree view under the "Fleet" tab at the bottom.

- 提供了基于状态转移图的行为编程机制，目前版本提供了一些基础预设，比如人员里队长出舱/登舰后队员跟随出舱/登舰并协同射击，又比如舰载机完成攻击后自动返航补弹之类的
  Implemented a behavior-programming mechanism based on state-transition diagrams. The current version includes several basic presets—for example, squad members can be set to automatically exit or board a ship alongside their captain, or coordinate their fire; alternatively, carrier-based craft can be configured to return for rearming automatically after completing an attack run.

- 添加了舰载机系统，当前只提供了一种轰炸机，但是其性能和战斗方式仍然有待改良（说实话这已经改了不知道多少版了，从直接建造穿梭机型的中型速射炮艇，到机库放飞的大量蜂群小型速射拦截机，再到直接顶着火网撞过去的自爆艇，又到现在的轰炸机……这也是为啥这个版本卡了这么久）
   Added a carrier-based craft system. Currently, only one type of bomber is available, though its performance and combat mechanics are still subject to further refinement. (To be honest, this feature has gone through countless iterations—evolving from medium-sized, rapid-fire gunships, to swarms of small, rapid-fire interceptors launched from hangars, to suicide craft that charge straight through enemy fire, and finally to the current bombers. This is precisely why this update took so long to release.)

#### 用户反馈解决 / User feedback resolved

@未知者-RX（bilibili）：无法识别敌我空间站
@上海最优质的上市公司：能否在详细地图界面显示目标与殖民地的关系情况或者将右边列表里面的敌对派系的名称直接标红
- 星图和详细星图侧栏的地点名称现在按与殖民地的关系着色：己方与盟友为绿色，中立为天蓝色，无主为白色，敌对为红色。侧栏派系名使用派系自身颜色，地点图标沿用原有配色。
  Location names on the star map and in the detailed map’s sidebar now show their relation to the colony: green for player and allied locations, sky blue for neutral, white for unclaimed, and red for hostile. Sidebar faction names use each faction’s own color. Location icons retain their original colors.

@-：在使用原版绘制飞船（也就是绘制显示飞船内部）的情况下，时间位于夜晚，且有多个小地图实体的情况下，夜晚的黑暗滤镜会反复叠放导致极度黑暗，在小行星带、多实体区域尤为严重
- 修复原版内部绘制模式下小行星带等多实体区域夜间过暗的问题。环境天色只绘制一次，邻图保留舱灯和屋顶明暗。
  Fixed excessive nighttime darkness in asteroid belts and other multi-map areas when showing ship interiors. The sky tint is applied once, and neighboring maps retain their local lighting and roof shading.

@理性蒸发A+：教程惊艳到我了。然后在试用逆重引擎的时候发现会摧毁原地图。再上天就直接闪退了。bug有点吓人，但是真的很好玩，加油啊！
- 逆重起飞现在完全沿用原版及其他 Mod 对源图是否销毁的决定：无逆重锚时由原版摧毁实际源图，有锚或外部补丁保留时 Delta-V 不再补删。
  Gravship launch now fully respects vanilla and other mods' decision to destroy or preserve the source map: vanilla destroys the actual source map without a grav anchor, while Delta-V no longer performs a second deletion when an anchor or external patch preserves it.


#### 自发常规机制打磨 / General refinements

- 独立飞行的人员、EVA、穿梭机和无人机现从甲板上方进出月池。
  Personnel, EVA suits, shuttles, and drones in free flight now appear above the deck as they enter or leave the moon pool.

- 原版世界地图不再绘制或点击逐舰剪影。玩家舰船改为按真实 worldtile 显示星区外轮廓；选中 POI 或空星区后，底部以逐舰动态剪影 Gizmo 显示舰名和身份编号，并可聚焦对应舰船。POI 现在保持原版真实选择，检查面板、原版命令和永久删除入口均可正常使用。
  The vanilla world map no longer draws or clicks individual ship silhouettes. Player ships now mark their real worldtile with a sector outline; selecting a POI or empty sector adds one dynamic-silhouette gizmo per ship with its name and identity, which can focus that vessel. POIs retain native selection, so their inspect pane, vanilla commands, and permanent-delete action remain available.

- 教程赠送的原型机机头现在并列设置驾驶台与通讯台，两者的操作格均朝向舱内通道；玩家可以直接使用船上通讯台联系星界边境并提交后续任务。
  The tutorial prototype now places a pilot console and comms console side by side at the bow, with both interaction cells opening onto the interior aisle. Players can contact Starbound Frontier and submit later tutorial objectives directly from the ship.

- 人员 prefab 标记生成的 Pawn 现在会按所属派系的科技等级配发武器：原始时代使用短弓，中世纪使用反曲弓，工业时代使用突击步枪，太空及更高科技使用电荷步枪。
  Pawns generated from personnel prefab markers now receive weapons matching their faction's tech level: short bows for neolithic factions, recurve bows for medieval factions, assault rifles for industrial factions, and charge rifles for spacer or higher factions.

- 空白扩建模板改为只有驾驶台和 3×3 裸露基架，不再预铺金属地板，便于玩家从底层基架开始设计和铺设自己的甲板。
  The blank expansion template now contains only its pilot console and a 3×3 exposed gravship substructure, without preinstalled metal flooring, so players can design and lay out their own deck from the foundation up.

- 新增内置特殊 prefab `Special/Hiigaran Carrier (Block II).xml`。这是受《Homeworld》舰船设计启发的非官方玩家创作内容，不包含原作模型、贴图或音频；参考来源与权利声明见 `THIRD_PARTY_NOTICES.md`。
  Added the bundled special prefab `Special/Hiigaran Carrier (Block II).xml`. This unofficial fan-made content is inspired by a Homeworld ship design and includes no original models, textures, or audio from that game; attribution and rights notices are recorded in `THIRD_PARTY_NOTICES.md`.

#### 修复 / Fixes

- 修复普通及第三方兼容穿梭机在飞船地图上无法使用原版「发射」的问题；返回太空时现在可以选择星区内的具体飞船并指定降落位置。
  Fixed ordinary and compatible third-party shuttles being unable to use vanilla Launch from ship maps. Returning to space can now target a specific ship in the sector and choose its landing position.

- 跳帮艇现在与普通穿梭机一样可在普通地形建造和停放，并继承相同的科技要求；其额外工时与材料造价保持不变。
  Boarding shuttles can now be built and parked on ordinary terrain like passenger shuttles, and inherit the same research requirement while retaining their higher work and material costs.

- 修复切换舱内／舱外作业、人员出舱和各类飞船起飞／分离时可能出现的整帧黑屏、母舰短暂消失或镜头位置偏移
  Fixed possible full black frames, brief disappearance of the carrier map, or camera-position shifts while switching orbital-work maps, sending personnel outside, or launching/separating any vessel type.

- 教程现在会记录指定教练机与指定残骸的真实对接完成事件，即使玩家提前完成回收。原残骸表示被搬空并注销后，提交驾驶课程仍会正常进入回收阶段，不再把已经完成的回收误判为训练设施丢失并触发闪退。
  The tutorial now records a real completed docking between the designated trainer and recovery wreck even when recovery is performed early. After the emptied wreck representation is retired, completing the flight lesson proceeds to the recovery stage instead of treating the already completed recovery as a missing training asset and crashing.

- 非聚焦船壳的地板、裸露基架和屋顶甲板面现在与原版地图共用逐格地形材质与喷漆颜色，不再回落到地形定义的默认色。
  Floors, exposed gravship substructure, and roof deck surfaces in non-focused ship shells now use the same per-cell terrain material and paint color as the native map instead of falling back to the terrain definition's default color.

- 修复逆重飞船降落到空轨道格后，空太空地点在星图上显示缺图占位的问题。
  Fixed empty-space locations displaying a missing-texture placeholder on the star map after a gravship landed on an unoccupied orbit tile.

### 0.1.4 — 2026-11-29

#### 用户反馈解决 / User feedback resolved

@瓦斯气体（bilibili）：问下左边的操作菜单能不能移动，会跟角色日志和装备按钮形成干涉
- 左侧操作面板现在可以拖动、缩放和折叠，并可在模组设置中恢复默认布局。调整后的布局会自动保留。
  The left control panel can now be moved, resized and collapsed, with an option in Mod Settings to restore its default layout. Layout changes are saved automatically.

@未知者-RX（bilibili）：新问题，我去一次太空拿逆重核心，之后这个太空据点就跟激活了一样一直在刷事件[热]还没法遗弃这个据点
- 太空降落不再自动把轨道地点变成玩家家园；预设轨道殖民地不受影响。逆重锚可把可到达的轨道地点建立为原版定居点，并阻止地点休眠或归档，但带锚船体不能飞行。拆除最后一座锚不会自动取消定居点；硬对接的逆重飞船在此启动逆重引擎会摧毁整个地点。世界地图另有带警告的永久删除入口，仅供第三方 Mod 持续向地点安排事件时应急使用。完整说明见 Workshop 讨论区《原版机制调整》。
  Space landings no longer automatically turn orbital locations into player homes; preset orbital colonies are unaffected. A grav anchor can establish a reachable orbital location as a vanilla settlement and prevents that location from becoming dormant or archived, but an anchored ship cannot fly. Removing the last anchor does not automatically abandon the settlement; starting the grav engine of a hard-docked gravship there destroys the entire location. A clearly warned permanent-delete action is also available on the world map as an emergency measure when third-party mods keep scheduling incidents there. See “Changes to Vanilla Mechanics” in the Workshop Discussions for full details.

@45姐的钢板胸甲：经过进一步测试和ai辅助，我在逆重飞船基架上建造完货柜，然后在货柜那个黄色格子的插件槽位上放置温控插件，无法放置蓝图，开发者日志里看不到报错，左上角会弹出“货柜温控插件需要支持的地形：逆重飞船建筑”，“请将插件建在兼容武器的插件槽上”这两个提示，前者只在教程送的飞船原本的货柜上出现，后者会在所有货柜上出现。目前仍不清楚是模组冲突还是bug，ai说可能是货柜附件复用武器附件系统出现了问题。而且货柜会同步地图环境温度，导致建了空调也没用:steamsad:希望速修:steamhappy:
- 地面逆重飞船现在可以在起飞前正常安装货柜温控和武器附件；起飞与降落时，已有的地面／太空双模式武器会自动切换模式。货柜仍以地图环境温度为基准，由温控插件调节内部温度。
  Grounded gravships can now install cargo temperature modules and weapon attachments before takeoff. Existing dual-mode weapons switch automatically between ground and space modes during takeoff and landing. Cargo storage still uses the map temperature as its baseline, with temperature modules adjusting the interior.

@不看路的路人（bilibili）：子弹打护盾的声音有些太刺耳了。考虑到模组中似乎也在真空中做了声音适配，把子弹打到护盾上的声音改成固体传导或稀薄空气下传导的沉闷声音会不会更有代入感。
- 护盾受击和失效音效现在更低沉。开火、命中、护盾和引擎启停等战斗音效也会随距离变得更闷，强化真空中的远近感。
  Shield hit and break sounds are now less harsh. Weapon fire, impacts, shields and engine sounds also become more muffled with distance, improving the sense of range in vacuum.

@氘镉殆：eva套装要怎么回飞船,选择月池后一直在原地进不去……试了一下,人可以直接进,EVA不行
- 修复 EVA 登舰时在所选格附近来回移动、无法进入的问题。
  Fixed EVA boarding oscillating around the selected cell without entering.

#### 自发常规机制打磨

- 炮手预留与自动派遣不再选择动物、无法射击或无法到达炮位的 Pawn。
  Reserved and automatically dispatched gunners no longer include animals, pawns unable to shoot, or pawns unable to reach the station.

- 修复从小行星或太空作业图起飞后，火炮错误切换到地面模式的问题。
  Fixed weapons incorrectly switching to ground mode after departing an asteroid or orbital worksite.

- 未适配 RimWorld 1.7 的旧武器 Mod 不再阻止 Delta-V 的其他兼容功能加载；相关武器会被跳过并记录兼容性警告。此保护不会修复旧 Mod 自身的不兼容。
  Outdated weapon mods no longer prevent Delta-V's other compatibility features from loading on RimWorld 1.7; affected weapons are skipped with a compatibility warning. This safeguard does not fix the outdated mod itself.

- 「手动集火」新增“常规／精确打击”模式。精确打击可让炮弹或激光攻击准星所在的小行星地表，玩家可以使用这个机制清扫使用引导开局时落到家园的分离平台上的敌方单位；途中若先撞上护盾或其他目标，仍按正常命中处理。准星落在太空中时，炮弹会继续飞行。
  Manual fire now offers Standard and Precision Strike modes. Precision Strike lets shells and lasers attack asteroid terrain under the cursor, Players can use this mechanic to clear out enemy units that landed on the detached platforms at their home base during the guided opening sequence.; shields and other targets encountered first are still hit normally. Shells continue flying when the selected point lies in open space.

- 改进第三方炮塔兼容性。Milira、联合重工（含三联涡轮激光炮）及 Dead Man's Switch 类武器现在能更正常地跟踪、瞄准和开火。
  Improved third-party turret compatibility. Weapons from Milira, UF Heavy Industrie (including the triplet turbolaser), and Dead Man's Switch-style systems now track, aim and fire more reliably.
  
- 小地图与详细地图的比例尺和经纬网格现在保持一致，方便快速估算距离。
  The minimap and detailed map now share matching scales and latitude-longitude grids, making distances easier to estimate.

- 聚焦没有自动任务的人员、EVA 或穿梭机时，会自动进入手动驾驶；有武器的载具还会自动启用武装和手动集火。
  Focusing personnel, an EVA or a shuttle without an automatic task now enters manual control. Armed craft also enable their weapons and select manual fire automatically.

- 优化了第三方炮塔的冷却指示，现在其会在太空模式冷却期间和重炮冷却一样冒烟。
  Optimized the cooldown indicator for third-party turrets; they will now emit smoke during their cooldown period in space mode, just like heavy cannons do.

- 原版及兼容的第三方穿梭机停在月池或露天甲板上时，可以直接起飞进入太空；乘员和货物会计入飞行质量。
  Vanilla and compatible third-party shuttles can launch directly into space from a moon pool or open deck. Passengers and cargo contribute to flight mass.

- 修正多处英文翻译缺漏和两处中文教程笔误。
  Fixed several missing details in the English translation and two typos in the Chinese tutorial.

### 0.1.3 — 2026-11-27

#### 用户反馈解决 / User feedback resolved

@Soulless Jelu：Enemy EVA Pwans cannot be damaged, They just flying around until the die from hunger =(
- 修复敌方 EVA 人员无法受伤、一直漂浮直到饿死的问题。舱外人员现在按体型判定命中，原生弹丸与高爆舰炮命中后可以正常造成伤害
  Fixed enemy EVA pawns being unable to take damage and drifting until they starved. Spacewalking pawns now use body-size hit checks, and native projectiles and high-explosive ship shells can damage them after a hit. Automatic ship targeting

@jeff_steveng：几个小问题：
1.飞船行驶时会受太阳耀斑影响，考虑到维生系统基本上得靠电力驱动，而且奥德赛本来轨道上太阳耀斑是不造成影响的，可能改一改比较好
2.飞船在飞行而未开启EVA时，小人不会感觉自己在太空，导致星舟永嗣模因的小人会扣心情——虽然本质上是pocketmap的锅，但是还是很难绷
- 第 1、2 条：飞船与空间站口袋图现在按轨道层处理环境与星球层判定，与真实轨道图一致：不再受太阳耀斑影响（日食与极光照常），「太空居所」信条（含复用原版该判定的模因）与「低重力适应」基因在飞船上按太空计算，观星报告、驾驶台航程显示和条件提示使用轨道口径。原版对轨道层的限制同样生效：迫击炮无法操作，帝国的劳工队、劳工帮、三档军事援助、两种无人机打击和运输穿梭机许可，以及天灯节在飞船上不可用。口袋图仍不会被 storyteller 选为事件目标。
  Items 1 and 2: Ship and station pocket maps now follow orbit-layer environment and planet-layer rules, matching real orbital maps: solar flares no longer affect them (eclipses and auroras still do), the "space habitat" precept (including memes that reuse the vanilla check) and the "low gravity adapted" gene treat ships as space, and stargazing reports, pilot-console range readouts and condition tooltips use orbit wording. Vanilla orbit-layer restrictions apply as well: mortars cannot be manned, and the Empire's laborer team, laborer gang, three tiers of military aid, two aerodrone strike permits and transport shuttle permit, along with the skylantern festival, are unavailable aboard ships. Pocket maps are still never chosen as storyteller incident targets.

@未知者-RX（bilibili）：想给炮台加插件小人一定会把炮台先拆掉，再修插件，我只能重新拍炮塔
- 小人给炮塔、轨道炮部件、采矿设备或货柜安装覆盖插件时，不再先拆除宿主。附加弹仓、自瞄、激光与轨道炮电容、轨道能量回收与快速复位、采矿货箱与目标识别器、货柜温控模块现在和电缆一样保留施工格上的既有建筑。
  Installing an overlay attachment no longer makes pawns deconstruct the host first. Auxiliary magazines, auto-aim, laser and railgun capacitors, railgun energy recovery and rapid reset, mining cargo modules and target identifiers, and the cargo temperature module now keep the existing building on their cell, like power conduits.

@未知者-RX（bilibili）：原版的加农炮也不索敌了
- 0.1.2 的自动适配功能引入的bug，错误地将被适配的武器默认模式设成太空战模式了。已修复
  A bug introduced by the automatic adaptation feature in version 0.1.2 has been fixed; it was incorrectly setting the default mode for adapted weapons to "space combat mode."

@Alexquiet：When playing with Ideologies, it appears that colonist roles get reset whenever the ship switches to a different mode.
- 修复启用 Ideology 时，随船切换飞行、舱外作业或对接状态会清空道德导师等单人职位人选的问题；殖民者全部在船上时每次都会触发。搬运瞬间船上人员不属于任何地图，原版在第一名殖民者落图时重数信徒并把职位判为失活。现在搬运期间按原版逆重飞行的方式登记在途飞船，职位人选保持不变。
  Fixed Ideology roles with a single holder, such as the moral guide, being cleared whenever the ship they were on switched between flight, worksite and docking states. This happened every time while the whole colony was aboard: pawns briefly belonged to no map during the transfer, so the base game's believer recount on the first colonist spawn deactivated the role. The ship in transit is now registered like a native gravship flight, and role holders are preserved.

@未知者-RX（bilibili）：建议是和本体开局给的教程一样给个教程白信封或者给个交易教程，比如开局摸到的75铁换几个白银做个演示
- 最后一段领船对话说明本站交易：对接后在西泊口交易终端买卖，站内无人机按飞船的轨道交易信标取货，购入货物放在终端旁的取货柜自取。对话附开发人员注释：贸易系统目前为占位实现，其他贸易站的布局与货仓接线为自动生成、不保证可用，计划在空间站自我维持后重构。
  The final ship handover dialogue now explains trading at this station: dock, then buy and sell at the west berth terminal. Station drones collect cargo through the ship's orbital trade beacon, and purchases are left in the pickup container near the terminal. It also carries a developer note: the trade system is a placeholder for now, other trade stations are auto-generated and not guaranteed to work, and a rework is planned after station self-sufficiency.

@未知者-RX（bilibili）：最重要的，开局我没武器我拿头打第一波袭击😡至少起个斯捷奇金（自动手枪）让我e一局啊，富有冒险家开都有一把电步，空投袭击又必然是高科技派系，发一个战锤一把自动手枪一把重冲完全没问题吧
- 教程开局在队长休眠舱旁新增一把电荷步枪。
  The tutorial start now includes a charge rifle beside the captain's cryptosleep casket.

@jeff_steveng：目前我的存档在靠近最开始的船厂后log会疯狂刷无法restore地图，删掉这个船厂后会报告95号prefabr无法estore。
- 第 4 条：修复带尸体的地图在存成快照后、存读档一次就无法还原的问题。空间站或舰船离远后被存成快照时，只要图上留着尸体（比如空间站船员饿死），读档后它就再也还原不出来：靠近时游戏严重卡顿、日志刷屏。现在快照存续期间会一并保住尸体对应的人物，还原或退役后照常处理。已经出问题的存档按新规则也应当能还原：人物已丢失的尸体会被移除，污渍缺失不再阻止还原，其余内容照常还原。确实无法还原的对象不再反复重试拖慢游戏，改为逐步拉长重试间隔（约 42 秒起、最长一天），并只提示一次。游戏内效果待验证。
  Item 4: Fixed maps that contain corpses becoming impossible to restore after being archived and reloading the save. When a station or ship far away was archived with corpses left on its map (for example, station crew that starved), it could never be restored again after a reload: approaching it caused heavy lag and log spam. The pawns behind those corpses are now kept while the archive exists and handled as usual once it is restored or retired. Saves already affected should restore under the new rules: corpses whose pawn is gone are removed, missing filth no longer blocks the restore, and everything else comes back as usual. An object that really cannot be restored no longer retries constantly and slows the game; retries start about 42 seconds apart and stretch up to a day, with a single notice. In-game results are still to be confirmed.

#### 自发常规机制打磨

- 聚焦非substructure架构（比如穿梭机、eva人员等等）、没有正在执行的自动任务的可控船会自动进入手动驾驶并使用手动火控。
  Controllable ships that do not utilize a "substructure" architecture (such as shuttles, EVA craft, etc.) and have no automated tasks currently in progress will automatically switch to manual control, with manual fire control enabled.

- 射失并远离所有潜在目标的太空弹体会按保守净空降低精确碰撞检测频率，以此优化大量长射程慢弹速弹丸射失后的性能。
  For space projectiles that miss and move away from all potential targets, the frequency of precise collision detection is reduced—while maintaining a conservative safety margin—to optimize performance following the miss of a large volume of long-range, low-velocity projectiles.

- 自动适配炮塔不再要求 Def 声明弹体：原版迫击炮和按已装填弹药决定弹种的 Mod 炮塔现在可以在太空模式开火，爆炸、EMP 与燃烧弹也按各自的原版后效命中。瞄准提前量改用来源实际射出弹丸的速度；太空模式下曲射弹不再受「屋顶下不得开火」限制。来源开火却不产生可接管射弹的炮塔会提示一次并停止太空模式开火，地面模式不受影响。适配分析报告升为 schema 4。2026-11-27 用户实测无误并授权提交。
  Auto-adapted turrets no longer need a projectile declared in their def: the vanilla mortar and mod turrets whose round depends on the loaded shell can now fire in space mode, and explosive, EMP and incendiary rounds hit with their own vanilla effects. Lead is now computed from the speed of the round actually launched, and in space mode overhead rounds are no longer blocked by the "no firing under a roof" rule. A turret whose shot launches nothing capturable is reported once and stops firing in space mode; ground mode is unaffected. The adaptation report is now schema 4. Confirmed in game by the user on 2026-11-27.

- 使用 REF 真实地图绘制时，可见邻船上的原版爆炸现在会正常显示爆闪、烟雾等地图内视效；Delta-V 的宇宙爆炸仍独立绘制。该修复由 REF 1.0.7 提供、。
  With REF native map rendering, vanilla explosions on visible neighboring ships now show their map-local flashes, smoke, and related effects. Delta-V's universe-space explosions remain separately rendered. This is provided by REF 1.0.7.

#### 修复 / Fixes

- 修复舰载点防把舱外人员当作拦截目标、敌舰主炮把附近舱外人员选作攻击目标的问题，手动瞄准直射或者人员飞到火线上仍可能命中。
  Fixed an issue where ship-mounted point-defense systems would target personnel outside the ship as if they were incoming projectiles, and another issue where enemy capital ship main guns would select nearby personnel outside the ship as targets. Note that personnel may still be hit if they drift into the line of fire or if a weapon is aimed manually.

- 修复制导导弹发射后不追踪目标、只沿发射方向直飞的问题。
  Fixed guided missiles flying straight along their launch direction instead of tracking their target.

### 0.1.2 — 2026-11-26

#### 核心开发路线进度 / Core development progress

- 殖民者现在可以穿戴覆盖躯干、具有真空防护的服装进行舱外飞行。基础推进方式与 EVA 工程套装相同，跳跃背包等推进装备可以继续叠加；真空防护不足者仍可活动，但长时间暴露会受伤。缺少舱外活动装备的人员被抛入太空后只能漂浮，需要由其他人员、抓钩或牵引设备回收。
  Colonists can now perform EVA flight while wearing torso-covering vacuum-protective apparel. Their basic propulsion matches the EVA engineering suit, and jump packs or other propulsion gear add to it. Pawns with inadequate vacuum protection can still maneuver but suffer from prolonged exposure. Pawns without EVA-capable gear drift uncontrollably and must be recovered by another pawn, a grapple, or a tractor device.
- 人员可以从月池、开放对接口、露天甲板和真空边缘主动出舱，随后自动进入征召与驾驶状态；也可以飞向月池、开放对接口或其他与真空相邻的可站立位置登舰，不需要撞破船体，也不必先完全停稳。飞行中可以抛出背包货物，但不能更换装备。
  Personnel can exit through moon pools, open docking ports, exposed decks, and vacuum edges, then automatically enter drafted flight control. They can board through moon pools, open ports, or other standable cells adjoining vacuum without breaching the hull or first coming to a complete stop. Inventory cargo may be released in flight, but equipment cannot be changed.
- 舱外人员可以直接使用手持远程武器进行太空射击，保留原武器的连射、冷却、弹药、燃料与充能规则。抓钩可以把使用者拉向结构、让双方可动物体互相靠近，并在接触后收取货物或抱起其他人员。当前支持标准射弹以及多数喷射／扫射武器，并修正 NewRatkinPlus 等第三方持枪显示替换造成的武器朝向问题；即时光束和完全不生成原版射弹实体的武器暂不支持。
  EVA personnel can fire equipped ranged weapons in space while retaining their burst, cooldown, ammunition, fuel, and charge rules. Grapples pull the user toward fixed structures, draw two movable bodies together, and collect cargo or carry another pawn on contact. Standard projectiles and most spray or sweeping weapons are supported, and weapon orientation now works with third-party render replacements such as NewRatkinPlus; instant beams and weapons that never create a vanilla projectile entity are not yet supported.
- 原版、Mod 炮塔与人员武器现共用同一条原生射弹接管链。太空开火保留来源 Verb、弹药、连射与冷却；实际生成的射弹在首次本地 tick 前进入宇宙弹道，命中后由同一实例执行来源 `Impact`，因此爆炸与贯穿后效不再被换算模板替代。静息时不扫描炮塔或射弹；即时光束仍走转换模式，自管制导／特殊飞行默认不自动启用。
  Vanilla turrets, mod turrets, and pawn weapons now share one native-projectile handoff pipeline. Space fire retains the source Verb, ammunition, burst, and cooldown; each real projectile enters universe flight before its first local tick and later executes its source `Impact` as the same instance, preserving explosive and penetrating effects. No turret or projectile scan runs while idle. Instant beams remain converted, while self-managed guidance or special flight is not enabled by default.
- 修复舱外人员射弹接管后，同一次原版 `DoTick` 继续以空 Map 执行 `TickInterval` 的报错。人员与炮塔现在都以宇宙准星为中心线，把各枚 Launch 相对占位中心的位移按来源 Verb 射程换算成角偏移；承载图大小和占位距离不再放大随机抖动，一格图中坍缩的通用 spray 扇面也会按来源参数恢复。
  Fixed an error where a pawn projectile continued into native `TickInterval` with a null map after handoff in the same `DoTick`. Personnel and turrets now share a universe center ray and convert each Launch displacement around its placeholder center into an angular offset using the source Verb range. Carrier-map size and placeholder distance no longer amplify jitter, while generic spray patterns collapsed by a one-cell map are restored from their source parameters.
- 修复原版与 Mod 炮塔在太空模式反复瞄准却不开火：来源 `OrderAttack` 的临时目标现在会在授权预热和 burst 期间保留，占位格也严格遵守来源 Verb 的最小与最大射程。
  Fixed vanilla and mod turrets repeatedly aiming without firing in space mode. The temporary target issued through the source `OrderAttack` now survives the authorized warmup and burst, and its placeholder cell stays within the source Verb's minimum and maximum range.
- 已验证 **The Dead Man's Switch - MobileDragoon** 的太空用龙骑装甲可以提供舱外活动能力，能够携带武器进行一定程度的太空交战，并完成跳帮登舰作战。该结果仅代表已测试装备与流程，不表示该 Mod 的全部内容均已适配。
  The space-rated Dragoon armor from **The Dead Man's Switch - MobileDragoon** has been verified to provide EVA mobility, support limited space combat with equipped weapons, and complete boarding actions. This result covers the tested armor and workflow, not every feature in that mod.

#### 用户反馈解决 / User feedback resolved

@未知者-RX（bilibili）：所以新手教程最后一步怎么搞，我已经占领了逆重引擎给船起了名字但还是不让我交任务说是让我去逆重引擎附近确认什么，我真不知道确认什么了……我是去通讯台交的任务，实际上要站在引擎旁边用通讯器交任务……
- 教程最后一步现在使用原版保存的逆重引擎检查记录。选中殖民者、右键检查任意一台逆重引擎后，即可通过任意通讯台或便携通讯器确认交接；提前检查、离开引擎以及存读档后仍然有效，不再要求通讯时站在赠船引擎旁。
  The final tutorial handover now uses the base game's saved grav-engine inspection record. After a colonist inspects any grav engine through its right-click action, the handover can be confirmed from any comms console or portable communicator. Earlier inspections, leaving the engine, and save/load all remain valid; the pawn no longer needs to stand beside the prototype engine while calling.

@老耗子比你萌：还有自动添加太空模式的炮台优先级疑似太高了点，地面上机械集群的炮塔默认太空模式，导致其无法攻击，整个机械集群只有地狱火炮塔在输出
- 自动获得太空战能力的原版与第三方炮塔现在默认使用地面模式，继续使用来源炮塔自己的索敌、弹药和冷却；玩家仍可手动切换到太空模式。机械集群等地面生成的自动适配炮塔不再因默认太空模式而停止攻击地面目标。
  Automatically adapted vanilla and third-party turrets now default to ground mode, retaining their source targeting, ammunition, and cooldown until the player switches them to space mode. Ground-spawned adapted turrets such as mech-cluster defenses no longer stop attacking local targets because they initialized in space mode.

@老耗子比你萌：在地面补给后发射去太空，起飞结束时当前地图索引越界，随后 Vulkan 崩溃。
- 修复飞船从地面起飞进入太空后可能留下无效地图索引并导致崩溃的问题。起飞结束时会安全切换到仍可查看的地图；没有可用地图时返回世界视图。
  Fixed a crash caused by an invalid map selection after a gravship launched from the surface into space. Launch completion now switches safely to another viewable map, or returns to the world view when none remains.

@寒月融雪（bilibili）：为什么逆重飞船会显示无法到达地面？因为我有一些其他MOD需要到地表上触发/接取（幻想乡物流沃芬“社长”到来事件，米莉拉坠机魔法少女，超凡斯安威斯坦空投）
- 逆重飞船现在可以从 Delta-V 自由飞行区域正常选择并前往地表目的地，即使当前星区没有空间站等地点，或此前的降落地图已经被抛弃。降落到普通地表后的收尾也不再报错。
  Gravships in Delta-V free flight can now select and reach surface destinations even when their current sector has no station or other location, or when an earlier landing map was abandoned. Cleanup after landing on an ordinary surface map no longer errors.

### 0.1.1 — 2026-11-24

#### 核心开发路线进度

- 提供了自动为原版甚至其他mod炮塔添加太空战能力的功能。同时提供了一个“自动适配”设置页，玩家可以手动启用其中被视为“可能引发问题，所以不默认添加太空战能力”的其他炮塔的适配。
  Added automatic space-combat support for vanilla and third-party turrets. A new “Automatic adaptation” settings page lets players manually enable turrets that are supported but not enabled by default because they may cause compatibility issues.
  - 其适配原则是基本上是：尽量保持其原本特性的同时，将其映射为现有速射炮、重炮、激光炮的变种。比如原版的铀弹加农炮就会因为单发射击被归类为重炮，自动加农炮被归类为速射炮。
    The adapter preserves each source weapon's character as closely as possible while mapping it to a rapid-fire gun, heavy gun, or laser variant. For example, the vanilla uranium slug turret becomes a heavy gun because it fires single shots, while the autocannon becomes a rapid-fire gun.
  - 有些mod（比如联合重工、天工铸造）基本上重新搓了武器系统的底层管理，以至于本mod无法将其大部分炮塔识别为炮塔，目前没有额外适配计划
    Some mods, such as United Heavy Industries and Tiangong Foundry, substantially replace the underlying weapon-management system, so Delta-V cannot recognize most of their turrets as ordinary turrets. There are currently no plans for mod-specific adapters.
  - 有些mod（比如墨诺灵）的一些炮塔可能会因为添加了额外的弹仓而产生预期之外的行为导致错误（比如墨诺灵的一些炮塔会在弹仓为空时尝试绘制“缺乏弹药”的变种贴图，但是其在被适配前本身就没有弹仓也没有相应贴图，然后就会报错）
    Some turrets from other mods, such as Monolyn, may behave unexpectedly when an additional magazine is attached. For example, a turret may try to draw a “no ammunition” texture when the new magazine is empty even though the original turret had neither a magazine nor that texture, resulting in an error.

#### 自发常规机制打磨

- 右下角新增真实地图船体渲染开关。开启后，RimExodus Framework 通过源地图的原版绘制流程渲染非聚焦船体，显示完整建筑与地图内容；默认关闭，可随时切回 Delta-V 自定义船壳。（是的，甚至IsoRim都可以！只是注意把IsoRim放在mod list里本mod下面，否则其似乎会覆盖本mod的一些绘制逻辑导致出现奇怪的阴影……虽然放下面也会出现奇怪的影子，但是总归比放上面影子少。目前暂时没有进一步兼容的计划，但如果有人真的很在意这个，可以在评论区呼唤这个影子的兼容）
  Added a bottom-right native map shell rendering toggle. When enabled, RimExodus Framework renders non-focused ships through each source map's vanilla draw path, showing complete buildings and map contents; it is off by default and can be switched back to the Delta-V custom shell at any time.
  - 修复 IsoRim 3D 视图在中键拖拽后重新限制 Delta-V 太空图摄像机范围的问题；普通地图继续保留 IsoRim 的原边界限制。
    Fixed IsoRim 3D middle-button dragging reapplying the camera clamp on Delta-V space maps; ordinary maps retain IsoRim's original boundary.

- 修复从星区内口袋图或同地址的其他地图发射时，误将星区对应 POI 当作出发图并摧毁的问题；现在只有实际出发的同一张世界地图会进入放弃流程。
  Fixed launches from pocket maps or other maps at the same sector address incorrectly treating and destroying the sector POI as the departure map; only the actual source world map can now be abandoned.

- 修复点击原版星球地图的玩家飞船剪影后遗留世界拖拽状态的问题。玩家剪影现在只显示己方飞船；屏幕位置重叠时合并为带数量的代表剪影，点击后可从菜单选择具体飞船。
  Fixed clicking a player-ship silhouette on the vanilla world map leaving world dragging active. Player silhouettes now show only player-owned ships and merge overlapping markers into a counted representative with a ship-selection menu.

- 修复自定义船壳在实体屋顶、月池力场和第三方建筑屋顶交界处错误绘制破口的问题；相邻建筑屋顶现在保持连续，墙、门和气密建筑仍遮住真实屋顶终止边。
  Fixed custom ship shells drawing false breaches where solid roofs, moon-pool force fields, and third-party constructed roofs meet. Adjacent constructed roofs now stay continuous, while walls, doors, and airtight buildings still cover genuine roof ends.

- 修复逆重飞船搬运通过原始屋顶清除入口时未刷新船体结构缓存的问题；月池上的普通船顶移除后会立即恢复力场顶。
  Fixed gravship transfer through the native roof-removal path leaving the ship structure cache stale; removing an ordinary roof over a moon pool now immediately restores its force-field roof.

#### 用户反馈解决

@@UTcurtain：加重一下开门引导。在新手教程开局试了好几次，一直在怼通讯台，打开任何和定位任务都摁过检查过，太空站进去过钢铁也捡过，最后发现是按征召右边的太空生存指导来推进任务。(:steamfacepalm:)
- 把教程引导统一做到了通讯台的星界边境派系交互里，会在第一次与星界边境交互时在通讯台掉落一个附件类型的便携通讯器，装备通讯器的人员可以直接等价于用通讯台呼叫星界边境，以此让喜欢之前交互模式的玩家也能借此继续用之前的交互模式。
  Consolidated the tutorial guidance into the Astral Frontier interaction at the comms console. The first contact now drops an accessory-style portable communicator; a pawn wearing it can contact Astral Frontier as if using the console, preserving the previous interaction style for players who prefer it.

@UTcurtain：全部做到通讯台肯定没问题，这方面的话金鸢尾兰鼠族做的就不错。(也有个交流平台可以直接揣怀里打电话。)我现在在开局的太空站里，卡在了可以右键交互的EVA工程套装，进得去出不来。也能随便拿空间站仓库的各种物资。
- 已为非敌对 EVA、小艇和原版任务穿梭机补充「让己方人员离开载具」命令。图内按原版容器规则下车，单格飞行图等图外舱口会在确认后将活体乘员交给可牵引的太空漂流物链；货物和尸体无需确认。原版整舱「卸载」也复用该事务：取消或交接失败时不提前清理剩余内容与装载状态，整舱成功放出后才清理装载组。
  Added a “Let our personnel leave the vehicle” command to non-hostile EVAs, shuttles, and vanilla quest shuttles. In-bounds occupants use native container placement; out-of-bounds living occupants enter the recoverable space-drift chain after confirmation, while cargo and corpses require no warning. The native full-hold unload command now uses the same transaction and only clears loading state after the complete hold has been released successfully.

@UTcurtain：建议给采矿激光加一个货箱底座，这真空岩自填充塞满了我的飞船空间
- 已将采矿光束改为常规炮座：2×2 小型有一个专用槽，新增的 3×3 中型有两个专用槽，可安装采矿货箱或目标识别器。货箱可以暂存 8 堆采矿产物，满了之后仍会将采矿产物放在采矿光束附近的地上；识别器可以给采矿光束设置采矿产物过滤，不符合过滤条件的产物会被留在太空，不被采矿光束自动吸到船上。
  Mining beams now use standard turret bases: the 2×2 small model has one dedicated slot, while the new 3×3 medium model has two. Each slot accepts either a mining cargo box or a target identifier. A cargo box stores eight stacks of mined material; excess output is placed on the ground near the beam. The identifier adds an output filter, leaving rejected materials in space instead of automatically bringing them aboard.

@UTcurtain：标准姿态-手动驾驶-挪动几下逆重飞船后发射-确认着陆区-切换手动驾驶-尝试移动和选择 。推进器正常发力，但此时我通过定位坐标发现自己根本无法移动，旋转时开始抽搐(角度倾斜和高频角度归正)，这个问题我通过新存档复现了。(之前那份评论是因为我开自动导航就开始抽搐，应该飞船的姿态判断问题)， 解决问题也不是切换驾驶台而是重新进行舱内/外作业按钮切换。
- 已修复：战略降落图现标记为舱外作业图，首次真实出力会将飞船提取到独立飞行图；空轨道降落临时创建的玩家 Home 会在最后一艘船脱离且没有遗留人员、建筑、物品或在途运输后自动删除。
  Fixed: strategic landing maps are now marked as orbital worksites, and first real thrust extracts the ship into an independent flight map. A temporary player Home created by landing on an empty orbital tile is automatically removed after the last ship departs when no pawns, buildings, items, or incoming transports remain.


### 0.1.0 — Alpha 初次发布 / Initial alpha release

- 提供连续飞船宇宙飞行、手动驾驶与自动导航，包括非基架飞船。
  Introduced continuous ship spaceflight, manual piloting, and autopilot, including ships without substructure.
- 提供飞船交战、舰炮、激光、导弹、护盾、自动战斗与跳帮。
  Introduced ship combat, cannons, lasers, missiles, shields, automated combat, and boarding.
- 提供软对接、硬对接、分离、人员与货物转运，以及 EVA、采矿和牵引回收。
  Introduced soft docking, hard docking, separation, crew and cargo transfer, EVA, mining, and tractor salvage.
- 提供按距离归档的宇宙 POI、Prefab 系统、空间站贸易与委托，以及基础太空 POI Prefab。
  Introduced distance-based space POI archiving, the prefab system, station trade and contracts, and the initial space POI prefab set.
- 提供可编辑、可导入导出的星区生成预设。
  Added editable sector-generation presets with import and export support.
- 修复非聚焦船壳拦截地图点击的问题。
  Fixed non-focused ship shells intercepting map clicks.
- 修正教程真空服配置，并补齐 Prefab 植物与相关生成内容的保留规则。
  Corrected tutorial vacsuit configuration and preserved prefab plants and related generated content.

  ## 已拒绝的用户需求（排名不分先后）

@碧海lan天：话说有没有考虑用动量轮来旋转飞船 感觉纯RCS有点奇怪
- DeltaV的飞船工况也更接近现实里的载人飞船，而现实里的载人飞船因为需要在交会对接时平移这种动量轮解决不了的动作，其仍然搭载了大量RCS，甚至平时就以RCS为主要的转向方式
- 现实里主要用动量轮或者类似机制CMG的空间站，也仍然需要RCS，而DeltaV的空间站通常不会面临现实空间站的角度微调要求，往哪一停就不再动了，动量轮的使用场景也很有限
- 动量卸载仍然需要RCS、旋转的动量轮能否拆除、同时有动量轮和RCS转向时用哪个也需要更多的控制复杂度
- 综上，收益有限、工作量不小且潜在风险也不小，至少在alpha阶段不会进行实现。

@jeff_steveng：当距离较远时，自动导航不会沿测底线方向驾驶船只，此外有时会用垂直于船头方向的rcs推进器而不是沿船体方向的主推进器推进
- 应该不是问题，飞船侧推比较强时，同时斜向侧置和后置推进器合力比单独直向后置推进器更大，自动驾驶就会用合力更大的方案
