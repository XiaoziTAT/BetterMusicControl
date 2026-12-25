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

**BetterMusicControl** 通过 Windows 系统媒体传输控件（SMTC）、本机音频会话接口，以及 QQ 音乐 / 酷狗音乐的原生适配层，让你无需切出游戏即可控制电脑上的音乐播放器并查看实时歌词。它不会读取或修改 FFXIV 游戏内存。

- 独立 Dalamud 插件，无 Daily Routines 或其他前置依赖
- 悬停展开控制面板，移出自动切换为歌词视图，并支持迷你旋转黑胶收起模式与分离式播放列表悬浮窗
- 内置 8 套个性皮肤（浅色磨砂、暗夜黑胶、极简透明歌词、网易云红黑、「星梦哈基米」「深海鲸语」「小克小克」二次元主题及自定义配色）
- 高精度 3× 超采样矢量文字渲染（支持圆润描边）与 1:1 高清矢量图标，适配 1080p / 2K / 4K 与高全局字体缩放
- 支持过场动画、GPose、隐藏界面（ScrollLock）及战斗中自动隐藏
- **待机黑胶一键后台启动与 8 套皮肤连接觉醒动效**：未检测到媒体会话时保持纯净待机界面（悬停不展开空控制栏），左侧黑胶唱片化身一键启动按钮，自动探测本机网易云、QQ 音乐、酷狗、Spotify、Apple Music 或自定义 `.exe` 路径并在后台静默拉起（不抢占游戏焦点）；连上播放器瞬间播放各皮肤专属觉醒转场动画，可在设置中勾选「启动时自动后台拉起」或彻底关闭
- **QQ 音乐 / 酷狗音乐原生适配**：内存读取曲目信息、原生进度跳转、播放模式切换、真实播放队列读取（详见下文）

## 安装

1. 在游戏内输入 `/xlsettings` 打开卫月设置，进入 **插件 → 插件仓库**。
2. 添加以下自定义插件库地址并保存：

```text
https://raw.githubusercontent.com/XiaoziTAT/BetterMusicControl/main/pluginmaster.json
```

3. 打开 `/xlplugins`，搜索 **BetterMusicControl** 安装并启用。

