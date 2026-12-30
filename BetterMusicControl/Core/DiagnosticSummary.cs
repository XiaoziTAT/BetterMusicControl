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
            + $"上次刷新 {refreshUs / 1000d:F2} ms  ·  上一帧插件 UI {drawUs / 1000d:F2} ms\n"
            + $"文字缓存 {texts}  ·  动态图标缓存 {icons}  ·  存在错误 {!string.IsNullOrEmpty(state.Error)}";
    }
}
