# Agent 安装流程（Silksong Route Guide）

本文档面向自动化 agent。目标是在 Windows 上把 `SilksongRouteGuide` 安装到《空洞骑士：丝之歌》，并完成可验证的安装检查。所有命令在 PowerShell 5.1 或 PowerShell 7 中执行。

## 输入变量

开始前确认下面三个变量：

```powershell
$GameDir  = "<游戏目录>"          # 包含 Hollow Knight Silksong.exe
$SteamExe = "<steam.exe 路径>"    # 例如 C:\Program Files (x86)\Steam\steam.exe
$ModRepo  = "https://github.com/qianque7/SilksongRouteGuide"
```

Steam AppID 固定为 `1030300`。

## 必须遵守的规则

- 不要直接启动 `Hollow Knight Silksong.exe`；必须通过 Steam 启动，否则可能进入空存档槽或拿不到正确存档。
- 不要修改或删除游戏存档目录里的 `user1.dat`、`shared.dat` 等文件。
- 更新已有安装时，不要默认覆盖用户的 `routes.json`、`map_graph.json`、`areas.json`、`waypoints.json` 和 `silksong.route-guide.cfg`；只替换插件 DLL。
- 安装/更新 DLL 前必须确认游戏完全退出。
- 如果没有安装 BepInEx，先安装 BepInEx；本插件本身不是独立可执行程序。
- 如果遇到 `BepInEx\plugins\RouteGuide\RouteGuide.dll.new` 残留文件，删除它，避免游戏退出后被未知替换脚本覆盖。

## 1. 前置检查

```powershell
if (-not (Test-Path (Join-Path $GameDir "Hollow Knight Silksong.exe"))) {
    throw "找不到游戏：$GameDir"
}

Get-Process -Name "Hollow Knight Silksong" -ErrorAction SilentlyContinue |
    ForEach-Object { $_.CloseMainWindow() | Out-Null }

Start-Sleep -Seconds 5

if (Get-Process -Name "Hollow Knight Silksong" -ErrorAction SilentlyContinue) {
    throw "游戏仍在运行，请先退出游戏后再安装。"
}
```

如果 BepInEx 没有安装，检查：

```powershell
@("winhttp.dll", "doorstop_config.ini", "BepInEx\plugins") |
    ForEach-Object { Test-Path (Join-Path $GameDir $_) }
```

任意一项为 `False` 时，安装 BepInEx 5.4.23.4：

```powershell
$BepZip = Join-Path $env:TEMP "BepInEx_win_x64_5.4.23.4.zip"
Invoke-WebRequest `
    -Uri "https://github.com/BepInEx/BepInEx/releases/download/v5.4.23.4/BepInEx_win_x64_5.4.23.4.zip" `
    -OutFile $BepZip -UseBasicParsing
Expand-Archive $BepZip $env:TEMP\BepInEx_win_x64_5.4.23.4 -Force
Copy-Item "$env:TEMP\BepInEx_win_x64_5.4.23.4\*" $GameDir -Recurse -Force
```

安装后再次确认 `winhttp.dll`、`doorstop_config.ini`、`BepInEx\plugins` 都存在。

## 2. 下载 Mod

```powershell
$Zip = Join-Path $env:TEMP "SilksongRouteGuide-main.zip"
Invoke-WebRequest `
    -Uri "$ModRepo/archive/refs/heads/main.zip" `
    -OutFile $Zip -UseBasicParsing

$Stage = Join-Path $env:TEMP "SilksongRouteGuide-install"
Remove-Item $Stage -Recurse -Force -ErrorAction SilentlyContinue
Expand-Archive $Zip $Stage -Force
$Src = Join-Path $Stage "SilksongRouteGuide-main"
```

如果 GitHub ZIP 下载失败，可以让 agent 改用：

```powershell
git clone --depth 1 "$ModRepo.git" $Src
```

## 3. 备份现有 Mod

```powershell
$Stamp = Get-Date -Format "yyyyMMdd-HHmmss"
$Backup = Join-Path $env:TEMP "RouteGuide-backup-$Stamp"
New-Item -ItemType Directory -Force -Path $Backup | Out-Null

$PluginDir = Join-Path $GameDir "BepInEx\plugins\RouteGuide"
$ConfigDir = Join-Path $GameDir "BepInEx\config\RouteGuide"

if (Test-Path $PluginDir) {
    Copy-Item $PluginDir (Join-Path $Backup "plugins") -Recurse -Force
}
if (Test-Path $ConfigDir) {
    Copy-Item $ConfigDir (Join-Path $Backup "config") -Recurse -Force
}
```

