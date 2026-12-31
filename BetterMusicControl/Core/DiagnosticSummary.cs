namespace BetterMusicControl.Core;

internal static class DiagnosticSummary
{
    // Never include titles, account data, lyrics, player paths or raw exceptions in copied text.
    public static string Format(MediaSnapshot state, long refreshUs, long drawUs, int texts, int icons)
    {
        var source = state.SourceAppUserModelId;
        var player = !state.HasSession ? "离线"
            : PlayerSources.IsNetEaseSource(source) ? "网易云音乐"
            : PlayerSources.IsQqMusicSource(source) ? "QQ 音乐"
            : PlayerSources.IsKugouSource(source) ? "酷狗音乐" : "通用 SMTC";
        var version = typeof(DiagnosticSummary).Assembly.GetName().Version;
        var cover = string.IsNullOrEmpty(state.CoverPath) ? "无" : state.CoverOrigin.ToString();
        var lyric = state.LyricLineIndex >= 0 || state.NextLyricLineIndex >= 0 ? state.LyricOrigin.ToString() : "暂无时间行";
        return $"BetterMusicControl {version}  ·  {player}\n"
            + $"播放序号 {state.PlaybackSequence}  ·  有歌曲 ID {state.SongId.Length > 0}  ·  歌手有补充 {state.OriginalArtist != state.Artist}\n"
            + $"封面 {cover}  ·  缓存命中 {state.CoverCacheHit}  ·  歌词 {lyric}\n"
            + (PlayerSources.IsQqMusicSource(source) && state.QqLyrics is { } qq ? FormatQq(qq) : "")
            + $"上次刷新 {refreshUs / 1000d:F2} ms  ·  上一帧插件 UI {drawUs / 1000d:F2} ms\n"
            + $"文字缓存 {texts}  ·  动态图标缓存 {icons}  ·  存在错误 {!string.IsNullOrEmpty(state.Error)}";
    }

    private static string FormatQq(QqLyricDiagnostics qq)
    {
        var route = qq.Route switch
        {
            QqLyricRoute.QueueMid => "队列 MID", QqLyricRoute.DetailMid => "详情 MID",
            QqLyricRoute.SearchMid => "搜索 MID", QqLyricRoute.VerifiedId => "已核对数字 ID",
            QqLyricRoute.HeaderCheck => "歌词头核对", QqLyricRoute.PlayLyric => "QQ 备用接口",
            QqLyricRoute.Kugou => "酷狗补充", QqLyricRoute.NetEase => "网易云补充", _ => "待确认"
        };
        var reason = qq.PrimaryFailure is { } failure ? $"  ·  首选途径{Status(failure)}" : "";
        var header = qq.HeaderMismatch switch
        {
            QqHeaderMismatch.Title => "歌词头标题冲突",
            QqHeaderMismatch.Artist => "歌词头歌手冲突",
            QqHeaderMismatch.TitleAndArtist => "歌词头标题与歌手冲突",
            _ => "",
        };
        return $"QQ 歌词 {Status(qq.Status)}  ·  {route}{reason}\n"
            + $"第 {qq.Attempt} 次  ·  候选 {qq.Candidates}  ·  {qq.ElapsedMs} ms  ·  歌词缓存命中 {qq.CacheHit}\n"
            + (qq.LookupAttempted
                ? $"QQ 匹配 搜索项 {qq.SearchItems}  ·  标题 {qq.TitleMatches}  ·  歌手 {qq.ArtistMatches}  ·  详情核验 {qq.VerifiedDetails}/{qq.DetailChecks}\n"
                : "QQ 匹配 搜索未执行\n")
            + (header.Length > 0 ? $"QQ 校验 {header}\n" : "");
    }

    private static string Status(QqLyricStatus status) => status switch
    {
        QqLyricStatus.Loading => "查询中", QqLyricStatus.Ready => "已加载",
        QqLyricStatus.Instrumental => "纯音乐或伴奏", QqLyricStatus.MissingIdentity => "缺少曲目标识",
        QqLyricStatus.IdentityConflict => "曲目信息冲突", QqLyricStatus.Ambiguous => "版本不唯一",
        QqLyricStatus.HeaderConflict => "歌词头不匹配", QqLyricStatus.NoTimeline => "无有效时间行",
        QqLyricStatus.ServiceError => "接口返回异常", QqLyricStatus.Timeout => "超时", _ => "暂不可用"
    };
}
