<div align="center">

<img src="assets/icon.png" alt="BetterMusicControl" width="112" height="112" />

# BetterMusicControl

适用于 Final Fantasy XIV（Dalamud）的游戏内迷你音乐控制悬浮窗插件。

[![Dalamud API](https://img.shields.io/badge/Dalamud%20API-15-blue.svg)](https://github.com/goatcorp/Dalamud)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4.svg)](https://dotnet.microsoft.com/)
[![License](https://img.shields.io/github/license/XiaoziTAT/BetterMusicControl)](LICENSE)
[![Release](https://img.shields.io/github/v/release/XiaoziTAT/BetterMusicControl)](https://github.com/XiaoziTAT/BetterMusicControl/releases)

</div>

---

## 简介

**BetterMusicControl** 通过 Windows 系统媒体传输控件（SMTC）与本机音频会话接口，让你无需切出游戏即可控制电脑上的音乐播放器并查看实时歌词。

- 独立 Dalamud 插件，无 Daily Routines 或其他前置依赖
- 悬停展开控制面板，移出自动切换为歌词视图，并支持迷你旋转黑胶收起模式与分离式播放列表悬浮窗
- 内置 8 套个性皮肤（浅色磨砂、暗夜黑胶、极简透明歌词、网易云红黑、「星梦哈基米」「深海鲸语」「小克小克」二次元主题及自定义配色）
- 高精度 3× 超采样矢量文字渲染（支持圆润描边）与 1:1 高清矢量图标，适配 1080p / 2K / 4K 与高全局字体缩放
- 支持过场动画、GPose、隐藏界面（ScrollLock）及战斗中自动隐藏
- 仅通过 Windows SMTC / Core Audio / 播放器公开协议通信，不读取游戏内存，不模拟键鼠输入

## 安装

1. 在游戏内输入 `/xlsettings` 打开卫月设置，进入 **插件 → 插件仓库**。
2. 添加以下自定义插件库地址并保存：

```text
https://raw.githubusercontent.com/XiaoziTAT/BetterMusicControl/main/pluginmaster.json
```

3. 打开 `/xlplugins`，搜索 **BetterMusicControl** 安装并启用。

> [!NOTE]
> 若提示未检测到媒体会话，请在播放器设置中开启 **SMTC（系统媒体传输控件）**（网易云音乐：`设置 → 常规 → 系统`；QQ 音乐：`设置 → 常规设置 → 通知`），切歌一次即可连接。

## 播放器支持情况

| 功能 | 网易云音乐 | QQ 音乐 | Spotify / 其他 SMTC 播放器 |
|---|:---:|:---:|:---:|
| 播放 / 暂停 / 切歌 | 支持 | 支持 | 支持 |
| 独立音量 / 静音 / 封面 / 歌词 | 支持 | 支持 | 支持 |
| 实时进度显示 | 支持 | 支持 | 支持 |
| 进度条拖动跳转 | 支持 | 未开放 SMTC 回调 | 视播放器支持 |
| 播放模式切换 | 支持 | 未开放 SMTC 回调 | 视播放器支持 |
| 播放列表 | 完整当前歌单 | 本地持久化播放记录 | 本地持久化播放记录 |

## 指令

主指令为 `/music`（别名 `/bmc`）：

| 指令 | 说明 |
|---|---|
| `/music` | 切换悬浮窗显示 / 隐藏 |
| `/music playpause` / `play` / `pause` | 播放或暂停 |
| `/music next` / `prev` | 下一曲 / 上一曲 |
| `/music seek <秒>` | 跳转到指定位置（例：`/music seek 60`） |
| `/music lock` / `hide` | 锁定或隐藏悬浮窗 |
| `/music config` | 打开设置窗口 |

## 构建

需要 Windows x64、.NET 10 SDK，以及本机已安装 XIVLauncherCN / XIVLauncher（Dalamud API 15）。

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build-plugin.ps1
```

打包输出位于 `dist/latest.zip`。

## 致谢与许可

- 原版概念与早期模块实现：**ikroas**
- 独立插件重构与维护：[XiaoziTAT](https://github.com/XiaoziTAT)
- 优化建议与贡献：[QianChangUwU](https://github.com/QianChangUwU)
- 本项目使用 [MIT License](LICENSE) 开源。