## 4. 安装文件

只替换 DLL；配置文件只在缺失时复制：

```powershell
New-Item -ItemType Directory -Force -Path $PluginDir | Out-Null
New-Item -ItemType Directory -Force -Path $ConfigDir | Out-Null

Copy-Item (Join-Path $Src "dist\BepInEx\plugins\RouteGuide\RouteGuide.dll") `
    (Join-Path $PluginDir "RouteGuide.dll") -Force

Remove-Item (Join-Path $PluginDir "RouteGuide.dll.new") -Force -ErrorAction SilentlyContinue

foreach ($name in @("routes.json", "map_graph.json", "areas.json")) {
    $dest = Join-Path $ConfigDir $name
    if (-not (Test-Path $dest)) {
        Copy-Item (Join-Path $Src "dist\BepInEx\config\RouteGuide\$name") $dest -Force
    }
}
```

## 5. 安装检查

```powershell
@(
    (Join-Path $PluginDir "RouteGuide.dll"),
    (Join-Path $ConfigDir "routes.json"),
    (Join-Path $ConfigDir "map_graph.json"),
    (Join-Path $ConfigDir "areas.json")
) | ForEach-Object {
    if (-not (Test-Path $_)) { throw "缺少安装文件：$_" }
}
```

可选哈希校验：

```powershell
$expected = (Get-FileHash (Join-Path $Src "dist\BepInEx\plugins\RouteGuide\RouteGuide.dll")).Hash
$actual   = (Get-FileHash (Join-Path $PluginDir "RouteGuide.dll")).Hash
if ($expected -ne $actual) { throw "DLL 哈希不一致" }
```

## 6. 启动并验证日志

在启动前记录旧日志长度，避免误把上一次启动日志当成这次加载：

```powershell
$LogPath = Join-Path $GameDir "BepInEx\LogOutput.log"
$LogOffset = if (Test-Path $LogPath) { (Get-Item $LogPath).Length } else { 0 }

Start-Process -FilePath $SteamExe -ArgumentList "-applaunch 1030300"

$Deadline = (Get-Date).AddSeconds(90)
$Loaded = $false

while ((Get-Date) -lt $Deadline) {
    Start-Sleep -Seconds 2
    if (-not (Test-Path $LogPath)) { continue }

    $item = Get-Item $LogPath
    if ($item.Length -lt $LogOffset) { $LogOffset = 0 }

    $fs = [System.IO.File]::Open($LogPath, 'Open', 'Read', 'ReadWrite')
    try {
        $fs.Seek($LogOffset, [System.IO.SeekOrigin]::Begin) | Out-Null
        $reader = New-Object System.IO.StreamReader($fs, [System.Text.Encoding]::UTF8)
        $text = $reader.ReadToEnd()
    } finally {
        $fs.Close()
    }

    if ($text -match 'Silksong Route Guide v0\.1\.0 loaded' -and
        $text -match '\[TravelGraph\]') {
        $Loaded = $true
        break
    }
}
```

预期日志：

```text
Silksong Route Guide v0.1.0 loaded. 39 route nodes, ...
[TravelGraph] 场景图已加载：605 个房间, ...
```

首次启动还会生成：

```text
<游戏目录>/BepInEx/config/silksong.route-guide.cfg
```

如果日志中没有这两行，先查看 `BepInEx/LogOutput.log` 的末尾错误；不要盲目下载或覆盖其他 mod。

## 7. Agent 完成报告

建议输出以下结构：

```json
{
  "status": "installed",
  "gameDir": "<游戏目录>",
  "gameWasRunning": false,
  "bepInExPresent": true,
  "modDll": "<游戏目录>/BepInEx/plugins/RouteGuide/RouteGuide.dll",
  "configPreserved": true,
  "steamLaunched": true,
  "logVerified": true,
  "errors": []
}
```

`status` 可选值：`installed`、`already_installed`、`failed`。

## 8. 回滚 / 卸载

```powershell
# 先完全退出游戏
Remove-Item (Join-Path $PluginDir "RouteGuide.dll") -Force -ErrorAction SilentlyContinue
# 如需彻底移除配置：
# Remove-Item $ConfigDir -Recurse -Force
# Remove-Item (Join-Path $GameDir "BepInEx\config\silksong.route-guide.cfg") -Force
```

回滚时把 `$Backup\plugins\RouteGuide` 和 `$Backup\config` 复制回原位置即可。不要触碰存档目录。