> [!TIP]
> 自 **v1.4.0.0** 起，插件安装包瘦身至约 **1.5 MB**，并采用全异步加载消除启动卡顿。首次启动时，插件会在游戏主线程之外自动下载 `WinRT.Runtime.dll` 与 `Microsoft.Windows.SDK.NET.dll` 到配置目录 `pluginConfigs\BetterMusicControl\dependencies\`（仅需一次，后续版本更新直接复用）。
> 下载过程内置 **SHA-256 指纹预校验与多源容灾**（主下载源 → 国内 GitHub 加速镜像 → GitHub 官方备用包 `deps-winrt`）；在游戏内「设置 → 播放器与状态」可随时查看两个运行库的加载/校验状态、一键检测各下载源连通性或打开缓存目录（完全离线环境可从 [deps-winrt Release](https://github.com/XiaoziTAT/BetterMusicControl/releases/tag/deps-winrt) 手动下载 `winrt-deps.zip` 解压至上述目录）。

> [!NOTE]
> 若提示未检测到媒体会话，请在播放器设置中开启 **SMTC（系统媒体传输控件）**（网易云音乐：`设置 → 常规 → 系统`；QQ 音乐：`设置 → 常规设置 → 通知`），切歌一次即可连接。QQ 音乐和酷狗音乐的封面、歌词及基础曲目元数据仍来自 Windows 媒体会话。

## 播放器支持情况

| 功能 | 网易云音乐 | QQ 音乐 | 酷狗音乐 | Spotify 等其他播放器 |
|---|:---:|:---:|:---:|:---:|
| 播放 / 暂停 / 上一曲 / 下一曲 | 支持 | 支持 | 支持 | 支持 |
| 独立音量 / 静音 / 封面 / 歌词 | 支持 | 支持 | 支持 | 支持 |
| 实时进度与总时长 | 支持 | 支持（QQ SMTC 时间轴） | 支持（酷狗播放器内存，100ns 进度） | 视播放器支持 |
| 进度条拖动跳转 | 支持 | 支持（客户端 `/seekto`，整秒精度） | 支持（调用播放器自身 seek，约 100ns 精度） | 视播放器支持 |
| 播放模式切换 | 支持 | 支持（客户端 `/playmode`） | 支持（原生「播放模式」菜单） | 视播放器支持 |
| 当前播放队列 | 完整当前歌单 | QQ 音乐真实播放队列 | 酷狗音乐真实播放队列 | 本地持久化的播放记录 |
| 从当前队列点选歌曲 | 支持 | 支持（一步直切目标曲目并保留队列） | 顺序 / 列表循环 / 单曲循环下支持（按队列步进） | 本地记录前进/后退 |
| 账号歌单侧边栏 | 支持 | 支持：自建歌单 / 收藏歌单、歌曲列表、播放全部、点选歌曲直切 | 支持浏览：自建歌单 / 收藏歌单、歌曲列表；当前队列内的歌曲可点选 | — |

> 说明：
> - QQ 音乐播放队列、酷狗音乐播放队列均来自客户端自己保存的真实队列，不是插件猜测的“历史播放记录”。
> - QQ 音乐点选队列或歌单歌曲通过原生多曲 `/playbysongid`（`AddPlaySongsQueue`）一步直接切换到所选歌曲并加载后续曲目；酷狗音乐点选队列歌曲则按队列索引发送上一曲/下一曲（`随机播放` 模式或目标超过 30 步时暂不开放步进）。
> - QQ 客户端的播放模式没有公开读取接口；插件启动时按「列表循环」显示，首次切换后以实际下发的模式为准。酷狗模式从 `KuGou.ini` 的 `PlaybackOrderMode` 读取并持续同步。
> - 歌单侧边栏在 v1.3.0.0 配置迁移后默认展开；点击播放列表顶部左侧的侧栏按钮可随时收起。

## QQ 音乐 / 酷狗音乐原生适配说明

### QQ 音乐

- 只读打开当前用户会话中的 `QQMusic` 进程，按 `QQMusic.dll` 中的三组指令特征定位「正在播放歌曲 ID / 启动恢复歌曲 ID / 低 32 位校验 ID」；每次读取都核对已加载 PE 版本，再用低 32 位校验并重读一次，拒绝切歌中途的撕裂值。检查范围包括 `21.21`（本机实测）、`21.92`、`22.90` 等使用相同特征的 x86 版本。
- 进度跳转使用 QQ 音乐自身的 `/seekto <秒>` 单实例命令；因客户端按整秒接受参数，插件会把值限制在 `[0, 时长 - 1]`，拖到最右端也不会被客户端当成 0 秒而回到开头。
- 播放模式由客户端 `/playmode` 命令完成（顺序 2、列表循环 3、随机 4、单曲循环 1）；播放/暂停/切歌优先通过 QQ 主窗口的 `WM_APPCOMMAND` 媒体命令。
- 真实播放队列来自 `%APPDATA%\Tencent\QQMusic\qmlist64.db`。插件在临时副本上按 1024 字节页解密 XXTEA，读取 `Cat` 表 `播放队列` 的本地歌曲顺序，再按 `SongInfo.dwSigID` 关联 `nWebID / wcsTitle / wcsAuthor`；当前高亮项用内存读到的完整 `nWebID` 匹配。原数据库不会被修改或以独占方式打开。
- 账号歌单同样来自 `qmlist64.db`：`Cat_nUser <> 0` 的行按 `Cat_nType` 分为自建歌单（0）和收藏歌单（1），歌单名、歌曲数与 `Cat_strAlbumPicUrl` 封面地址一并读取，封面在后台缓存到本地；点击后按 `Cat_nCatID` 读取该歌单的完整歌曲序列。`播放全部` 使用客户端 `/catplay <Cat_nCatID>`；点选队列或歌单内的歌曲时，插件通过多曲 `/playbysongid` 一步直切目标曲目并排入后续队列，无需逐首轮切。
- 账号过滤：QQ 从 `QQMusicServiceConfig.ini` 的 `[Account] Uin` 读取当前 UIN，仅显示该 UIN 的歌单；若该文件缺失，则只有数据库里仅存在一个用户时才启用，否则拒绝展示以避免多个账号的歌单混在一起。

### 酷狗音乐

- 只读打开酷狗主进程，按 `kugou.dll` 的 x64 单例初始化指令特征解析全局指针、播放器虚表和曲目对象虚表；依次校验两个虚表、模块 PE 版本、曲目指针稳定性、时长/进度范围。当前曲目对象提供 UTF-16「歌手 - 歌名」、时长（毫秒）、进度（100ns tick）与 `MixSongID`。
- 酷狗的 SMTC 时间轴为空，因此显示用的实时进度取自上述内存对象；SMTC 继续提供歌名、歌手、播放状态和封面。
- 进度跳转采用与现有开源研究一致的 `kgplayer` 原生 seek 调用：仅对 PE 指纹已验证的 `20.1.71.28046` 与 `20.1.75.28047` 构建开放。调用时在酷狗进程内分配一小段临时 stub、通过 `CreateRemoteThread` 调用 `kgplayer` 的 seek 方法并等待返回，随后立即释放线程和远程内存；不会留下持久注入、钩子或修改客户端文件。未验证的版本会拒绝远程调用，但仍可读取时间和曲目信息。
- 播放/暂停/上一曲/下一曲以及播放模式菜单通过发往酷狗窗口的定向窗口消息操作：播放控制按正常窗口布局的底部控制栏定位，最小化时同样有效；模式菜单用 `Home → ↓×N → Enter` 选择顺序/列表循环/随机/单曲循环。不会抢占前台焦点，也不会发送系统级键盘输入。
- 真实播放队列来自 `%APPDATA%\KuGou8\KGMusicV3.db` 的 `PlayQueueAssistItem_*` 表。插件对临时副本按页做 AES 解密，读取 `SortID / MixSongID / SongName / Singer`，并用内存中的 `MixSongID` 确定当前项。`KuGou.ini` 的 `PlaybackOrderMode` 中 `1=单曲循环、2=列表循环、3=随机` 已实测；值 `4` 暂按顺序播放处理。
- 同 QQ 一样，点选队列歌曲仅通过上一曲/下一曲按索引步进，不改写播放队列数据库；随机模式或超过 30 步时会拒绝并提示。
- 酷狗账号歌单来自 `%APPDATA%\KuGou8\playlistV3.db`：`CloudListTable` 提供歌单列表，`CloudList_<CloudListID>` 提供有序歌曲。插件读取歌单名、歌曲数、私密标记与封面地址；自建/收藏按 `OwnerUserID` 与 `UserID` 判断。酷狗当前没有可用的本地无焦点“播放指定歌单”命令，所以侧栏提供歌单与歌曲浏览，不显示「播放全部」；点选歌曲仅在目标歌曲已经位于当前活动队列时可成功步进，否则会提示失败而不改动队列。
- 账号过滤：酷狗从 `KuGou.ini` 的 `[Collect] LastUserId` 读取当前账号，只查询 `CloudListTable.UserID` 等于该账号的歌单，并在打开歌单歌曲前再次校验歌单归属。

### 账号切换与侧栏自动刷新

- 插件读取歌单的后端缓存以「数据库修改时间 + 文件长度 + 当前账号」为键：任一变化都会重新解密读取，不会永久缓存旧账号歌单。
- 播放列表窗口打开时，插件每 **2.5 秒**检查一次来源、账号与歌单数据库；同一账号内增删歌单、改名或切换账号后，侧栏会自动刷新，不需要重启游戏。切换到另一个播放器时，下一帧就会立即重新读取对应歌单。
- 如果你正在查看的账号歌单被删除，或切换账号后该歌单已不存在，插件会自动切回「当前播放」队列，避免继续显示旧账号的歌单内容。
- 后台刷新遇到播放器正在写数据库导致的短暂读取失败时，会保留当前已显示的列表，等下一轮继续读取。
- QQ / 酷狗的音乐播放器若正在写库，最多延迟一个刷新周期（约 2.5 秒）显示新增或删除的歌单；这不是账号服务器的实时推送，而是本地数据库变化检测。

### 兼容性与权限边界

- 原生适配仅支持 Windows x64，并要求插件与播放器处于同一登录用户会话；默认不需要管理员权限。
- 客户端升级后若特征码变化，读取器会失败关闭并退回原有 SMTC 能力，不会使用未经校验的固定偏移。酷狗 seek 额外按构建 PE 指纹白名单启用。
- 需要播放器已注册 Windows SMTC 会话（旧版插件也依赖这一点）。本版没有引入全局输入钩子、驱动或 FFXIV 游戏内存读取。
- 已知边界：酷狗账号歌单的「播放全部」与“把任意歌单替换为当前队列”尚未接入（客户端没有已验证的无焦点命令）；酷狗歌单歌曲仅在当前活动队列中时可点选；点选队列在随机模式及超过 30 步时不开放；Kugou 32 位旧版不在本版支持范围；QQ 没有窗口可见性/最小化限制，酷狗最小化时底部控制与模式菜单已验证仍可用。
- 歌单封面：QQ 使用歌单库中的封面 URL 在后台下载缓存，首次打开可能先显示占位图；酷狗当前歌单没有可靠的本地封面路径，显示占位图。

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

打包输出位于 `dist/latest.zip`（瘦身插件包）与 `dist/winrt-deps.zip`（WinRT 运行库备用压缩包），脚本会在打包时自动校验运行库 SHA-256 与源码内置指纹一致。

## 本地实测（2026-12-25）

- QQ 音乐 `21.21`（x86）：内存歌曲 ID / 恢复 ID 读取、播放与暂停、`/seekto` 跳转、`/playmode` 模式切换、`qmlist64.db` 真实队列读取、账号歌单读取（16 个歌单：12 个自建 + 4 个收藏）、歌单歌曲读取、`/catplay` 播放全部与点选歌单歌曲均在本机实机验证。
- 账号过滤：使用数据库副本 + 模拟切换 `QQMusicServiceConfig.ini` 的 UIN，确认同一后端实例的缓存会从 16 个歌单变为 0 再恢复 16 个；酷狗用副本 + 模拟切换 `KuGou.ini` 的 `LastUserId`，确认 2 → 0 → 2。没有修改真实账号，也没有在本机实际登录切换账号。
- 酷狗音乐 `20.1.75.28047`（x64）：内存进度与时长、原生 seek、底部控制栏在最小化状态下的播放/暂停与上一曲/下一曲、模式菜单切换、`KGMusicV3.db` 队列读取与队列步进均在本机实机验证。
- 酷狗音乐歌单读取：已读取 `playlistV3.db` 的 `我喜欢`（5 首）与 `默认收藏`（空）及歌曲列表；酷狗歌单「播放全部」未接入。
- Release 解决方案构建通过，0 错误、0 警告。
- 未在游戏内进行最终烟测（本机未启动 FFXIV 游戏界面）；网易云、Spotify 的原有功能未改动其调用路径。

## 致谢与许可

- 原版概念与早期模块实现：**ikroas**
- 独立插件重构与维护：[XiaoziTAT](https://github.com/XiaoziTAT)
- 优化建议与贡献：[QianChangUwU](https://github.com/QianChangUwU)
- 原生 QQ / 酷狗适配的逆向与格式参考：[ANYNC/TaskbarLyrics](https://github.com/ANYNC/TaskbarLyrics)、[Baka-Sky/Kugou-Music-TimeLine](https://github.com/Baka-Sky/Kugou-Music-TimeLine)、[yuan-yannick/kugou-native-mcp](https://github.com/yuan-yannick/kugou-native-mcp)。许可证与具体使用范围见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。
- 本项目使用 [MIT License](LICENSE) 开源。
