using System.Text;
using System.Text.Json;
using BetterMusicControl.Core;
using BetterMusicControl.Services;
using static BetterMusicControl.Services.LyricsProvider;

internal static class QqLyricsCases
{
    private const string Mid = "00TEST01abcDEF";
    private const string Other = "00TEST02abcDEF";
    private const string Base = "The Other Side of Paradise";
    private const string Singer = "Glass Animals";
    private static readonly QqTrack Input = new(9_318_768_634, Base + "（天堂彼岸）", Singer, "专辑甲", 320);
    private const string Timeline = "[01:18.00]模拟行甲\n[01:23.50]模拟行乙";

    public static async Task RunAsync(Action<bool, string> check)
    {
        var location = $"https://stream4.qqmusic.qq.com/{Mid}.wma?test=1";
        check(QqTrackIdentityResolver.ReadMid(location, "D=" + Other) == Mid
            && QqTrackIdentityResolver.ReadMid("", $"D={Other}&0={Mid}&other=1") == Mid,
            "QQ 从队列元数据取歌曲 MID，排除其他标识");
        check(QqTrackIdentityResolver.ReadMid(location, "0=" + Other) == ""
            && QqTrackIdentityResolver.ReadMid(location.Replace(".com/", ".com.example/"), "D=" + Mid) == ""
            && QqTrackIdentityResolver.ReadMid("", "0=12345678901234") == ""
            && QqTrackIdentityResolver.ReadMid("", "0=bad&songmid=" + Mid) == "", "拒绝冲突、非法或非 QQ 的 MID");
        var row = Input with { SongMid = Mid, Title = Base };
        check(QqTrackIdentityResolver.MatchesQueue(Input, row)
            && !QqTrackIdentityResolver.MatchesQueue(Input, row with { SongId = 20 })
            && !QqTrackIdentityResolver.MatchesQueue(Input, row with { Seconds = 300 })
            && !QqTrackIdentityResolver.MatchesQueue(Input, row with { Album = "专辑乙" })
            && !QqTrackIdentityResolver.MatchesQueue(Input, row with { Artist = "翻唱者" }),
            "队列 ID、歌手、时长或专辑冲突时拒绝旧行");
        check(!TrackMatching.SameTitle(Input.Title, Base) && QqTrackMatcher.Title(Input.Title, Base, true)
            && !QqTrackMatcher.Title(Input.Title, Base, false)
            && !QqTrackMatcher.Title(Input.Title, Base + "（另一个名字）", true)
            && !QqTrackMatcher.MatchesDetail(Input with { Seconds = 0, Album = "" }, Base, Singer, "", 320),
            "QQ 译名需要佐证且不改变公用比较器");
        var verifiedDetail = new QqResult(Singer, "", 320_000)
        {
            VerifiedSongId = 101, RecordingTitle = Base, SongMid = Mid
        };
        check(QqTrackMatcher.MatchesHeaders(Input, verifiedDetail, Base, "另一种歌手署名", true)
            && !QqTrackMatcher.MatchesHeaders(Input, verifiedDetail, "另一首歌", "另一种歌手署名", true)
            && !QqTrackMatcher.MatchesHeaders(Input, verifiedDetail, Base, "另一种歌手署名", false),
            "已核实 QQ 曲目标识且歌词标题一致时容忍不同歌手署名");
        const string JapaneseBilingualTitle = "永夜のパレード（永夜的游行）";
        check(QqTrackMatcher.SearchTitle(JapaneseBilingualTitle) == "永夜のパレード"
            && QqTrackMatcher.Title(JapaneseBilingualTitle, "永夜のパレード", true)
            && !QqTrackMatcher.Title(JapaneseBilingualTitle, "永夜のパレード", false)
            && !QqTrackMatcher.Title(JapaneseBilingualTitle, "永夜のパレード（另一译名）", true),
            "QQ 日文原名与中文译名可用于受控匹配");
        foreach (var tag in new[] { "Live", "DJ超燃版", "Remix", "伴奏", "作者版", "翻唱", "加速", "合唱", "粤语", "现场" })
            check(!QqTrackMatcher.Title(Base, $"{Base}（{tag}）", true), $"QQ 不移除版本标签 {tag}");
        check(QqTrackMatcher.CandidateScore(Input, Base, Singer, Input.Album, 320) == 97
            && QqTrackMatcher.CandidateScore(Input, Base, Singer, Input.Album, 300) == 0
            && QqTrackMatcher.CandidateScore(Input, Base, Singer + "乐队", Input.Album, 320) == 0
            && !QqTrackMatcher.Unique(100, 97) && !QqTrackMatcher.Unique(50, 0), "QQ 候选分数、绝对门槛和领先差值");
        check(QqLyricsCache.NextAttempt(1, 5) == 5005 && QqLyricsCache.NextAttempt(2, 5) == 30005
            && QqLyricsCache.NextAttempt(3, 5) == long.MaxValue, "失败重试退避且最多三轮");
        await Task.WhenAll(QueueAsync(check), LookupAsync(check), AmbiguousAsync(check), RetryApiAsync(check),
            QueueRetryAsync(check), RejectUnverifiedPlaybackIdAsync(check),
            RejectAsync(check), SwitchAsync(check), LateIdentityAsync(check), CrossPlatformAsync(check),
            NativeKugouAsync(check), RetryAsync(check), RecoverConflictAsync(check), MidSuggestionAsync(check),
            PreviewAndAliasAsync(check));
        LocalIdentityIndexCases(check);
    }

