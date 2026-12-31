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

## v1.5.0.1

修复 QQ 音乐播放超过 7 分 09 秒的长曲目时，因 32 位客户端 SMTC 时长溢出回绕导致进度条卡死、总时长错误与歌词无法显示的问题；同步还原真实总时长并在跨过 7 分 09 秒后保持进度与歌词连续。详情见 [QQ 音乐歌词处理说明](docs/QQ_MUSIC_LYRICS.md)。

### v1.5.0.0 基础更新

- 重整设置页面，自动字号、渲染锐度和歌词滚速可随显示环境平滑调整，并提供简洁的阅读偏好。
- QQ 歌词从客户端本地曲库读取歌曲 MID，改进试听歌曲、重音标题、歌手括号别名及多人署名处理。
- 优化 QQ、网易云音乐和酷狗的歌手信息、队列同步及封面回退。
- 加固播放器切换、异步关闭、歌词请求隔离和封面地址校验。
- 在「高级 → 开发者诊断」查看脱敏的 QQ 歌词查询状态。

## 设置

输入 `/music config` 或 `/bmc config`。常用选项直接显示，尺寸、配色、路径和维护工具按需展开。

| 页面 | 常用操作 |
| --- | --- |
| 悬浮窗 | 选择滚动歌词、双排歌词或迷你黑胶。滚动歌词可选平衡、舒缓、紧凑或手动滚速。窗口尺寸、歌单窗口与自动隐藏各自折叠 |
| 外观 | 从一个列表切换十套主题。按需调整背景、底图、配色、圆角和边框 |
| 字体 | 选择字号适配方式、渲染锐度和字体来源。想保留 HUD 布局可选「仅适配字号」。在「阅读偏好」中调整相对字号 |
| 播放器 | 选择优先播放器，配置待机一键启动、启动目标和路径 |
| 高级 | 调整刷新间隔，检查或修复 WinRT 运行库，复制脱敏诊断摘要 |

新配置默认使用智能适配、自动均衡锐度和智能均衡滚速。升级时沿用原来的自动或手动选择。切回手动模式可找回保存的数值。智能滚速跟随播放时间，过长的句子优先按标点或空格分段，保持单行高度。极短的时间戳仍可能让每段停留时间很短。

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
