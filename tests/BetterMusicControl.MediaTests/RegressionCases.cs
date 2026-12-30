using BetterMusicControl.Core;
using System.Text.Json;

internal static class RegressionCases
{
    public static void Run(Action<bool, string> check)
    {
        var start = TimeSpan.FromSeconds(10);
        var end = TimeSpan.FromSeconds(130);
        var projection = MediaTimeline.Project(start, end, TimeSpan.FromSeconds(60));
        check(projection.Position.TotalSeconds == 50 && projection.Duration.TotalSeconds == 120, "非零媒体起点换算");
        check(!MediaTimeline.Project(end, start, end).HasSeekableDuration, "无效时间轴不可拖动");
        check(MediaTimeline.TryResolveSeekPosition(start, end, projection.Position, out var ticks)
              && ticks == TimeSpan.FromSeconds(60).Ticks, "相对进度与播放器进度往返");
        check(MediaTimeline.TryResolveSeekPosition(start, end, end, out ticks) && ticks == end.Ticks, "进度越界时钳制到末尾");
        check(!MediaTimeline.TryResolveSeekPosition(TimeSpan.MinValue, TimeSpan.MaxValue, end, out _), "时间轴溢出安全失败");
        check(MediaSessionSelection.MatchesPreferredPlayer("cloudmusic.exe", "netease")
            && !MediaSessionSelection.MatchesPreferredPlayer("QQMusic.exe", "netease"), "切换播放器时隔离来源");
        check(JsonSerializer.Deserialize<MediaSnapshot>("{}") == MediaSnapshot.Initial, "旧快照缺失字段时使用初始值");
        foreach (var scale in new[] { 0.8f, 1f, 1.25f, 1.5f, 2f })
        {
            float Offset(float t) => LyricScrollMath.Compute(600*scale, 300*scale, 18*scale,
                t, 7, 60*scale, 20*scale, true, true).OffsetPx;
            var previous = 0f;
            var valid = Offset(0) == 0;
            for (var i = 1; i <= 420; i++)
            {
                var offset = Offset(i / 60f);
                valid &= float.IsFinite(offset) && offset >= previous && offset <= 300 * scale + 0.01f;
                previous = offset;
            }

            check(valid && previous > 0, $"歌词滚动在 {scale:P0} 缩放下单调且不越界");
        }
    }
}