    private static string Detail(long id, string mid = Mid, string title = Base) => JsonSerializer.Serialize(new
    {
        code = 0, req_1 = new { code = 0, data = new { track_info = new
        {
            id, mid, title, interval = 320, singer = new[] { new { name = Singer } },
            album = new { name = Input.Album, mid = "00ALBUMabc0001" }
        } } }
    });

    private static string Lrc(string lyric) => JsonSerializer.Serialize(new { code = 0, retcode = 0, subcode = 0, lyric });
    private static string Search(params int[] ids) => JsonSerializer.Serialize(new
    {
        code = 0, data = new { song = new { itemlist = ids.Select(id => new { id, name = Base, singer = Singer }) } }
    });

    private static async Task<QqResult> Resolve(LyricsProvider provider, QqTrack track)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(9));
        while (true)
        {
            var result = provider.RequestQq(track);
            if (result.Diagnostics is { Status: not QqLyricStatus.Loading }) return result;
            await Task.Delay(15, timeout.Token);
        }
    }

    private static async Task QueueAsync(Action<bool, string> check)
    {
        var track = Input with { SongMid = Mid };
        var requests = new List<string>();
        using var provider = new LyricsProvider(new StubHandler((req, _) =>
        {
            requests.Add(Uri.UnescapeDataString(req.RequestUri!.Query));
            return Task.FromResult(req.RequestUri.Host == "u.y.qq.com" ? Detail(101)
                : Lrc($"[ti:{Base}]\n[ar:{Singer}]\n" + Timeline));
        }));
        var got = await Resolve(provider, track);
        check(requests.Count == 1 && requests[0].Contains("songmid=" + Mid) && requests[0].Contains("nobase64=1")
            && requests.All(r => !r.Contains("9318768634") && !r.Contains("00ALBUM"))
            && got.Diagnostics?.Route == QqLyricRoute.QueueMid && got.VerifiedSongId == 0
            && QqTrackIdentityResolver.PlaybackId(track) == "9318768634", "播放 ID、目录 ID、歌曲 MID、专辑 MID 各自独立");
        var at = got.LineAt(TimeSpan.FromSeconds(79), TimeSpan.FromSeconds(320));
        check(at.Text == "模拟行甲" && at.NextText == "模拟行乙" && at.NextStartTime.TotalSeconds == 83.5
            && got.LineAt(TimeSpan.FromSeconds(84), default).Text == "模拟行乙"
            && got.LineAt(TimeSpan.FromSeconds(10), default).LineIndex < 0, "案例 1:19 命中正确时间行，前后拖动重新定位");
        provider.StopQq();
        var cached = provider.RequestQq(track);
        check(cached.Diagnostics?.CacheHit == true && ReferenceEquals(got.Lyrics, cached.Lyrics) && requests.Count == 1
            && provider.GetCurrentLine(track.Title, Singer, TimeSpan.FromSeconds(79)).Length == 0,
            "QQ 已确认结果从独立缓存恢复，不写入其他播放器缓存");
        var cache = new QqLyricsCache();
        cache.Store(track, got, 10);
        check(cache.Read(track, 11).Lyrics != null && cache.Read(track with { SongMid = Other }, 11) == QqResult.Empty
            && cache.Read(track, 600010) == QqResult.Empty, "QQ 缓存按歌曲 MID 隔离且十分钟后过期");
        var snap = new MediaSnapshot { HasSession = true, SourceAppUserModelId = "QQMusic.exe", Title = track.Title,
            Artist = Singer, SongId = "9318768634", LyricText = at.Text, QqLyrics = got.Diagnostics };
        var summary = DiagnosticSummary.Format(JsonSerializer.Deserialize<MediaSnapshot>(JsonSerializer.Serialize(snap))!, 1, 1, 1, 1);
        check(summary.Contains("队列 MID") && !new[] { Mid, Singer, Base, at.Text, snap.SongId }.Any(summary.Contains)
            && !DiagnosticSummary.Format(snap with { SourceAppUserModelId = "KuGou.exe" }, 0, 0, 0, 0).Contains("队列 MID"),
            "QQ 诊断跨程序集传递，隐藏曲目、账号相关信息和歌词");
    }

    private static async Task QueueRetryAsync(Action<bool, string> check)
    {
        var requests = new List<string>();
        using var provider = new LyricsProvider(new StubHandler(async (req, _) =>
        {
            requests.Add(req.Method + " " + req.RequestUri);
            if (req.Method == HttpMethod.Post) return PlayLyric(0, 0);
            return Lrc("[ti:错误版本]\n" + Timeline);
        }));
        var got = await Resolve(provider, Input with { SongMid = Mid });
        check(got.Lyrics?.LineCount == 2 && got.Diagnostics?.Route == QqLyricRoute.PlayLyric
            && requests.Count == 2 && requests[0].StartsWith("GET https://c.y.qq.com/", StringComparison.Ordinal)
            && requests[1].StartsWith("POST https://u.y.qq.com/", StringComparison.Ordinal)
            && requests.All(r => !r.Contains("musicid=") && !r.Contains(Input.SongId.ToString()))
            && requests[0].Contains("songmid=" + Mid),
            "队列 MID 只走两条 QQ 歌词接口，不查详情或误用播放序号");
    }

    private static async Task RejectUnverifiedPlaybackIdAsync(Action<bool, string> check)
    {
        var queriedPlaybackId = false;
        var track = Input with { SongId = 101 };
        using var provider = new LyricsProvider(new StubHandler((req, _) =>
        {
            var uri = req.RequestUri!;
            if (uri.Host == "u.y.qq.com") return Task.FromResult("<unavailable>");
            if (uri.Host == "c.y.qq.com" && uri.AbsolutePath.Contains("fcg_query_lyric_new"))
                queriedPlaybackId = uri.Query.Contains("songmid=" + track.SongId)
                    || uri.Query.Contains("musicid=" + track.SongId);
            return Task.FromResult("{}");
        }));
        var got = await Resolve(provider, track);
        check(got.Lyrics is null && !queriedPlaybackId,
            "详情不可用时不把未核实的播放序号送入 QQ 歌词接口");
    }

    private static async Task LookupAsync(Action<bool, string> check)
    {
        foreach (var input in new[] { Input, Input with { SongId = 0, Album = "" } })
        {
            var requests = new List<string>();
            using var provider = new LyricsProvider(new StubHandler((req, _) =>
            {
                requests.Add(Uri.UnescapeDataString(req.RequestUri!.Query));
                return Task.FromResult(req.RequestUri.AbsolutePath switch
                {
                    "/cgi-bin/musicu.fcg" => Detail(101),
                    "/splcloud/fcgi-bin/smartbox_new.fcg" => Search(101),
                    _ => Lrc(Timeline)
                });
            }));
            var got = await Resolve(provider, input);
            check(got.Lyrics?.LineCount == 2 && requests.Count == 3 && requests[0].Contains(Base)
                && !requests[0].Contains("天堂彼岸") && requests[1].Contains("\"song_id\":101")
                && requests[2].Contains("songmid=" + Mid) && got.Diagnostics?.Route == QqLyricRoute.SearchMid,
                input.SongId > 0 ? "大播放 ID 按曲目查找，使用核实后的歌曲 MID" : "无 ID 无专辑也能由唯一同歌手同长度详情恢复");
            var enriched = provider.RequestQq(input with { SongMid = Mid, Album = Input.Album });
            check(ReferenceEquals(enriched.Lyrics, got.Lyrics) && requests.Count == 3,
                $"补齐相同 MID 后不重置歌词或重发请求，初始有播放 ID 为 {input.SongId > 0}");
        }
    }

    private static async Task AmbiguousAsync(Action<bool, string> check)
    {
        var lyrics = 0;
        using var provider = new LyricsProvider(new StubHandler((req, _) =>
        {
            var uri = req.RequestUri!;
            if (uri.AbsolutePath.Contains("smartbox")) return Task.FromResult(Search(101, 102));
            if (uri.Host == "u.y.qq.com") return Task.FromResult(uri.Query.Contains("101") ? Detail(101) : Detail(102, Other));
            if (uri.Host != "songsearch.kugou.com") Interlocked.Increment(ref lyrics);
            return Task.FromResult("{}");
        }));
        var got = await Resolve(provider, Input);
        check(got.Diagnostics is { Status: QqLyricStatus.Ambiguous, Candidates: 2 } && got.Lyrics is null
            && got.VerifiedSongId == 0 && lyrics == 0, "两个同分候选保持空白，不借其他平台决定版本");
    }

    private static async Task RetryApiAsync(Action<bool, string> check)
    {
        var posted = false;
        var usingMid = false;
        using var provider = new LyricsProvider(new StubHandler(async (req, token) =>
        {
            if (req.Method == HttpMethod.Post)
            {
                using var json = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(token));
                var args = json.RootElement.GetProperty(QqPlayLyricMethod).GetProperty("param");
                posted = args.GetProperty("songMid").GetString() == Mid && args.GetProperty("qrc").GetInt32() == 0
                    && req.Headers.Referrer?.Host == "y.qq.com" && req.RequestUri!.Host == "u.y.qq.com"
                    && req.Content.Headers.ContentType?.MediaType == "application/json";
                return PlayLyric(101, 0);
            }
            if (req.RequestUri!.Host == "u.y.qq.com") return Detail(101);
            usingMid = req.RequestUri.Query.Contains("songmid=" + Mid);
            return """{"code":0,"retcode":0,"subcode":1101,"lyric":"[00:00.00]无效"}""";
        }));
        var got = await Resolve(provider, Input with { SongId = 101 });
        check(posted && usingMid && got.Diagnostics is { Route: QqLyricRoute.PlayLyric, PrimaryFailure: QqLyricStatus.ServiceError }
            && got.LineAt(TimeSpan.FromSeconds(79), default).Text == "模拟行甲", "HTTP 成功但 subcode 异常时改用 QQ 备用文本接口");
    }

    private static string PlayLyric(int id, int crypt) => JsonSerializer.Serialize(new Dictionary<string, object>
    {
        ["code"] = 0,
        [QqPlayLyricMethod] = new
        {
            code = 0, data = new { songID = id, crypt, lyric = Convert.ToBase64String(Encoding.UTF8.GetBytes(Timeline)) }
        }
    });

    private static async Task RejectAsync(Action<bool, string> check)
    {
        foreach (var (label, invalid) in new[]
        {
            ("曲目 ID 冲突", PlayLyric(102, 0)), ("非明文", PlayLyric(101, 1)),
            ("JSON 损坏", "{"), ("Base64 损坏", PlayLyric(101, 0).Replace("WzAx", "!!!!"))
        })
        {
            using var provider = new LyricsProvider(new StubHandler((req, _) =>
            {
                if (req.Method == HttpMethod.Post) return Task.FromResult(invalid);
                if (req.RequestUri!.Host == "u.y.qq.com") return Task.FromResult(Detail(101));
                return Task.FromResult(req.RequestUri.Query.Contains("musicid=101")
                    ? Lrc("[00:01.00]数字途径") : Lrc("[ti:错误版本]\n" + Timeline));
            }));
            var got = await Resolve(provider, Input with { SongId = 101 });
            check(got.Diagnostics is { Route: QqLyricRoute.VerifiedId, PrimaryFailure: QqLyricStatus.HeaderConflict }
                && got.LineAt(TimeSpan.FromSeconds(79), default).Text == "数字途径",
                $"拒绝冲突歌词头及{label}的备用响应，使用已核实数字 ID");
        }
        using var empty = new LyricsProvider(new StubHandler((req, _) => Task.FromResult(req.RequestUri!.Host switch
        {
            "u.y.qq.com" => Detail(101, ""),
            "c.y.qq.com" => Lrc("[00:00.00]暂无歌词"),
            _ => "{}",
        })));
        var miss = await Resolve(empty, Input with { SongId = 101 });
        check(miss.Lyrics is null && miss.Diagnostics?.Status == QqLyricStatus.NoTimeline,
            "没有有效时间行时保留重试资格，不标记为纯音乐");
    }

    private static async Task SwitchAsync(Action<bool, string> check)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var kgStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var kgCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var provider = new LyricsProvider(new StubHandler(async (req, token) =>
        {
            var uri = req.RequestUri!;
            if (uri.Host is "u.y.qq.com" or "lyrics.kugou.com")
            {
                var qq = uri.Host == "u.y.qq.com";
                (qq ? started : kgStarted).TrySetResult();
                using var registration = token.Register(() => (qq ? cancelled : kgCancelled).TrySetResult());
                await Task.Delay(Timeout.Infinite, token);
            }
            if (uri.AbsolutePath.EndsWith("/detail"))
                return JsonSerializer.Serialize(new { songs = new[] { new { id = "101", name = Base,
                    duration = 320000, artists = new[] { new { name = Singer } } } } });
            return """{"lrc":{"lyric":"[00:00.00]网易云模拟"}}""";
        }));
        provider.SelectSource("QQMusic.exe");
        provider.RequestQq(Input with { SongId = 101 });
        await started.Task.WaitAsync(deadline.Token);
        provider.SelectSource("cloudmusic.exe");
        await cancelled.Task.WaitAsync(deadline.Token);
        provider.RequestBySongId("101", Base, Singer);
        while (!provider.TryGetDuration(Base, Singer, out _, "101")) await Task.Delay(15, deadline.Token);
        check(provider.GetCurrentLineState(Base, Singer, default, default, "101").Text == "网易云模拟",
            "QQ 请求中切到网易云立即取消，后者同数字 ID 正常加载");
        provider.SelectSource("KuGou.exe");
        provider.Request(Base, Singer, TimeSpan.FromSeconds(320), preferKugou: true);
        await kgStarted.Task.WaitAsync(deadline.Token);
        provider.SelectSource("QQMusic.exe");
        await kgCancelled.Task.WaitAsync(deadline.Token);
        check(provider.GetCurrentLine(Base, Singer, default).Length == 0
            && provider.GetCurrentLineState(Base, Singer, default, default, "101").Text == "网易云模拟",
            "从酷狗切回 QQ 取消在途查询，保留网易云已验证缓存");
    }

    private static async Task LateIdentityAsync(Action<bool, string> check)
    {
        var n = 0;
        using var provider = new LyricsProvider(new StubHandler((req, _) =>
        {
            Interlocked.Increment(ref n);
            return Task.FromResult(req.RequestUri!.Host == "u.y.qq.com" ? Detail(101) : Lrc(Timeline));
        }));
        var partial = Input with { SongId = 0, Artist = "" };
        var got = await Resolve(provider, partial);
        check(got.Diagnostics?.Status == QqLyricStatus.MissingIdentity && n == 0, "信息不足时不发起盲搜");
        var restored = await Resolve(provider, Input with { SongMid = Mid });
        check(restored.Lyrics?.LineCount == 2 && restored.Diagnostics?.Attempt == 1 && n == 1,
            "迟到的 QQ 元数据触发即时解析，无需等失败退避结束");
        var instrumental = await Resolve(provider, partial with { Title = "测试（伴奏）" });
        check(instrumental.Diagnostics?.Status == QqLyricStatus.Instrumental && instrumental.Lyrics?.LineCount == 0 && n == 1,
            "明确伴奏不查找其他版本歌词");
    }

    private static async Task CrossPlatformAsync(Action<bool, string> check)
    {
        using var provider = new LyricsProvider(new StubHandler((req, _) =>
        {
            var uri = req.RequestUri!;
            return Task.FromResult(uri.Host switch
            {
                "u.y.qq.com" => Detail(101, ""),
                "c.y.qq.com" => Lrc($"[ti:{Base} (Live)]\n" + Timeline),
                "lyrics.kugou.com" when uri.AbsolutePath == "/search" => JsonSerializer.Serialize(new { candidates = new[]
                    { new { id = "9", song = Base, singer = Singer, score = 100, accesskey = "test", duration = 320000 } } }),
                "lyrics.kugou.com" => JsonSerializer.Serialize(new { content = Convert.ToBase64String(
                    Encoding.UTF8.GetBytes($"[ar:{Singer} / 另一人]\n" + Timeline)) }),
                "music.163.com" when uri.AbsolutePath.Contains("lyric") =>
                    """{"lrc":{"lyric":"[00:00.00]精确匹配"}}""",
                "music.163.com" => JsonSerializer.Serialize(new { result = new { songs = new[]
                    { new { id = 8, name = Base, dt = 320000, ar = new[] { new { name = Singer } } } } } }),
                _ => "{}"
            });
        }));
        var got = await Resolve(provider, Input with { SongId = 101 });
        check(got.LyricOrigin == MediaOrigin.NetEase && got.LineAt(default, default).Text == "精确匹配"
            && got.Diagnostics is { Route: QqLyricRoute.NetEase, PrimaryFailure: QqLyricStatus.HeaderConflict },
            "QQ 补偿拒绝 Live 和多出合唱歌手的歌词，严格匹配核实后的原名");
    }

    private static async Task NativeKugouAsync(Action<bool, string> check)
    {
        const string hash = "1234567890abcdef1234567890abcdef";
        var usedHash = false;
        var requests = 0;
        using var provider = new LyricsProvider(new StubHandler((req, _) =>
        {
            Interlocked.Increment(ref requests);
            var uri = req.RequestUri!;
            if (uri.Host != "lyrics.kugou.com") return Task.FromResult("{}");
            if (uri.AbsolutePath == "/search")
            {
                usedHash = uri.Query.Contains("hash=" + hash);
                return Task.FromResult(JsonSerializer.Serialize(new { candidates = new[] {
                    new { id = "22", accesskey = "test", song = Base, singer = Singer, score = 90, duration = 320000 }
                } }));
            }
            return Task.FromResult(JsonSerializer.Serialize(new
                { content = Convert.ToBase64String(Encoding.UTF8.GetBytes(Timeline)) }));
        }));
        provider.SelectSource("KuGou.exe");
        provider.Request(Base, Singer, TimeSpan.FromSeconds(320), preferKugou: true, kugouFileHash: hash);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var position = TimeSpan.FromSeconds(79);
        while (provider.GetCurrentLine(Base, Singer, position) == "") await Task.Delay(20, deadline.Token);
        check(usedHash && requests == 2 && provider.GetCurrentLine(Base, Singer, position) == "模拟行甲",
            "酷狗原生流程仍按文件哈希优先匹配，只有酷狗请求");
        provider.SelectSource("QQMusic.exe");
        var noData = await Resolve(provider, Input with { Title = Base, SongId = 0, Seconds = 0 });
        check(noData.Lyrics is null && noData.LineAt(position, default).Text == "" && requests == 2,
            "QQ 不能借用同名酷狗缓存，在信息不足时保留空结果");
    }

    private static async Task RetryAsync(Action<bool, string> check)
    {
        var rounds = 0;
        using var provider = new LyricsProvider(new StubHandler((req, _) =>
        {
            if (req.RequestUri!.Host == "u.y.qq.com") return Task.FromResult(Detail(101, ""));
            if (req.RequestUri.Host == "c.y.qq.com")
                return Task.FromResult(Interlocked.Increment(ref rounds) == 1 ? Lrc("空白测试") : Lrc(Timeline));
            return Task.FromResult("{}");
        }));
        var input = Input with { SongId = 101 };
        var miss = await Resolve(provider, input);
        for (var i = 0; i < 50; i++) provider.RequestQq(input);
        check(miss.Diagnostics?.Status == QqLyricStatus.NoTimeline && rounds == 1, "频繁刷新不会绕过失败冷却");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        QqResult result;
        do
        {
            await Task.Delay(50, timeout.Token);
            result = provider.RequestQq(input);
        } while (result.Lyrics == null);
        check(rounds == 2 && result.Diagnostics is { Attempt: 2, Status: QqLyricStatus.Ready },
            "首次暂缺时间行，五秒退避后恢复当前歌曲");
    }

    private static async Task RecoverConflictAsync(Action<bool, string> check)
    {
        var gotWrongId = false;
        using var provider = new LyricsProvider(new StubHandler((req, _) =>
        {
            var uri = req.RequestUri!;
            if (uri.Host == "u.y.qq.com") return Task.FromResult(uri.Query.Contains("202")
                ? Detail(202, Other, Base + " (Live)") : Detail(101));
            if (uri.AbsolutePath.Contains("smartbox")) return Task.FromResult(Search(101));
            if (!uri.Query.Contains("songmid=" + Mid)) gotWrongId = true;
            return Task.FromResult(Lrc(Timeline));
        }));
        var found = await Resolve(provider, Input with { SongId = 202 });
        check(!gotWrongId && found.VerifiedSongId == 101 && found.SongMid == Mid
            && found.Diagnostics is { Route: QqLyricRoute.SearchMid, PrimaryFailure: QqLyricStatus.IdentityConflict },
            "旧播放 ID 对应现场版时，按当前元数据恢复到正确歌曲 MID");
    }

    private static async Task MidSuggestionAsync(Action<bool, string> check)
    {
        var byMid = false;
        using var provider = new LyricsProvider(new StubHandler((req, _) =>
        {
            var uri = req.RequestUri!;
            if (uri.AbsolutePath.Contains("smartbox"))
                return Task.FromResult(JsonSerializer.Serialize(new { data = new { song = new { itemlist = new object[] {
                    new { name = Base, singer = Singer, id = Input.SongId, mid = Mid },
                    new { name = Base, singer = Singer, mid = Mid }
                } } } }));
            if (uri.Host == "u.y.qq.com")
            {
                byMid = Uri.UnescapeDataString(uri.Query).Contains($"\"song_mid\":\"{Mid}\"");
                return Task.FromResult(Detail(101));
            }
            return Task.FromResult(Lrc(Timeline));
        }));
        var resolved = await Resolve(provider, Input);
        check(byMid && resolved.VerifiedSongId == 101 && resolved.Lyrics?.LineCount == 2
            && resolved.Diagnostics is { Candidates: 1, Route: QqLyricRoute.SearchMid },
            "搜索建议给出播放 ID 或缺少数字 ID 时按 MID 去重并核实详情");
    }

    private static async Task PreviewAndAliasAsync(Action<bool, string> check)
    {
        // 1. Controlled 30s / 60s VIP preview duration guard
        check(QqTrackMatcher.IsPreviewDuration(60, 266) && QqTrackMatcher.IsPreviewDuration(30, 89)
            && !QqTrackMatcher.IsPreviewDuration(320, 300) && !QqTrackMatcher.IsPreviewDuration(30, 35)
            && !QqTrackMatcher.IsPreviewDuration(45, 200),
            "QQ 仅对 30 秒和 60 秒 VIP 试听片段放宽时长核对");

        var previewInput = new QqTrack(8_837_195_821, "曲目甲", "歌手甲", "专辑甲", 60);
        var previewRow = previewInput with { Seconds = 266, SongMid = Mid };
        check(QqTrackIdentityResolver.MatchesQueue(previewInput, previewRow)
            && !QqTrackIdentityResolver.MatchesQueue(previewInput, previewRow with { Album = "专辑乙" })
            && !QqTrackIdentityResolver.MatchesQueue(previewInput, previewRow with { Artist = "翻唱者" }),
            "QQ 试听时长可命中本地精确曲目，专辑或歌手冲突仍拒绝");

        using (var provider = new LyricsProvider(new StubHandler((req, _) =>
        {
            var uri = req.RequestUri!;
            if (uri.AbsolutePath.Contains("smartbox"))
                return Task.FromResult(JsonSerializer.Serialize(new { data = new { song = new { itemlist = new[] {
                    new { id = 201, mid = Mid, name = "曲目甲", singer = "歌手甲" }
                } } } }));
            if (uri.Host == "u.y.qq.com")
                return Task.FromResult(JsonSerializer.Serialize(new { code = 0, req_1 = new { code = 0, data = new { track_info = new {
                    id = 201, mid = Mid, title = "曲目甲", interval = 266,
                    singer = new[] { new { name = "歌手甲", title = "歌手甲" } },
                    album = new { name = "专辑甲", mid = "00ALBUMabc0001" }
                } } } }));
            return Task.FromResult(Lrc("[ti:曲目甲]\n[ar:歌手甲]\n[00:37.87]试听歌词行"));
        })))
        {
            var got = await Resolve(provider, previewInput);
            check(got.Lyrics?.LineCount == 1 && got.SongMid == Mid
                && got.LineAt(TimeSpan.FromSeconds(38), TimeSpan.FromSeconds(60)).Text == "试听歌词行",
                "QQ 60 秒 VIP 试听曲目可通过搜索核验并对齐时间轴");
        }

        // 2. Parenthetical artist alias matching without relaxing multi-artist cardinality
        const string aliasedArtist = "作曲家甲 (かな)/乐队乙";
        const string bareArtist = "作曲家甲/乐队乙";
        check(QqTrackMatcher.SameArtists(aliasedArtist, bareArtist)
            && !QqTrackMatcher.SameArtists(aliasedArtist, "作曲家甲")
            && !QqTrackMatcher.SameArtists("歌手甲", "歌手甲 (feat. 歌手乙)")
            && !TrackMatching.SameArtists(aliasedArtist, bareArtist),
            "QQ 歌手括号注音可受控匹配且不破坏公用比较器或合唱边界");

        var aliasTrack = new QqTrack(8_923_694_930, "Theme - Horizon", aliasedArtist, "Theme - Single", 352);
        using (var provider = new LyricsProvider(new StubHandler((req, _) =>
        {
            var uri = req.RequestUri!;
            if (uri.AbsolutePath.Contains("smartbox"))
                return Task.FromResult(JsonSerializer.Serialize(new { data = new { song = new { itemlist = new[] {
                    new { id = 301, mid = Mid, name = "Theme - Horizon", singer = bareArtist }
                } } } }));
            if (uri.Host == "u.y.qq.com")
                return Task.FromResult(JsonSerializer.Serialize(new { code = 0, req_1 = new { code = 0, data = new { track_info = new {
                    id = 301, mid = Mid, title = "Theme - Horizon", interval = 352,
                    singer = new[] { new { name = "作曲家甲", title = "作曲家甲 (かな)" }, new { name = "乐队乙", title = "乐队乙" } },
                    album = new { name = "Theme - Single", mid = "00ALBUMabc0002" }
                } } } }));
            return Task.FromResult(Lrc($"[ti:Theme - Horizon]\n[ar:{aliasedArtist}]\n{Timeline}"));
        })))
        {
            var got = await Resolve(provider, aliasTrack);
            check(got.Lyrics?.LineCount == 2 && got.SongMid == Mid && got.Diagnostics?.Route == QqLyricRoute.SearchMid,
                "QQ 含括号注音的日韩或外文歌手在搜索与详情核验中正常匹配");
        }

        // 3. (Explicit) advisory tag + accented title fallback via lead artist smartbox
        check(QqTrackMatcher.SearchTitle("Pulse Wave (Explicit)") == "Pulse Wave"
            && QqTrackMatcher.Title("Pulse Wave (Explicit)", "Pulse Wave", true)
            && !QqTrackMatcher.Title("Pulse Wave (Explicit)", "Pulse Wave", false),
            "QQ 受控剥离 Explicit 分级标记且仍需佐证");

        var explicitPreview = new QqTrack(9_191_484_750, "NO BATIDÃO (Explicit)", "ArtistX/ArtistY", "NO BATIDÃO (Explicit)", 30);
        var smartboxQueries = new List<string>();
        using (var provider = new LyricsProvider(new StubHandler((req, _) =>
        {
            var uri = req.RequestUri!;
            if (uri.AbsolutePath.Contains("smartbox"))
            {
                var q = Uri.UnescapeDataString(uri.Query);
                smartboxQueries.Add(q);
                if (q.Contains("key=ArtistX&", StringComparison.Ordinal))
                    return Task.FromResult(JsonSerializer.Serialize(new { data = new { song = new { itemlist = new[] {
                        new { id = 401, mid = Mid, name = "NO BATIDÃO", singer = "ArtistX/ArtistY" }
                    } } } }));
                return Task.FromResult("""{"code":0,"data":{"song":{"itemlist":[]}}}""");
            }
            if (uri.Host == "u.y.qq.com")
                return Task.FromResult(JsonSerializer.Serialize(new { code = 0, req_1 = new { code = 0, data = new { track_info = new {
                    id = 401, mid = Mid, title = "NO BATIDÃO (Explicit)", name = "NO BATIDÃO", interval = 89,
                    singer = new[] { new { name = "ArtistX", title = "ArtistX" }, new { name = "ArtistY", title = "ArtistY" } },
                    album = new { name = "NO BATIDÃO (Explicit)", mid = "00ALBUMabc0003" }
                } } } }));
            return Task.FromResult(Lrc("[ti:NO BATIDÃO (Explicit)]\n[ar:ArtistX]\n[00:04.14]试听首句"));
        })))
        {
            var got = await Resolve(provider, explicitPreview);
            check(smartboxQueries.Count == 2 && got.Lyrics?.LineCount == 1 && got.SongMid == Mid
                && got.LineAt(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30)).Text == "试听首句",
                "QQ 重音标题搜索为空时回退主歌手搜索并核验 30 秒 Explicit 试听曲目");
        }
    }

    private static void LocalIdentityIndexCases(Action<bool, string> check)
    {
        var previewInput = new QqTrack(8_837_195_821, "曲目甲", "歌手甲", "专辑甲", 60);
        var fullRow = previewInput with { Seconds = 266, SongMid = Mid };
        var resolved = QqMusicQueueReader.ResolveMatchedIdentity([fullRow], previewInput);
        check(resolved.SongMid == Mid && resolved.Seconds == 266,
            "本地 SongInfo 身份索引命中试听曲目后补齐歌曲 MID 与完整时长");

        var conflicted = QqMusicQueueReader.ResolveMatchedIdentity([fullRow, fullRow with { SongMid = Other }], previewInput);
        check(conflicted.SongMid == "", "同一播放 ID 存在冲突 MID 时保持空白不猜测");

        var aliasedInput = new QqTrack(8_923_694_930, "Theme - Horizon", "作曲家甲 (かな)/乐队乙", "Theme - Single", 352);
        var bareRow = aliasedInput with { Artist = "作曲家甲/乐队乙", SongMid = Mid };
        var resolvedAlias = QqMusicQueueReader.ResolveMatchedIdentity([bareRow], aliasedInput);
        check(resolvedAlias.SongMid == Mid, "本地 SongInfo 身份索引兼容歌手括号注音");

        // 4. 32-bit SMTC EndTime/Position wraparound (> 07:09.5 = 429.497 s)
        check(MediaTimeline.IsWrappedDuration32(63, 492) && MediaTimeline.IsWrappedDuration32(62, 492)
            && MediaTimeline.IsWrappedDuration32(0, 430) && MediaTimeline.IsWrappedDuration32(41, 900)
            && !MediaTimeline.IsWrappedDuration32(300, 320) && !MediaTimeline.IsWrappedDuration32(63, 450)
            && !MediaTimeline.IsWrappedDuration32(30, 492),
            "QQ 32 位 100ns 时长回绕判定仅匹配 429.5 秒以上整倍回绕");

        var wrappedEnd = TimeSpan.FromTicks(629_282_704); // 492.425 s mod 2^32 ticks = 62.928 s
        var posMid = TimeSpan.FromSeconds(332.794);
        var unwrapByPos = MediaTimeline.UnwrapDuration32(wrappedEnd, posMid, TimeSpan.Zero);
        var unwrapByKnown = MediaTimeline.UnwrapDuration32(wrappedEnd, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(492));
        var vipPreviewKept = MediaTimeline.UnwrapDuration32(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(38), TimeSpan.FromSeconds(266));
        var ambiguousPreviewKept = MediaTimeline.UnwrapDuration32(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(490));
        var ambiguousPreviewUnwrapped = MediaTimeline.UnwrapDuration32(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(70), TimeSpan.FromSeconds(490));
        var doubleWrap = MediaTimeline.UnwrapDuration32(TimeSpan.FromSeconds(41.0065), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(900));
        check(Math.Abs(unwrapByPos.TotalSeconds - 492.425) < 0.01
            && Math.Abs(unwrapByKnown.TotalSeconds - 492.425) < 0.01
            && vipPreviewKept == TimeSpan.FromSeconds(60)
            && ambiguousPreviewKept == TimeSpan.FromSeconds(60)
            && Math.Abs(ambiguousPreviewUnwrapped.TotalSeconds - 489.497) < 0.1
            && Math.Abs(doubleWrap.TotalSeconds - 900.0) < 0.05,
            "QQ 32 位回绕时长可按位置或曲库还原，且不影响 VIP 试听长度");

        var fullDur = TimeSpan.FromSeconds(492.425);
        var unwrappedPos = MediaTimeline.UnwrapPosition32(TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(430.0), fullDur);
        var realSeekToZero = MediaTimeline.UnwrapPosition32(TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(450.0), fullDur);
        var native64Pos = MediaTimeline.UnwrapPosition32(TimeSpan.FromSeconds(450.0), TimeSpan.FromSeconds(450.0), fullDur);
        check(Math.Abs(unwrappedPos.TotalSeconds - 429.997) < 0.02
            && realSeekToZero == TimeSpan.FromSeconds(0.5)
            && native64Pos == TimeSpan.FromSeconds(450.0),
            "QQ 超过 7 分 09 秒后可连续还原回绕进度，同时不误判真实回拖到开头");

        var longWrappedInput = new QqTrack(8_845_767_048, "长曲目甲", "作曲家甲 (かな)", "长专辑甲", 63);
        var longFullRow = longWrappedInput with { Seconds = 492, SongMid = Mid };
        var resolvedLong = QqMusicQueueReader.ResolveMatchedIdentity([longFullRow], longWrappedInput);
        check(QqTrackIdentityResolver.MatchesQueue(longWrappedInput, longFullRow)
            && resolvedLong.SongMid == Mid && resolvedLong.Seconds == 492
            && QqTrackMatcher.CandidateScore(longWrappedInput, "长曲目甲", "作曲家甲", "长专辑甲", 492) >= 86,
            "QQ 超过 7 分 09 秒回绕为 63 秒时仍可匹配本地曲库与线上详情并补齐完整时长");
    }
}
