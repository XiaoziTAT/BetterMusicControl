# BetterMusicControl 2.0 架构

插件保留主程序集和内嵌后端两个程序集。两边共享快照定义，通过 BackendClient 传递序列化结果。后端不引用 Dalamud 的绘制类型。

## 一首歌如何到达悬浮窗

1. Windows 媒体会话（SMTC）发出事件。SessionEventMonitor 合并短时间内的通知，RefreshPump 负责唤醒和定时刷新。同一时间只运行一次刷新。
2. MediaSessionController 选择会话，读取属性，并协调无会话、待机和正常播放三条路径。TrackResolver 汇总原始署名、平台版本、展示署名以及封面线索。
3. PlaybackIdentity 识别本轮播放，PlaybackTimeline 计算位置。ArtworkResolver 决定封面、背景和缓存来源，LyricsProvider 负责歌词请求和匹配，LyricParser 负责解析。
4. 后端发布一份 MediaSnapshot。PlaybackService 收到结果后检查生命周期和临时操作反馈。窗口读取快照，ProgressBar、LyricsRenderer、VinylRenderer 和 PlaybackControls 各自维护本地交互或动画。
5. 用户操作经 IPlaybackActions 或 IOverlayCommands 返回应用层。MediaTransport 处理播放、模式和进度请求，PlaylistPlayback 处理队列播放。

## 状态归属

| 状态 | 所有者 | 变更规则 |
| --- | --- | --- |
| 当前播放器与会话 | 后端 Services/MediaSessionController | 会话变更时重新订阅，断开时重置关联状态 |
| 曲目标识 | Tracks/PlaybackIdentity | SongId 只在同一来源内有意义。PlaybackSequence 区分不同播放轮次，0 表示无会话 |
| 原始和展示歌手 | Tracks/TrackResolver 与 Core/TrackMatching | OriginalArtist 保留原始证据，Artist 用于显示。补齐多人署名不应触发切歌 |
| 时间轴 | Playback/PlaybackTimeline | 跳转会推进变更计数。刷新跨越异步等待后重新核对，避免覆盖较新的进度 |
| QQ 歌词 | Players/QqMusic 与 Services/LyricsProvider.QqMusic | 区分播放 ID、歌曲 MID 和目录 ID。独立匹配、重试、缓存和诊断，跨平台补充仅回写 QQ 当前请求。详见[播放器适配](PLAYER_ADAPTERS.md) |
| 封面 | Artwork/ArtworkResolver | ArtworkKey 区分来源、歌曲 ID、标题、原始署名、专辑和待确认 ID。媒体属性更新后丢弃在途的过期刷新 |
| 指令反馈 | Application/PlaybackService 与 Playback/PlaybackModeFeedback | 播放和暂停跟随播放序号，音量和播放模式跟随播放器。失败时只允许当前请求回退 |
| 队列与历史 | Playlists、Sessions/SessionHistory、Application/PlaylistController | 后端处理队列和记录，应用层维护窗口所需的列表、选中项和操作状态 |
| 窗口和资源 | Plugin、MusicOverlayWindow、Windows 下的缓存 | 在 UI 线程绘制，资源由创建者释放。组件不自行订阅媒体会话 |

## 设置与显示

- MusicConfigWindow 负责页面导航、字段对齐和编辑收尾。Windows/Settings 下的 Overlay、Appearance、Fonts、Player、Advanced 分别维护一个页面。新增设置要同时检查相关控件的可见条件、切页保存和配置迁移。
- Configuration v11 保存用户选项和手动值。Normalize 迁移 v10 的三个开关，并同步旧开关。Automatic 只保存本次运行的显示参数。窗口、文字与字体管理器统一读取 Display。切换至仅适配字号时，SetSizing 捕获当前窗口比例。
- AdaptiveLayoutEngine 读取视口、DPI、卫月缩放和实际可用区域。OverlayVectorTextCache 在后台测量字面。AdaptiveTypography 输出目标像素大小，StablePixels 在尺寸变化稳定后更新离散字号。
- AdaptiveEdges 根据目标像素尺寸、前景与背景的亮度、透明度等计算渲染参数。VectorRenderTuning 应用偏好。矢量图标以各自的基准绘制尺寸计算，避免悬停动画逐帧更换纹理。
- LyricsRenderer 按当前歌词、字号、可用宽度和时长缓存 AdaptiveScroll 的结果。每帧通过播放时间取位移或片段，换行、换歌和图集变更时重算。LyricScrollMath 保留手动模式、标题和歌手的循环滚动。

## 生命周期

Plugin 负责宿主加载、指令、配置、窗口与依赖装配。ApplicationHost 在调用时取得当前后端和配置。卸载时停止新请求、取消任务、停止刷新、解绑回调并释放后端和 UI 资源。EmbeddedDependencies.UnregisterResolver 解除解析器引用，便于加载上下文回收。单独释放 BackendClient 不能覆盖这一环节。

## 维护入口

- [重构记录及剩余风险](AUDIT.md) 和 [本地开发](DEVELOPMENT.md)
- [播放器适配](PLAYER_ADAPTERS.md)、[皮肤开发](SKIN_DEVELOPMENT.md) 和 [渲染](RENDERING.md)
- [测试清单](TESTING.md)、[排错](TROUBLESHOOTING.md) 和 [打包与回退](RELEASE.md)
