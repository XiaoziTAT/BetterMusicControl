using BetterMusicControl.Services;
using BetterMusicControl.Core;
using System.Text.Json;

internal static class RegressionCases
{
    public static void Run(Action<bool, string> check)
    {
        var tracker = new PlaybackIdentity();
        var first = tracker.Observe("cloudmusic", "", "同名", "甲", "合唱");
        check(first == tracker.Observe("cloudmusic", "101", "同名", "甲 / 乙", "合唱"), "补齐 ID 和合唱歌手不换歌");
        check(first == tracker.Observe("cloudmusic", "", "同名", "甲", ""), "临时丢失 ID 不换歌");
        var second = tracker.Observe("cloudmusic", "102", "同名", "甲", "独唱");
        check(second != first, "同名同首位歌手不同 ID 能换歌");
        var third = tracker.Observe("cloudmusic", "101", "同名", "甲", "合唱");
        check(third != second && third != first, "A → B → A 不复用旧播放序号");
        var replay = tracker.Observe("cloudmusic", "101", "同名", "甲", "合唱", restarted: true);
        check(replay != third, "已确认重播时推进序号");
        var qq = tracker.Observe("QQMusic", "101", "同名", "甲", "合唱");
        check(qq != replay, "不同播放器的相同数字 ID 相互隔离");
        tracker.Disconnect();
        check(qq != tracker.Observe("QQMusic", "101", "同名", "甲", "合唱"), "断开后重新连接换代");
        var unknown = tracker.Observe("Generic", "", "同名", "甲", "合唱");
        check(unknown != tracker.Observe("Generic", "", "同名", "甲", "独唱"), "无 ID 时用明确的专辑变化区分版本");
        var snap = new MediaSnapshot { HasSession = true, PlaybackSequence = second, SongId = "102", Title = "同名", Artist = "甲" };
        List<PlaylistItem> queue = [new("101", "同名", "甲 / 乙"), new("102", "同名", "甲")];
        check(!PlaylistMatching.TrackMatches(snap, queue[0]) && PlaylistMatching.FindCurrentIndex(snap, queue) == 1, "歌单验证排除错误合唱版");
        check(PlaylistMatching.FindCurrentIndex(snap with { SongId = "", Artist = "" }, queue) == -1, "歧义版本不猜测队列位置");
        check(PlaylistMatching.FindCurrentIndex(snap with { SongId = "" }, queue) == 1, "歌手包含关系不等同于相同歌手");
        check(JsonSerializer.Deserialize<MediaSnapshot>(JsonSerializer.Serialize(snap)) == snap, "播放序号和 ID 完整跨越 JSON 边界");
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
