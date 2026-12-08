# 睡觉时部分地块还会闪 + 删掉“影子跟太阳”（2026-12-09）

用户原话：“打开‘影子跟太阳’（默认关）时 直接把这个功能关了吧（也没啥人用），然后现在偶尔还是一闪一闪的（睡觉的时候，我记得之前修过一次，也有效果，没有之前闪的那么频繁了，为什么会有闪一下这个现象呢（部分地块），参考模组有这方面的处理吗）”

## 一、为什么还会闪

12-07 修掉的是“天光每变一级，所有区块被游戏降级、从探索列表消失又出现 → 整片重记”。剩下的闪来自另一条路：

1. 睡觉时游戏时间快约 150 倍，草蔓延、作物长、水流动，区块的 `ModificationCounter` 不停变。
2. `TravelMapComponent.WatchModifiedChunks` 看到计数变了（同一区块 3 秒最多一次），就把这个区块**和它 -X/-Z 方向共 3×3 个区块**都重新记录（当初为了让新建的高塔把影子投到邻居上）。
3. 重新记录时采样器只给出高度、颜色、方块，阳光/天光/火把光是占位值（阳光 255、天光 255、火把 0），`MapTile.SetRegion` 把之前算好的光影整个覆盖掉，并把区块标成“光影待补”，版本号无条件 +1。
4. 后台 `ReliefBaker` 补算之前，这块 48×48 的地面没有影子、没有坡面暗部，夜里也没有火把光 → 比周围亮一截；补算完又恢复 → 一闪。手机上补算慢，闪得更明显。

所以闪的是“部分地块”，形状是区块方格，而且多半在有植物、水的地方。

## 二、参考模组（Diorama）怎么做

`MapLevel.put`：新快照和旧快照逐方块比较，只把**真正变了的方块范围**标脏；变化分 `CHANGED_SURFACE`、`CHANGED_SURFACE_LIGHT`、`CHANGED_BLOCK_LIGHT` 几类，只有光变了不重画地表。`bakeFinished`/`takeFinished`：重烘焙在后台做，**旧瓦片图一直显示到新图烘好**，新图本身就带着光照，中间没有“没光”的一帧。太阳固定。

## 三、改法

| 编号 | 改动 | 位置 |
|---|---|---|
| A | 重新记录时先和已存数据比，颜色、高度阴影、季节、高度、水深、方块都一样就什么都不写，版本号不动，返回新的 `ExplorationRecordResult.Unchanged`；存储租约标 `Unchanged`，不推进存储版本号、不重新写盘 | `MapTile.SetRegion`（返回 bool）、`ExplorationRecorder`、`ExplorationTileStore.MutationLease.Unchanged` |
| B | 真变了的区块，之前记录过的像素**保留上次算好的阳光/天光/火把光**直到补算完成（仍标“待补”），不再先变成占位值 | `MapTile.SetRegion` |
| C | 方块变了只重记这一个区块；邻居的影子由 `ReliefBaker.MarkRecorded` 本来就会排队重算，不用整块重记 | `TravelMapComponent.WatchModifiedChunks` |
| D | 光影补算结果和原来一样时也标 `Unchanged`（邻居大多如此） | `MapTile.SetReliefLight`（返回 bool）、`ReliefBaker` |

## 四、删掉“影子跟太阳”

删除 `UI/LiveLightLayer.cs`、`Map/LiveLightCalculator.cs`、`LiveSun`、`MapLight.ForTime`、`ILiveLitMapSource`、地形纹理的 `FillCellLitFromAverages`、组件的 `UpdateLiveSun`、设置项 `ShadowsFollowSun` 和设置页开关、18 个语言文件里的 `shadowsFollowSun`（键数 185 → 184）、`LiveSunTests`、实验室 `sun` 模式。细节画法直接用 `MapLight.Fixed`（关着时本来就是它，画面不变）。老用户 settings.json 里存过 `ShadowsFollowSun` 也能正常读（多余的键被忽略）。

## 五、测试

- 单元测试：`ProvisionalReliefTests` 新增 4 条（没变不动版本、变了保留旧光、第一次记录用占位值、补算完成总算变化）；`ExplorationTileStoreTests` 新增“没改动的租约不重画不写盘、原本待写的仍待写”；源码结构测试要求“没变”分支只标完成、不排光影。全套 1194 通过，另 3 条是已知只在 Windows 上能过的。
- 隔离副本 `--mode sleep`：新增“睡觉时每 2 秒改 3 个区块地下 6 格的方块”（模拟草长水流：区块计数变，地图该画的东西不变），并用 Harmony 数重记结果。

| 包 | 重记次数 | 其中“没变” | 睡觉中地图版本推进 | 光影队列峰值 | 画面变回原样 |
|---|---|---|---|---|---|
| 旧插件版（2b37822d，已装） | 261 | 0 | 95 | 87 | 0 |
| 新插件版 1.9.3.1 | 35 | 25 | 11 | 38 | 0 |
| 新联机版 | 37 | 25 | 13 | 25 | 0 |

电脑上补算很快，旧版的“没光”状态多半在小地图重画前就被补上了，所以像素统计两边都没抓到“变回原样”；手机上补算慢才看得见。真正的证据是：旧版每次都把 3×3 区块的光影重置成占位值（261 次），新版没变的什么都不写，变了的也保留原光影，单元测试直接验证了这一点。
