# QQ 音乐歌词处理说明

## 问题表现

QQ 音乐直接播放和从插件歌单点播时，SMTC 上报的曲目资料可能不同。播放 ID 是客户端队列标识，不能直接当作 QQ 歌曲目录 ID 或歌词 MID。部分曲目还会把 VIP 试听长度报成 30 或 60 秒，歌手署名也可能不完整。旧流程拿这些信息去搜歌词，容易搜不到、选错版本，或在歌词头校验时拒收客户端正在播放的版本。

QQ 的 Smartbox 搜索也不是稳定的通用曲名搜索。部分带重音字符或分级后缀的标题直接搜索会没有候选。即使找到候选，搜索建议里的数字字段也不能视作已经核实的目录 ID。

## 当前处理流程

1. `TrackResolver` 保留 SMTC 当前曲目资料和播放 ID，并向 `QqMusicQueueReader` 请求补充身份。
2. `QqMusicQueueReader` 从 QQ 本地 `qmlist64.db` 的 `SongInfo` 表建立播放 ID 到歌曲 MID 的索引。索引按文件路径、长度和修改时间缓存。刷新播放状态时只查内存快照，不在刷新线程读取数据库。首次未命中或数据库变化时，合并成一次后台读取，并节流重复刷新，不需要先打开插件歌单窗口。
3. 匹配本地歌曲时仍核对曲名、歌手、专辑和时长。已知播放 ID 优先用于收窄候选。发现同一播放 ID 对应多个不同 MID 时不猜测。确认命中后，补齐歌曲 MID、完整歌手和目录时长。
4. 有已确认的歌曲 MID 时，先请求 QQ 明文 LRC 接口。失败后再请求 `GetPlayLyricInfo`，核对业务状态、响应身份、歌词标题和有效时间行。该路径不再先多发一次详情请求，也不会把播放 ID误传为歌词目录 ID。
5. 没有 MID 时，先核对可用的目录 ID。无法确认时按曲名搜索并核验候选详情。主搜索没有可用候选时最多再用主歌手名搜索一次，仍执行同一套标题、歌手、时长、专辑和版本评分检查。最多检查三个候选，无法唯一确认就不采用。
6. QQ 歌词不可用时，才尝试酷狗和网易云歌词，并核对曲名、歌手、时长及歌词头。回退歌词保存在对应请求结果中，不会污染其他播放器的歌词缓存。

## 特殊信息处理

- QQ 30 秒和 60 秒试听片段可与更长的完整曲目匹配，但需要播放 ID 或曲目其它字段提供佐证。普通时长冲突仍会拒绝。
- 32 位 QQ 客户端在曲目超过 7 分 09.5 秒（`2^32` 个 100ns tick）时，SMTC 上报的 `EndTime` 会按 429.497 秒回绕。时间轴与 QQ 曲目匹配层会按回绕模数及已知曲库时长还原真实总长，并在跨越 7 分 09.5 秒时保持进度连续。
- 搜索匹配可受控处理 `(Explicit)`、`(Clean)`、括号别名和中日双语标题。翻唱、现场、伴奏、合唱等版本标记保留为曲目差异。
- QQ 详情歌手字段兼容 `singer[].name` 和 `singer[].title`。歌手分隔符和括号注音可用于集合匹配，但不能仅因名字包含关系就合并不同歌手。
- 播放 ID、QQ 歌曲 MID 和专辑 MID 分开使用。播放 ID 用于队列和本地曲库定位，歌曲 MID 用于歌词请求，专辑 MID 仅参与封面 URL。

## 缓存、取消与诊断

QQ 歌词使用独立的内存缓存，最多保存 32 份已确认结果，10 分钟过期。重复刷新合并请求，切歌或切换播放器会取消旧请求，迟到响应不能覆盖当前歌曲。失败按退避策略重试，已有新身份资料时可以提前启动新一轮查询。

开发者诊断只显示查询路径、匹配数量、失败类别、用时和缓存状态，不显示标题、歌手、歌词或数据库路径。插件没有读取 QQ 进程内存，也没有调用 QQ 客户端内部函数。

## 相关代码

| 文件 | 职责 |
| --- | --- |
| `BetterMusicControl.Backend/Services/QqMusicQueueReader.cs` | 本地曲库读取、MID 索引、后台刷新与快照缓存 |
| `BetterMusicControl.Backend/Players/QqMusic/QqTrackIdentityResolver.cs` | MID 提取和本地队列行核对 |
| `BetterMusicControl.Backend/Players/QqMusic/QqTrackMatcher.cs` | 曲名、别名、歌手、试听长度和版本边界 |
| `BetterMusicControl.Backend/Players/QqMusic/QqRecordingLookup.cs` | 详情核验、Smartbox 搜索及有限候选查询 |
| `BetterMusicControl.Backend/Players/QqMusic/QqLyricsResolver.cs` | QQ 解析、平台回退与身份约束 |
| `BetterMusicControl.Backend/Players/QqMusic/QqLyricApi.cs` | QQ LRC、备用歌词接口、响应校验和时间轴解析 |
| `BetterMusicControl.Backend/Players/QqMusic/QqLyricsCache.cs` | QQ 专用结果缓存和重试退避 |
| `BetterMusicControl.Backend/Players/QqMusic/QqLyricsDiagnostics.cs` | 单次查询诊断摘要 |
| `BetterMusicControl.Backend/Tracks/TrackResolver.cs` | 合并 SMTC、队列、曲库及已核实歌手信息 |
| `BetterMusicControl.Backend/Sessions/SessionEventMonitor.cs` | 曲库索引刷新完成后唤醒媒体刷新 |
| `tests/BetterMusicControl.MediaTests/QqLyricsCases.cs` | QQ 身份、歌词接口、候选匹配、缓存和切换回归 |

`QqMusicQueueReader` 的本地数据库解码参考了 MIT 许可的 TaskbarLyrics。发布包中保留其版权及许可证声明，见 `THIRD_PARTY_NOTICES.md`。

## 验证范围

离线测试覆盖了队列 MID 直取、试听长度补齐、重音标题回退、Explicit 标题、歌手别名、候选歧义、响应头冲突、切歌取消、缓存隔离和无效播放 ID 拒绝。离线通过不能代替不同 QQ 客户端版本与真实曲目的游戏内验收。数据库字段或 QQ 接口变化时，应先检查脱敏诊断和兼容性，再调整版本适配。
