using BetterMusicControl.Windows;
using BetterMusicControl;
using BetterMusicControl.Services;
using BetterMusicControl.Core;
using System.Text.Json;

internal static class RegressionCases
{
    public static void Run(Action<bool, string> check)
    {
        AdaptiveCases.Run(check);
        check(TrackResolver.SelectSmtcTrackArtist("KuGou.exe", "", "专辑名") == ""
            && TrackResolver.SelectSmtcTrackArtist("QQMusic.exe", "", "专辑名") == ""
            && TrackResolver.SelectSmtcTrackArtist("cloudmusic.exe", "", "专辑名") == "",
            "音乐客户端缺少歌曲歌手时不把专辑歌手塞进 SMTC 歌手字段");
        check(TrackResolver.SelectSmtcTrackArtist("KuGou.exe", " 张靓颖 ", "专辑名") == "张靓颖"
            && TrackResolver.SelectSmtcTrackArtist("other-player.exe", "", "专辑署名") == "专辑署名",
            "播放器来源字段策略保留有效歌曲歌手和通用来源兼容");
        var qqFullArtist = "ChiliChill乐团 / 洛天依Official";
        check(TrackResolver.ResolveQqDisplayArtist("ChiliChill乐团", qqFullArtist, "ChiliChill乐团 / 洛天依") == qqFullArtist,
            "QQ 队列确认到当前歌曲后用队列完整合唱署名覆盖不完整 SMTC");
        check(TrackResolver.ResolveQqDisplayArtist("ChiliChill乐团", "", qqFullArtist) == qqFullArtist
            && TrackResolver.ResolveQqDisplayArtist("ChiliChill翻唱版", "", qqFullArtist) == "ChiliChill翻唱版",
            "QQ API 歌手仅在与 SMTC 歌手匹配时补全，避免错配版本");
        using (var artistProvider = new LyricsProvider(new StubHandler((_, _) => Task.FromResult("{}"))))
        {
            var artistTemp = Directory.CreateTempSubdirectory("bmc-artist-");
            try
            {
                TrackResolver CreateResolver(Func<LyricsProvider.QqTrack, LyricsProvider.QqTrack> identity) => new(
                    new NetEaseRecordingResolver(new NetEaseQueueReader(), artistProvider),
                    new KugouQueueReader(artistTemp.FullName), artistProvider, identity);
                var resolvedQueueArtist = CreateResolver(track => track with
                {
                    SongMid = "001AFhMD208BNk",
                    Artist = qqFullArtist,
                }).Resolve("QQMusic.exe", "测试歌曲", "ChiliChill乐团", "测试专辑", "专辑作者",
                    TimeSpan.FromSeconds(225), 1, "", new QqMusicNativeSnapshot(123, false), null);
                check(resolvedQueueArtist.DisplayArtist == qqFullArtist,
                    "QQ TrackResolver 将已核验队列的完整歌手接入实际显示结果");
                var resolvedIncompleteQueueArtist = CreateResolver(track => track with { SongMid = "001AFhMD208BNk" })
                    .Resolve("QQMusic.exe", "测试歌曲", "ChiliChill乐团", "测试专辑", "专辑作者",
                        TimeSpan.FromSeconds(225), 1, "", new QqMusicNativeSnapshot(123, false), null);
                check(resolvedIncompleteQueueArtist.DisplayArtist == "ChiliChill乐团",
                    "QQ 队列只有 MID 但没有补全歌手时不压过当前署名");
                var qqLookupArtist = string.Empty;
                var resolvedAlbumArtist = CreateResolver(track =>
                    {
                        qqLookupArtist = track.Artist;
                        return track;
                    })
                    .Resolve("QQMusic.exe", "测试歌曲", "", "测试专辑", "专辑作者",
                        TimeSpan.FromSeconds(225), 1, "", new QqMusicNativeSnapshot(0, false), null);
                check(resolvedAlbumArtist.DisplayArtist == "" && qqLookupArtist == "专辑作者",
                    "QQ 专辑歌手只作无 ID 时的查找提示，不进入歌手显示");
                var kugouAlbumArtist = CreateResolver(track => track).ResolveDisplayArtist(
                    "KuGou.exe", "测试歌曲", "", "专辑名", null, null);
                check(kugouAlbumArtist == "", "酷狗未提供歌曲歌手时不会把专辑名升级成歌手");
            }
            finally
            {
                artistTemp.Delete(recursive: true);
            }
        }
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
        var key = new ArtworkKey("player", "", "同名", "甲", "甲专辑", "");
        check(key != key with { Album = "乙专辑" } && key != key with { SongId = "123" }
            && key != key with { TrackedId = "321" } && key != key with { Source = "other" },
            "同名歌的封面缓存按专辑、播放器、已知和待确认的播放 ID 隔离");
        var audio = snap with { SourceAppUserModelId = "player", HasVolume = true, VolumePercent = 25f };
        var volume = new VolumeFeedback("player", 60f, 100);
        check(volume.AppliesTo(audio, 99) && !volume.AppliesTo(audio, 100)
            && !volume.AppliesTo(audio with { VolumePercent = 59.5f }, 99)
            && !volume.SamePlayer(audio with { SourceAppUserModelId = "other" })
            && !volume.SamePlayer(audio with { HasSession = false }), "音量预览按播放器隔离，确认、断开或超时后失效");
        var mode = new PlaybackModeFeedback();
        mode.Set("player", "random", 100);
        check(mode.Resolve("player", "cycle", 99) == "random" && mode.Resolve("other", "cycle", 99) == "cycle"
            && mode.Resolve("player", "cycle", 99) == "cycle", "临时播放模式不会带入其他播放器");
        mode.Set("player", "order", 100);
        check(mode.Resolve("player", "", 50) == "" && mode.Resolve("player", "", 50, standby: true) == "order"
            && mode.Resolve("player", "single", 100) == "single", "播放模式等待确认，超时后归还客户端");
        var pending = new PlaybackFeedback(second, true, 100);
        check(pending.AppliesTo(audio, 99) && !pending.AppliesTo(audio, 100)
            && !pending.AppliesTo(audio with { PlaybackSequence = third }, 99), "暂停和播放反馈只作用于原播放序号");
        List<PlaylistItem> queue = [new("101", "同名", "甲 / 乙"), new("102", "同名", "甲")];
        check(!PlaylistMatching.TrackMatches(snap, queue[0]) && PlaylistMatching.FindCurrentIndex(snap, queue) == 1, "歌单验证排除错误合唱版");
        check(PlaylistMatching.FindCurrentIndex(snap with { SongId = "", Artist = "" }, queue) == -1, "歧义版本不猜测队列位置");
        check(PlaylistMatching.FindCurrentIndex(snap with { SongId = "" }, queue) == 1, "歌手包含关系不等同于相同歌手");
        check(JsonSerializer.Deserialize<MediaSnapshot>(JsonSerializer.Serialize(snap)) == snap, "播放序号和 ID 完整跨越 JSON 边界");
        var redacted = DiagnosticSummary.Format(snap with
        {
            SongId = "secret-id", OriginalArtist = "secret-singer", Artist = "secret-person", CoverPath = "secret-path",
            Title = "secret-song", Error = "secret-error", SourceAppUserModelId = "secret-exe", LyricText = "secret-text"
        }, 0, 0, 0, 0);
        check(!redacted.Contains("secret"), "复制诊断不包含媒体信息、路径或异常原文");
        var dirty = new PlaylistSnapshot { Items = [null!, new("1", "一", null!)], CurrentIndex = 1 };
        PlaylistNormalization.NormalizePlaylist(dirty);
        check(dirty.Items.Count == 1 && dirty.CurrentIndex == 0 && dirty.Items[0].Artist == "", "清理空歌单项并修正当前索引");
        var changed = new PlaylistSnapshot { Items = [dirty.Items[0] with { AvailabilityReason = "测试" }], CurrentIndex = 0 };
        check(!PlaylistNormalization.PlaylistSnapshotsEqual(dirty, changed), "可用性说明单独变化时刷新界面");
        var empty = new PlaylistSnapshot { Items = null!, CurrentIndex = 99 };
        PlaylistNormalization.NormalizePlaylist(empty);
        check(empty.Items.Count == 0 && empty.CurrentIndex == -1, "不完整队列可安全显示");
        check(QueuePlanning.BuildRotatedQqSongIds("2", ["1", "2", "3", "1"]).SequenceEqual(["2","3","1"]),
            "QQ 队列从目标歌曲开始循环并去重");
        check(QueuePlanning.BuildRotatedNetEaseSongIds("2", ["1", "2", "", "a", "3"]).SequenceEqual(["2","3","1"]),
            "网易云队列跳过非法 ID 并按目标旋转");
        check(QueuePlanning.QueueIsSamePlaylist(queue, ["102","101"])
            && !QueuePlanning.QueueIsSamePlaylist(queue, ["101","103"]), "轮换队列与换歌单区分");
        check(QueuePlanning.ComputeShortestStepDelta(0, 9, 10, true) == -1
            && QueuePlanning.ComputeShortestStepDelta(0, 9, 10, false) == 9, "队列首尾绕行规则");
        using var provider = new LyricsProvider();
        var timeline = new PlaybackTimeline(provider, new NetEasePlaybackLogReader());
        var epoch = timeline.Epoch;
        timeline.RecordMutation(TimeSpan.FromSeconds(40), true, 1200, true);
        var stale = new TimelineProjection(TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(90), true);
        check(timeline.ForPublication(stale, false, epoch) == (TimeSpan.FromSeconds(40), true),
            "封面等待期间拖动进度，旧刷新不能覆盖新位置或状态");
        var pos = stale.Position;
        var playing = false;
        timeline.ApplyNative(ref pos, stale.Duration, ref playing, true, epoch);
        check(pos.TotalSeconds == 40 && playing, "晚到的本地时间轴不能覆盖拖动");
        check(timeline.ForPublication(stale, false, timeline.Epoch) == (stale.Position, false),
            "新一轮刷新可发布正确进度");
        timeline.Reset();
        check(timeline.ForPublication(stale, true, epoch) == (TimeSpan.Zero, false), "无会话时清空时间轴");
        var parsed = LyricParser.Parse("[00:00.00]作词：测试\n[00:04.00][00:08.00]甲\n[00:02.20]乙");
        check(parsed.LineCount == 3 && parsed.LineStateAt(TimeSpan.FromSeconds(3), default).Text == "乙",
            "离线解析乱序、多时间戳和制作信息");
        check(LyricParser.Parse("[99:NaN]坏数据").LineCount == 0, "非法时间戳不会生成歌词");
        var captionTitle = "";
        var captionArtist = "甲";
        KugouMetadata.FillFromCaption("甲 - 示例", ref captionTitle, ref captionArtist);
        check(captionTitle == "示例" && captionArtist == "甲", "酷狗缺失标题时补全");
        var temp = Directory.CreateTempSubdirectory("bmc-history-");
        try
        {
            var history = new SessionHistory(temp.FullName);
            history.Record("test", "一", "甲");
            history.Record("test", "二", "乙");
            history.Record("test", "二", "乙");
            var loaded = new SessionHistory(temp.FullName);
            check(loaded.GetPlaylist(new() { SourceAppUserModelId = "test" }) is { Items.Count: 2, CurrentIndex: 1 }
                && loaded.TryGetDelta(0, out var delta) && delta == -1, "播放记录去重、重载与定位");
            check(loaded.GetPlaylist(new() { SourceAppUserModelId = "other" }) is null && !loaded.TryGetDelta(-1, out _),
                "播放记录隔离来源并拒绝非法位置");
        }
        finally
        {
            temp.Delete(recursive: true);
        }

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
        float Simulate(int fps)
        {
            var value = 0f;
            for (var i = 0; i < fps; i++) value = AnimationMath.ExpApproach(value, 1, 5, 1f / fps);
            return value;
        }
        check(Math.Abs(Simulate(30) - Simulate(144)) < 0.0001, "动画平滑在 30 帧与 144 帧下保持一致");
        foreach (var scale in new[] { 0.8f, 1f, 1.25f, 1.5f, 2f })
        {
            var layout = OverlayLayout.ComputeHeaderLayout(23*scale, 16*scale, 65*scale, 6*scale, 13*scale, scale);
            check(layout.TotalHeight <= 65*scale && layout.FirstSize >= layout.SecondSize, $"标题布局 {scale:P0}");
            var plan = AdaptiveScroll.Plan("示例", (_, _) => 600 * scale, 300 * scale, 18 * scale, 7, 60);
            float Offset(float t) => (float)plan.At(t).OffsetPx;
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
