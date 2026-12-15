# Silksong Route Guide

《空洞骑士：丝之歌》的路线指引 BepInEx 插件。它会读取当前存档，自动判断主线下一步目标，并在游戏地图上标出目的地或下一个大地图区域入口。

## 功能

- 自动读取存档，按当前进度解析下一个主线目标（39 个路线节点）
- 路线门控：未解锁飞针、二段跳、升降机、钟道/管道站点时不会引导走对应捷径
- 支持钟道/管道快速旅行（只使用当前存档已解锁的站点）
- 场景连接图包含 605 个房间，处理电梯、升降机、普通门和快速旅行
- 自动过滤 `Memory_*` 场景；未进入第三幕时过滤 `*_Destroyed` 场景
- 地图标记：
  - 亮黄色圆环 = 当前目标房间，或目标在当前地图区之外时的“下个区域入口”
  - 标记只在打开地图时显示
  - 同一地图区域内移动时，区域入口标记不会每过一个房间就重新定位
- 顶部信息条只在打开地图时显示，平时跑图不遮挡画面
- 地图信息条附带图例：`黄圈＝目标/下个区域入口`
- F1 开关引导，F5 记录传送点，F9 传送回记录点，支持跨场景传送
- 内置性能统计日志 `[Perf]`

## 环境

- 《空洞骑士：丝之歌》（已在游戏版本 1.1.33404 验证）
- BepInEx 5.4.23.4
- 插件版本 0.1.0

## 安装

详细步骤见 [INSTALL.md](INSTALL.md)。

自动化 agent 请使用 [AGENT_INSTALL.md](AGENT_INSTALL.md) 中的确定性流程。

快速安装：

1. 确保游戏已安装 BepInEx 5，游戏根目录存在 `winhttp.dll`、`doorstop_config.ini` 和 `BepInEx\`；
2. 将 `dist\` 下的内容解压/复制到游戏根目录；
3. 从 Steam 启动游戏并进入存档。

安装后的目录：

```text
Hollow Knight Silksong\
└─ BepInEx\
   ├─ plugins\
   │  └─ RouteGuide\
   │     └─ RouteGuide.dll
   └─ config\
      ├─ RouteGuide\
      │  ├─ routes.json
      │  ├─ map_graph.json
      │  ├─ areas.json
      │  └─ waypoints.json
      └─ silksong.route-guide.cfg
```

`RouteGuide.dll` 内嵌了默认路线图、场景图和区域坐标；即使没有外部 JSON 也能启动，首次运行会自动生成可编辑配置。

## 使用

| 按键 | 功能 |
|---|---|
| F1 | 显示/隐藏路线引导 |
| F5 | 记录当前位置为传送点 |
| F9 | 传送到记录点（同场景/跨场景） |
| 按住 Tab（左肩键） | 打开 QuickMap，查看地图标记 |
| M | 打开全景地图 |

默认画面中不会显示顶部引导条；打开地图后会出现：

```text
黄圈＝目标/下个区域入口　｜　当前推荐出口提示
```

## 配置

配置文件位于：

- `BepInEx\config\silksong.route-guide.cfg`：开关、Tick 频率、手动目标、热键、传送开关
- `BepInEx\config\RouteGuide\routes.json`：路线节点、条件、完成条件、目标场景
- `BepInEx\config\RouteGuide\map_graph.json`：场景连通图、钟道/管道站点、条件边
- `BepInEx\config\RouteGuide\areas.json`：地图区域名称与场景前缀映射

## 构建

需要 .NET SDK：

```powershell
dotnet build src\RouteGuide\RouteGuide.csproj -c Release
```

构建产物在：

```text
src\RouteGuide\bin\Release\netstandard2.1\RouteGuide.dll
```

## 目录结构

```text
SilksongRouteGuide/
├─ src/RouteGuide/         插件源码
│  ├─ Art/                 内嵌图片资源
│  ├─ Config/              BepInEx 配置定义
│  ├─ Core/                存档解析、路线解析、地图标记、传送、性能日志
│  ├─ Data/                内嵌路线/场景/区域数据
│  └─ UI/                  顶部信息条与 Toast
├─ dist/                   可直接复制到游戏根目录的安装布局
├─ INSTALL.md              详细安装说明
├─ README.md
├─ nuget.config
├─ Directory.Build.props
└─ Plugin.props
```

## 说明与当前限制

- 地图标记目前可能被游戏原生地图图钉部分遮挡；
- 首次进入游戏/读档时会有一次性的地图扫描和 JIT/GC 尖峰，之后正常跑图性能开销很低；
- 路线数据按当前存档进度持续维护，后续主线节点和个别房间连接可能需要更新；
- 性能实测：普通跑图 `modAvg ≈ 0.003–0.004 ms/帧`，打开地图时 `modAvg ≈ 0.02 ms/帧`，开图期间无 GC 增量。
