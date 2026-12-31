# BetterMusicControl 性能诊断记录

日期：2026-12-31
目标代码：BetterMusicControl 1.5.0.0
诊断范围：本机 FFXIV 进程的短时 .NET 运行时采样，以及仓库内的主要绘制和媒体刷新路径

## 结论

本次采样没有定位到可归因于当前仓库版本的持续 CPU 热点，因此没有加入猜测性的性能优化。短时 trace 的线程样本主要落在等待和休眠调用上，`WindowSystem.Draw` 在样本中的占比很低。采样时无法确认运行中的游戏进程加载了 v1.5.0.0。XIVLauncherCN 的本机安装目录只找到 BetterMusicControl 1.4.2.0，而仓库目标版本是 1.5.0.0，因此不能把进程指标归到这次改动。

这份结果适合作为环境基线，不足以代表用户反馈时的高负载场景。若要得到可用于性能改动的证据，应使用 v1.5.0.0，在悬浮窗、播放列表窗口、滚动歌词和媒体切换等实际场景下重新采样。

## 采样方法

- 目标进程：本机 `ffxiv_dx11`，PID 4756。
- 运行时计数器：`dotnet-counters`，12 秒，`System.Runtime`。
- 线程调用栈：`dotnet-trace` 的 `dotnet-sampled-thread-time` profile，12 秒。
- 另采集 12 秒 `Microsoft-DotNETCore-SampleProfiler` trace，用于核对采样工具可用性。
- 采样期间没有操作游戏，也没有主动打开或切换 BetterMusicControl 窗口。
- 原始 trace 留在被忽略的 `obj/perf-tools/captures` 中，没有放进仓库，避免一并分发进程运行数据。

## 观察结果

### 调用栈

线程样本的主要条目为 `LowLevelLifoSemaphore.WaitForSignal`、`WaitHandle.WaitOneNoCheck`、`SemaphoreSlim.WaitUntilCountOrTimeout` 和 `Thread.Sleep`。`WindowSystem.Draw` 的 exclusive 样本占比约 0.01%，inclusive 约 0.04%。这个短采样中没有出现可确认属于 BetterMusicControl 1.5.0.0 的热点方法。

### 运行时计数器

12 秒内，整个游戏进程的数据如下。

| 指标 | 观察值 | 说明 |
| --- | ---: | --- |
| 工作集 | 约 574 MiB 到 1,372 MiB，均值约 848 MiB | 属于整个游戏进程，不能归因到插件 |
| 每秒托管分配量 | 均值约 11.0 MiB/s，单次最高约 68.6 MiB/s | 短时采样，不代表稳定负载 |
| `InvalidCastException` | 均值约 30 次/s，最高 60 次/s | 未取得足以归属到具体插件的异常调用栈 |
| Gen 2、LOH、已提交堆 | 采样期间数值较高 | 运行时快照，不能单独说明泄漏或归属 |

这些数值值得在加载 v1.5.0.0 后的代表性场景中复测。它们本身不构成修改 BetterMusicControl 的证据。

## 仓库内的候选路径

源码审查重点查看了以下路径。

1. `Plugin.DrawUi` 到浮窗和播放列表窗口的每帧绘制。
2. `RefreshPump`、`PlaybackService.RefreshCoreAsync` 和 `MediaSessionController.RefreshCoreAsync` 的媒体刷新链。
3. 没有 SMTC 会话时，网易云和酷狗原生状态探测。
4. 播放列表窗口打开时的歌单同步，以及 QQ、酷狗数据库缓存。
5. 矢量文字栅格化任务和缓存。

这些路径都存在可测量的成本，但仅凭调用频率或代码结构不足以判定瓶颈。仓库已有 `Plugin.LastDrawMicroseconds` 和 `PlaybackService.RefreshMicroseconds` 两个观测值，可在后续实际场景中记录 P50、P95、P99，再结合 CPU、GC 和文件 I/O trace 判断热点。

## 本次处理

- 未改变刷新间隔、缓存容量、渲染算法或窗口绘制频率。
- 未发现能安全归因到 v1.5.0.0 的热点，故没有提交性能专属代码改动。
- 设置文案和 tooltip 的修改独立于性能诊断，随后通过构建和测试验证。

## 后续采样建议

用当前发布 DLL 运行并确认版本后，分别记录空闲、主悬浮窗、播放列表窗口、长歌词滚动、歌单切换和播放器退出恢复场景。每个场景采集至少 60 秒。记录当前播放源、窗口状态和复现步骤，再对比插件自己的绘制与刷新耗时、GC 分配、CPU 栈和文件 I/O。发现热点后只针对对应路径调整，并保留三种播放器的切歌、暂停、拖动进度、歌单变化及 UI 缩放回归。
