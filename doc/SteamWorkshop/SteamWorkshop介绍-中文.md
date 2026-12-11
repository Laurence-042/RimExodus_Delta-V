[h1]RimExodus: Delta-V[/h1]

[b]⚠ 本mod目前处于alpha版本，存档数据结构基本稳定，核心机制也相对完善，但是各种机制、数据都仍在频繁变更中，各种内容填充也仍然不足以撑起完整的游玩循环，可以预计有一堆bug和兼容性问题。发布本版本的核心目的在于让感兴趣的玩家能提前体验mod内容，并提供相关的平衡性、后续内容建议。虽然技术上可以中途加入，但因为暂时没有明确做卸载支持，也没进行过充分的相关测试，所以仍然不建议在正式存档中安装。[/b]

[img]https://raw.githubusercontent.com/Laurence-042/RimExodus_Delta-V/master/doc/promo/name.jpg[/img]

有没有想象过，也许 RimWorld - Odyssey 的飞船不用像蚱蜢一样跳来跳去？

有没有想象过，也许 RimWorld 里也可以有连续的结构线速度与角速度？

有没有想象过，也许 RimWorld 的地图不再是一个有限的牢笼，而是一片可以在太空中提供保护的方舟？

那就是这个了！

Delta-V 给《边缘世界：奥德赛》加了连续航行和舰船战斗。

你能开着自己造的逆重飞船离港，在轨道上和别的船并行、对接、开火甚至冲撞。

炮弹、激光和导弹飞过两船之间的太空，角落里还有个载满马润随时准备开启加力撞入敌舰的跳帮艇。

你甚至可以把敌人空间站切下来一块再用牵引光束将其拖走！

[img]https://raw.githubusercontent.com/Laurence-042/RimExodus_Delta-V/master/doc/promo/demo.webp[/img]

[h1]它做了什么[/h1]

简单来说，它把飞船地图解释成了“SpaceObject”，一种可以包含一系列共同运动结构的容器。通过在RimExodus里催熟的RimExodusFramework，将不同SpaceObject同时渲染在视野中，来让飞船的运动不再受地图网格的限制。

[b]篇幅所限，详细说明请参考《开局、靠港与星区设置》。十分建议在游玩前先看下，在跳过开局引导的情况下恐怕会很难理解本mod的一些特性。[/b]

如果想了解 Delta-V 调整了哪些 Odyssey 原版行为、为什么要调整，请参考讨论区的《原版机制调整》。

[list]
[*][b]不需要逆重引擎的飞船[/b]：只要有一个驾驶台和与之相连的基架，就可以被视为一个飞船，装上推进器就能在太空中到处飞。只是需要注意，Odyssey原版那种只有俩后向推进器的小飞船手感会稀烂，毕竟这里飞船的质量、重心、推进器位置和 Delta-V 货柜里的载重都会影响操控。

[*][b]连续的飞船战[/b]：现在你得考虑双方的相对速度、寻找有利射位、攻击敌人防御薄弱处，同时别把自己防御薄弱处暴露给敌人。当然，你有很多特性各不相同的武器、三种机制不同的护盾来应对敌人，其中一些武器还能通过安装插件来显著改变其性能和定位。但不要忘了，每种武器都有自己的优势和劣势，而且入射角也很关键，即使是重型穿甲弹，入射角过于不垂直也会跳弹的。详情请参考《舰炮、护盾与工程设备》

[img]https://raw.githubusercontent.com/Laurence-042/RimExodus_Delta-V/master/doc/promo/battle.jpg[/img]

[b]舰体撞击[/b]
[img]https://raw.githubusercontent.com/Laurence-042/RimExodus_Delta-V/master/doc/promo/collision.jpg[/img]

[*][b]靠港、打捞和登舰[/b]：你可以与空间站、友方飞船、失去动力的敌方飞船对接，然后在两者之间转运人员与货物。你甚至能在对接后让两艘飞船地图合并，进而畅通无阻地在两艘船之间走来走去。当然，你也可以让跳帮艇从自己飞船的月池中起飞，向敌舰来一次英勇无畏的跳帮作战，马润们说撞击对接也是一种对接。

