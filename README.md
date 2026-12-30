<div align="center">

<img src="assets/icon.png" alt="BetterMusicControl" width="96" height="96" />

# BetterMusicControl

Final Fantasy XIV（Dalamud）游戏内迷你音乐播放器与实时歌词悬浮窗。

[![Dalamud API](https://img.shields.io/badge/Dalamud%20API-15-blue.svg)](https://github.com/goatcorp/Dalamud)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4.svg)](https://dotnet.microsoft.com/)
[![License](https://img.shields.io/github/license/XiaoziTAT/BetterMusicControl)](LICENSE)
[![Release](https://img.shields.io/github/v/release/XiaoziTAT/BetterMusicControl)](https://github.com/XiaoziTAT/BetterMusicControl/releases)

</div>

- 独立 Dalamud 插件，不读取或修改游戏内存
- 悬停展开控制面板，移出自动显示实时歌词（支持单行智能滚动 / 双排显示）或收起为迷你黑胶
- 内置 10 套皮肤：浅色磨砂、暗夜黑胶、极简透明歌词、网易云红黑、星梦哈基米、深海鲸语、小克小克、银翼星咏、自嘲熊绘本、自定义配色
- 支持分离式播放列表与账号歌单侧栏、高精度矢量字体、过场/GPose/战斗自动隐藏
- 待机黑胶一键后台启动预设播放器，支持连接动画

## 安装

1. 在游戏内输入 `/xlsettings` → **插件 → 插件仓库**，添加插件库地址并保存：

```text
https://raw.githubusercontent.com/XiaoziTAT/BetterMusicControl/main/pluginmaster.json
```

2. 打开 `/xlplugins`，搜索 **BetterMusicControl** 安装并启用。

> [!NOTE]
> - 首次启动会自动下载 `WinRT.Runtime.dll` 与 `Microsoft.Windows.SDK.NET.dll` 到 `pluginConfigs\BetterMusicControl\dependencies\`（仅需一次）。离线环境可从 [deps-winrt](https://github.com/XiaoziTAT/BetterMusicControl/releases/tag/deps-winrt) 手动下载 `winrt-deps.zip` 解压至该目录。
> - 未检测到播放器时，请在播放器设置中开启 **SMTC**（网易云：`设置 → 常规 → 系统`；QQ 音乐：`设置 → 常规设置 → 通知`），切歌一次即可连接。

## 播放器支持

| 功能 | 网易云音乐 | QQ 音乐 | 酷狗音乐 | 其他 SMTC 播放器 |
|---|:---:|:---:|:---:|:---:|
| 播放 / 暂停 / 切歌 / 音量 / 歌词 | 支持 | 支持 | 支持 | 支持 |
| 进度条拖动跳转 | 支持 | 支持 | 支持 | 视播放器 |
| 播放模式切换 | 支持 | 支持 | 支持 | 视播放器 |
| 播放队列与点播 | 支持 | 支持 | 支持 | 播放记录 |
| 账号歌单与跨歌单切歌 | 支持 | 支持 | 支持 | — |

## 指令

主指令 `/music`（别名 `/bmc`）：

| 指令 | 说明 |
|---|---|
| `/music` | 显示 / 隐藏悬浮窗 |
| `/music playpause` / `play` / `pause` | 播放 / 暂停 |
| `/music next` / `prev` | 下一曲 / 上一曲 |
| `/music seek <秒>` | 跳转进度 |
| `/music lock` / `hide` | 锁定 / 隐藏悬浮窗 |
| `/music config` | 打开设置 |

## 构建

需要 Windows x64、.NET 10 SDK 与 XIVLauncherCN / XIVLauncher（Dalamud API 15）。生成本地测试版并运行离线检查可执行以下命令。

```powershell
pwsh -NoProfile -File .\build-plugin.ps1 -LocalTest
```

在 `LocalTest/BetterMusicControl-<版本>/` 中选择 `BetterMusicControl.dll` 作为卫月本地插件。先禁用已安装的同名版本。去掉 `-LocalTest` 可生成 `dist/latest.zip`。

[架构与维护](docs/ARCHITECTURE.md) · [测试清单](docs/TESTING.md) · [诊断与反馈](docs/TROUBLESHOOTING.md) · [打包与回退](docs/RELEASE.md)

## 致谢与许可

- 原版概念：**ikroas** ｜ 维护：[XiaoziTAT](https://github.com/XiaoziTAT) ｜ 贡献：[QianChangUwU](https://github.com/QianChangUwU)
- 第三方参考见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)，开源协议见 [MIT License](LICENSE)。
