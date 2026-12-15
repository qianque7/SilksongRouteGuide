# Silksong Route Guide 安装说明

> 面向自动化 agent 的安装流程见 [AGENT_INSTALL.md](AGENT_INSTALL.md)。

## 功能概述

插件读取当前存档，自动找出主线下一步目标，并在游戏地图上给出指引：

- **亮黄色圆环**：当前目标房间；当目标位于其他大地图区域时，标在下一个区域入口附近；
- 只有打开地图时（按住 Tab 打开 QuickMap，或按 M 打开全景地图）才显示标记和顶部信息条；
- 顶部信息条附带图例：`黄圈＝目标/下个区域入口`；
- 平时跑图不显示顶部栏，也不会显示屏幕内的出口箭头；
- 路线会根据存档进度和已解锁能力自动过滤未解锁的捷径、快速旅行站点和第三幕前不可达的场景。

## 前置条件

- Hollow Knight: Silksong（已在 1.1.33404 版本验证）
- BepInEx 5 社区包（BepInExPack_Silksong，基于 BepInEx 5.4.23.4）

如果还没安装 BepInEx：从 Thunderstore 下载 `BepInExPack_Silksong`，把包内的
`winhttp.dll`、`doorstop_config.ini` 和 `BepInEx` 文件夹解压到游戏根目录
（即包含 `Hollow Knight Silksong.exe` 的目录）。

## 安装

1. 完全退出游戏；
2. 将本仓库 `dist/` 下的 `BepInEx` 文件夹复制到游戏根目录，合并已有文件；
3. 从 Steam 正常启动游戏并进入存档。

安装后的目录结构：

```text
<游戏目录>/
└─ BepInEx/
   ├─ plugins/
   │  └─ RouteGuide/
   │     └─ RouteGuide.dll
   └─ config/
      ├─ RouteGuide/
      │  ├─ routes.json
      │  ├─ map_graph.json
      │  └─ areas.json
      └─ silksong.route-guide.cfg
```

只复制 `RouteGuide.dll` 到 `BepInEx/plugins/` 也可以运行：DLL 内嵌了默认的路线图、场景图和区域坐标，
首次启动时会自动生成可编辑的配置文件。

## 验证安装

启动后打开：

```text
<游戏目录>/BepInEx/LogOutput.log
```

正常应包含：

```text
Silksong Route Guide v0.1.0 loaded. 39 route nodes, ...
[TravelGraph] 场景图已加载：605 个房间, ...
```

进入存档后，按住 Tab 打开地图，应能看到亮黄色目标标记和顶部图例。

## 使用

| 按键 | 功能 |
|---|---|
| F1 | 显示/隐藏路线引导 |
| F5 | 记录当前位置为传送点 |
| F9 | 传送到记录点（同场景或跨场景） |
| 按住 Tab（左肩键） | 打开 QuickMap 查看地图标记 |
| M | 打开全景地图 |

F1/F5/F9 操作会短暂显示屏幕底部提示；普通跑图时不显示顶部引导条。

### 标记说明

- 同一地图区域内：亮黄色圆环标在目标房间上；
- 目标在其他地图区域：亮黄色圆环标在下个区域入口附近，避免每过一个房间就移动；
- 标记只在打开地图时可见。

## 配置

配置文件位于：

- `<游戏目录>/BepInEx/config/silksong.route-guide.cfg`：总开关、名称显示、文字刷新频率、手动目标、热键、传送开关
- `<游戏目录>/BepInEx/config/RouteGuide/routes.json`：路线节点、前置条件和完成条件
- `<游戏目录>/BepInEx/config/RouteGuide/map_graph.json`：房间连接、钟道/管道站点和条件边
- `<游戏目录>/BepInEx/config/RouteGuide/areas.json`：地图区域映射

### 记录位置与传送

- **F5** 将当前坐标记录到 `BepInEx/config/RouteGuide/waypoints.json`，不会写入游戏存档；
- **F9** 同场景时直接移动角色，跨场景时走正常场景切换并在落地后覆盖坐标；
- 记录/传送不会修改 `user1.dat`。

## 常见问题

- 标题画面不显示任何路线界面，进档后才会解析目标；
- 如果地图上暂时看不到标记，确认已打开地图、目标区域地图已解锁，并查看 `LogOutput.log` 中的 `[MapMarker]` 日志；
- 首次进游戏/读档时可能有一次性的地图扫描和 GC 尖峰，之后开销很低；
- 地图标记可能与部分游戏原生图钉重叠。