[b]靠港对接[/b]
[img]https://raw.githubusercontent.com/Laurence-042/RimExodus_Delta-V/master/doc/promo/docking.jpg[/img]

[b]跳帮战[/b]
[img]https://raw.githubusercontent.com/Laurence-042/RimExodus_Delta-V/master/doc/promo/bording.jpg[/img]

[*][b]贸易和委托[/b]：有些空间站会有交易终端，你可以通过这些终端与空间站交易、从空间站接取委托。或者如果你嫌太贵……你也可以使用英勇的跳帮作战来骇入空间站的货物段来一次零元购，甚至把整个货物段切下来带走。

[b]切割与牵引空间站舱段[/b]
[img]https://raw.githubusercontent.com/Laurence-042/RimExodus_Delta-V/master/doc/promo/drag.jpg[/img]

[*][b]自定义[/b]：星区里能生成的舰船类型、概率全都是可以自定义的，你甚至能让自己做的飞船刷新在星区里。
[/list]

[b]EVA 舱外拆解[/b]
[img]https://raw.githubusercontent.com/Laurence-042/RimExodus_Delta-V/master/doc/promo/eva.jpg[/img]

[b]舰载采矿[/b]
[img]https://raw.githubusercontent.com/Laurence-042/RimExodus_Delta-V/master/doc/promo/mining.jpg[/img]

[h1]Mod 兼容性[/h1]

理论上，只要不涉及修改太空机制、不在地图上保存自己状态，那么基础能力都适配。

Delta-V 可以给符合条件的原版和第三方炮塔自动添加太空模式。默认的「推荐」模式会根据自动分析的结果跳过有潜在兼容问题的炮塔，例如使用特殊开火机制的炮塔。通过基本适配检查、但带有风险警告的炮塔，可以在「模组设置 → 自动适配」中选择「单独启用」，重启游戏后生效。换算后的武器强度和特殊机制的表现仍需实测。

[b]第三方炮塔在太空中开火[/b]
[img]https://raw.githubusercontent.com/Laurence-042/RimExodus_Delta-V/master/doc/promo/compat_other_mod_turret.png[/img]

图里不少第三方炮塔在「推荐」模式下都被跳过了。我在设置里手动启用后试射，没看到明显问题。

[b]IsoRim 3D 视角下的双舰交火[/b]
[img]https://raw.githubusercontent.com/Laurence-042/RimExodus_Delta-V/master/doc/promo/compat_isorim.png[/img]

具体细节请参考讨论区的《兼容性与已知限制》

[h1]已知限制[/h1]

具体细节请参考讨论区的《兼容性与已知限制》

[h1]性能[/h1]

总的来说，只要不涉及飞船交战，那就不会带来多少常驻性能损耗，绝大多数计算都是触发式的，没啥轮询，热触发路径也做过专门优化。

而飞船交战的情况下嘛……我只能说我尽力了，目前（20261120）2个2000格、有着合理武器配置的样例飞船在舰载AI控制全自动交战的场景下，5 年前的笔记本（初代 OMEN 16）能跑到120tps左右

具体细节请参考讨论区的《性能说明》

[h1]设置[/h1]

全部条目带 tooltip，鼠标悬停即可看到说明，此处不赘述。

[h1]许可与鸣谢[/h1]

飞船断裂检查采用的 TopologyLab 增量连通算法 以及 快速碰撞检测算法 由《新边疆》开发组的浪淘沙提供，特此感谢。

宣传片配乐为 Peppsen（P-Music）创作的《Rise》，来源：[url=https://steamcommunity.com/sharedfiles/filedetails/?id=725130005]P-Music[/url]，依 [url=https://creativecommons.org/licenses/by/4.0/]CC BY 4.0[/url] 许可使用。音乐音轨原样使用，与游戏画面同步并叠加游戏音效。该音乐仍适用其原许可，不属于本项目的 MIT 许可范围。

本项目采用 MIT 许可证。[url=https://github.com/Laurence-042/RimExodus_Delta-V]源码和文档[/url]

遇到问题可以在评论区反馈（GitHub Issues 反馈后在评论区说一声更好，我有时候容易漏看issue……）。如果可以的话，请附上日志，以及发生问题前的操作。
