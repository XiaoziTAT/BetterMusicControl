using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using BetterMusicControl.Core;
using BetterMusicControl.Services;
using static BetterMusicControl.Services.LyricsProvider;

// dotnet run --project tests/BetterMusicControl.MediaTests -c Release [-- --live]
if (args.Contains("--package-only") && Array.IndexOf(args, "--package") is var zipIndex && zipIndex >= 0)
{
    PackageChecks.Verify(args[zipIndex + 1], Check, args.Contains("--smoke"));
    return;
}

var solo = "ChiliChill乐团";
var duet = "ChiliChill乐团 / 洛天依Official";
var title = "我的悲伤是水做的";
var soloAlbum = "每到夜里我就很饿";
var tracks = new PlaylistItem[]
{
    new("1439814454", title, duet) { AlbumName = title, DurationMs = 225817, CoverUrl = "blue" },
    new("1909424934", title, solo) { AlbumName = soloAlbum, DurationMs = 226994, CoverUrl = "red" },
};
Check(TrackMatching.DisplayArtist(solo, duet, duet) == solo, "歌手栏保留客户端的独唱署名");
Check(TrackMatching.DisplayArtist(duet, solo, solo) == duet, "客户端的合唱名单也完整保留");
Check(TrackMatching.DisplayArtist(" ", solo, duet) == solo, "歌手空白时优先使用已核对的曲目信息");
Check(TrackMatching.DisplayArtist(null, null, solo) == solo, "专辑歌手兜底");
Check(NetEaseQueueReader.FindCurrentIndex(tracks, title, solo) == 1, "网易云队列独唱优先于包含该歌手的合唱");
Check(NetEaseQueueReader.FindCurrentIndex(tracks, title, "ChiliChill乐团、洛天依Official") == 0, "网易云合唱分隔符兼容");
PlaylistItem? Resolve(string id = "", string album = "", int ms = 0) =>
    NetEaseQueueReader.ResolveRecording(tracks, title, solo, album, ms, id);
Check(Resolve(tracks[0].Id)?.CoverUrl == "blue" && Resolve(tracks[1].Id)?.CoverUrl == "red"
    && Resolve(tracks[0].Id)?.Artist == duet, "相同 SMTC 标题和首位歌手，按播放 ID 往返切换合唱与作者版");
Check(Resolve(album: title) == tracks[0] && Resolve(album: soloAlbum) == tracks[1], "缺少播放 ID 时按专辑定位版本");
Check(Resolve(ms: 226000) == tracks[0] && Resolve(ms: 227000) == tracks[1], "缺少专辑时按相近时长区分版本");
Check(Resolve() == null && Resolve("123456") == null, "无法消歧或播放 ID 尚未写入时不猜测版本");
Check(TrackMatching.DisplayArtist(solo, duet, solo, true) == duet && TrackMatching.DisplayArtist(solo, solo, duet, true) == solo,
    "只用已核对版本补齐演唱名单，专辑署名不覆盖独唱");
Check(TrackMatching.DisplayArtist(solo, "ChiliChill乐团翻唱 / 洛天依", duet, true) == solo
    && TrackMatching.DisplayArtist("甲、乙", "甲 / 乙 / 丙", null, true) == "甲 / 乙 / 丙",
    "校验完整歌手名，支持三人及以上合唱");
Check(NativePlaylistCoverCache.IsAllowedCoverUri("https://p3.music.126.net/a.jpg")
    && NativePlaylistCoverCache.IsAllowedCoverUri("https://imge.kugou.com/stdmusic/400/a.jpg")
    && NativePlaylistCoverCache.IsAllowedCoverUri("https://y.gtimg.cn/music/photo/a.jpg")
    && NativePlaylistCoverCache.IsAllowedCoverUri("https://qpic.y.qq.com/music/a.jpg")
    && NativePlaylistCoverCache.IsAllowedCoverUri("https://imgcache.qq.com/music/a.jpg"),
    "只允许网易云、酷狗和 QQ 音乐的封面 CDN");
Check(!NativePlaylistCoverCache.IsAllowedCoverUri("http://127.0.0.1/private.jpg")
    && !NativePlaylistCoverCache.IsAllowedCoverUri("http://localhost/private.jpg")
    && !NativePlaylistCoverCache.IsAllowedCoverUri("https://music.126.net.example.org/a.jpg")
    && !NativePlaylistCoverCache.IsAllowedCoverUri("https://user@imge.kugou.com/a.jpg")
    && !NativePlaylistCoverCache.IsAllowedCoverUri("https://y.gtimg.cn:8443/a.jpg"),
    "拒绝本地地址、伪造域名、userinfo 和非标准端口的封面请求");
var redirectRequests = 0;
using (var client = new HttpClient(new StubResponseHandler((request, _) =>
{
    Interlocked.Increment(ref redirectRequests);
    var response = new HttpResponseMessage(HttpStatusCode.Redirect);
    response.Headers.Location = new Uri("http://127.0.0.1/private.jpg");
    return Task.FromResult(response);
})))
using (var response = await NativePlaylistCoverCache.SendWithAllowedRedirectsAsync(
    client,
    new Uri("https://imge.kugou.com/stdmusic/400/a.jpg"),
    CancellationToken.None))
{
    Check(response is null && redirectRequests == 1, "封面 CDN 跳转到本地地址时不跟随");
}

using (var dispatcher = new WinRtDispatcher())
{
    var dispatcherStarted = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var operation = dispatcher.InvokeAsync(async () =>
    {
        var beforeAwait = Environment.CurrentManagedThreadId;
        dispatcherStarted.TrySetResult(beforeAwait);
        await release.Task;
        return (beforeAwait, Environment.CurrentManagedThreadId);
    });
    var ownerThread = await dispatcherStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
    var shutdownStartThread = 0;
    var shutdownResumeThread = 0;
    var shutdown = dispatcher.ShutdownAsync(async () =>
    {
        shutdownStartThread = Environment.CurrentManagedThreadId;
        await Task.Yield();
        shutdownResumeThread = Environment.CurrentManagedThreadId;
    });
    var rejected = dispatcher.InvokeAsync(static () => Task.CompletedTask);
    release.TrySetResult();
    var operationThreads = await operation.WaitAsync(TimeSpan.FromSeconds(3));
    await shutdown.WaitAsync(TimeSpan.FromSeconds(3));
    var rejectedAsDisposed = false;
    try
    {
        await rejected;
    }
    catch (ObjectDisposedException)
    {
        rejectedAsDisposed = true;
    }

    Check(operationThreads.beforeAwait == ownerThread && operationThreads.CurrentManagedThreadId == ownerThread
        && shutdownStartThread == ownerThread && shutdownResumeThread == ownerThread && rejectedAsDisposed,
        "WinRT 调度器关闭时排空异步任务并保持线程归属");
}

using (var doc = JsonDocument.Parse("""
    {"ar":[{"name":"甲"},{"name":"乙"}],"al":{"name":"A","picUrl":"http://p3.music.126.net/abc/x.jpg"},"dt":225817}
    """))
{
    var item = NetEaseQueueReader.ReadTrack(doc.RootElement, "12", "T");
    Check(item.Artist == "甲 / 乙" && item.AlbumName == "A" && item.DurationMs == 225817
        && item.CoverUrl == "https://p3.music.126.net/abc/x.jpg?param=500y500", "网易云简写字段、多人署名和 HTTPS 专辑图");
}
using (var doc = JsonDocument.Parse("""{"album":{"picUrl":"https://p3.music.126.net.example.org/a.jpg"}}"""))
    Check(NetEaseQueueReader.ReadTrack(doc.RootElement, "12", "T").CoverUrl == "", "忽略非网易云的队列封面地址");

using (var provider = new LyricsProvider(new StubHandler((req, _) =>
{
    var item = req.RequestUri!.Query.Contains(tracks[0].Id) ? tracks[0] : tracks[1];
    var response = req.RequestUri.AbsolutePath.EndsWith("/detail")
        ? JsonSerializer.Serialize(new { songs = new[] { new { id = item.Id, name = title, duration = item.DurationMs,
            artists = item.Artist.Split(" / ").Select(name => new { name }), album = new { name = item.AlbumName } } } })
        : JsonSerializer.Serialize(new { lrc = new { lyric = "[00:00.00]" + item.CoverUrl } });
    return Task.FromResult(response);
})))
{
    foreach (var item in tracks) provider.RequestBySongId(item.Id, title, solo);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    foreach (var item in tracks.Reverse())
    {
        while (!provider.TryGetDuration(title, solo, out _, item.Id)) await Task.Delay(30, deadline.Token);
        Check(provider.GetCurrentLineState(title, solo, default, default, item.Id).Text == item.CoverUrl
            && provider.GetNetEaseDetail(item.Id)?.Artist == item.Artist
            && provider.TryGetDuration(title, solo, out var duration, item.Id) && duration.TotalMilliseconds == item.DurationMs,
            $"网易云同名曲目隔离歌词、歌手和时长 {item.Id}");
    }
    Check(provider.GetCurrentLine(title, solo, default) == "", "通用搜索不复用其他版本的 ID 歌词");
}

var qqDuet = new QqTrack(333975089, title, solo, title, 225);
var qqSolo = new QqTrack(338493440, title, solo, soloAlbum, 226);
var qqArtists = solo + " / 洛天依";
using (var provider = new LyricsProvider(new StubHandler((req, _) => Task.FromResult(req.RequestUri!.AbsolutePath switch
{
    "/splcloud/fcgi-bin/smartbox_new.fcg" => JsonSerializer.Serialize(new { data = new { song = new { itemlist = new[] {
        new { id = qqSolo.SongId, name = title, singer = solo }, new { id = qqDuet.SongId, name = title, singer = qqArtists } } } } }),
    "/cgi-bin/musicu.fcg" => req.RequestUri.Query.Contains(qqDuet.SongId.ToString())
        ? Detail(qqDuet with { Artist = qqArtists }) : Detail(qqSolo),
    _ => Lrc("[00:00.00]测试"),
}))))
{
    foreach (var track in new[] { qqDuet, qqSolo, qqDuet with { SongId = 0 }, qqSolo with { SongId = 0 } })
    {
        var got = await WaitFor(provider, track, r => r.Lyrics != null);
        Check(TrackMatching.DisplayArtist(solo, got.Artist, null, true) == (track.Album == title ? qqArtists : solo),
            $"QQ 同名版本署名 {track.SongId} / {track.Album}");
    }
}
var qq = new QqTrack(759483972, "偏流行", "张靓颖", "集简", 311);
var cover = new QqTrack(753874138, "抓住我", "张靓颖", "集简", 287);
var candidates = """
    {"result":{"songs":[
      {"id":1,"name":"偏流行","dt":311000,"ar":[{"name":"张靓颖翻唱团"}]},
      {"id":2,"name":"偏流行 (Live)","dt":311000,"ar":[{"name":"张靓颖"}]},
      {"id":3,"name":"偏流行","dt":266000,"ar":[{"name":"张靓颖"}]},
      {"id":4,"name":"偏流行","dt":311000,"ar":[{"name":"张靓颖"}]},
      {"id":5,"name":"偏流行","dt":311000,"ar":[{"name":"张靓颖"},{"name":"某人"}]}
    ]}}
    """;
Check(PickSongs(candidates, qq.Title, qq.Artist, qq.DurationMs, strict: true).Select(c => c.Id).SequenceEqual([4L]),
    "拒绝歌手子串、现场版、时长错误和合唱版本");
var calls = 0;
using (var provider = new LyricsProvider(new StubHandler((req, _) =>
{
    Interlocked.Increment(ref calls);
    return Task.FromResult(req.Headers.Referrer?.Host != "y.qq.com" ? "{}" : req.RequestUri!.Host switch
    {
        "u.y.qq.com" => Detail(qq),
        "c.y.qq.com" => Lrc("[ti:偏流行]\n[ar:张靓颖]\n[00:01.00]一 &amp; 二\n[00:03.50]三"),
        _ => "{}",
    });
})))
{
    var got = await WaitFor(provider, qq, r => r.Lyrics != null);
    Check(got.CoverUrl == "https://y.gtimg.cn/music/photo_new/T002R500x500M000001AFhMD208BNk.jpg", "QQ 专辑 MID 生成封面地址");
    var line = got.LineAt(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(311));
    Check(line.Text == "一 & 二" && line.NextText == "三" && line.NextStartTime.TotalSeconds == 3.5, "QQ 歌词解码、时间轴与下一句");
    Check(provider.RequestQq(qq) == got && calls == 2, "同曲多次刷新合并请求");
    Check(provider.RequestQq(qq with { Seconds = 310 }) == got, "时长波动一秒时保留当前歌词");
    Check(provider.RequestQq(qq with { SongId = 888 }) == QqResult.Empty, "同名不同 ID 不沿用旧的封面和歌词");
}

var delayed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
using (var provider = new LyricsProvider(new StubHandler(async (req, token) =>
{
    if (Uri.UnescapeDataString(req.RequestUri!.Query).Contains(qq.SongId.ToString()))
    {
        using var registration = token.Register(() => cancelled.TrySetResult());
        started.TrySetResult();
        return await delayed.Task;
    }
    return req.RequestUri.Host == "u.y.qq.com" ? Detail(cover) : Lrc("[00:01.20]新歌");
})))
{
    provider.RequestQq(qq);
    await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
    provider.RequestQq(cover);
    delayed.SetResult(Detail(qq));
    await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
    var got = await WaitFor(provider, cover, r => r.Lyrics != null);
    Check(got.DurationMs == 287000 && got.LineAt(TimeSpan.FromSeconds(2), default).Text == "新歌", "切歌取消慢请求并丢弃迟到的响应");
}

// The first A ignores cancellation and delivers its old payload after B → A. The shared HTTP gate serializes the replies.
var firstAStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var firstAReleased = new TaskCompletionSource();
var oldACancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var firstAReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var aRequests = 0;
using (var provider = new LyricsProvider(new StubHandler(async (req, token) =>
{
    var uri = req.RequestUri!;
    if (uri.Host == "u.y.qq.com")
        return Detail(Uri.UnescapeDataString(uri.Query).Contains(cover.SongId.ToString()) ? cover : qq);
    if (uri.Host != "c.y.qq.com") return "{}";
    if (uri.Query.Contains(cover.SongId.ToString())) return Lrc("[00:00.00]B");
    if (Interlocked.Increment(ref aRequests) != 1) return Lrc("[00:00.00]A2");
    using var registration = token.Register(() => oldACancelled.TrySetResult());
    firstAStarted.TrySetResult();
    await firstAReleased.Task;
    firstAReturned.TrySetResult();
    return Lrc("[00:00.00]A1");
})))
{
    provider.RequestQq(qq);
    await firstAStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
    var b = provider.RequestQq(cover);
    await oldACancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    var secondA = provider.RequestQq(qq);
    firstAReleased.SetResult();
    await firstAReturned.Task.WaitAsync(TimeSpan.FromSeconds(5));
    var a = await WaitFor(provider, qq, r => r.Lyrics != null);
    Check(b == QqResult.Empty && secondA == QqResult.Empty
        && a.VerifiedSongId == qq.SongId && a.LyricOrigin == MediaOrigin.QqMusic
        && a.LineAt(default, default).Text == "A2" && provider.RequestQq(qq) == a && aRequests == 2,
        "QQ 快速 A → B → A 不复用首次请求，迟到的旧响应不会替换当前版本");
}

using (var provider = new LyricsProvider(new StubHandler((req, _) => Task.FromResult(req.RequestUri!.Host switch
{
    "u.y.qq.com" => Detail(qq),
    "c.y.qq.com" => Lrc("[ti:别的歌]\n[ar:张靓颖]\n[00:00.00]错词"),
    "lyrics.kugou.com" when req.RequestUri.AbsolutePath == "/search" => """
        {"candidates":[{"id":"1","song":"偏流行","singer":"其他歌手","score":999,"accesskey":"a"},
        {"id":"2","song":"偏流行","singer":"张靓颖","score":90,"accesskey":"b"}]}
        """,
    "lyrics.kugou.com" => JsonSerializer.Serialize(new { content = Convert.ToBase64String(Encoding.UTF8.GetBytes(
        req.RequestUri.Query.Contains("id=2&") ? "[ti:偏流行]\n[ar:张靓颖]\n[00:00.00]正确" : "[00:00.00]错误")) }),
    _ => "{}",
}))))
{
    var got = await WaitFor(provider, qq, r => r.Lyrics != null);
    Check(got.LineAt(default, default).Text == "正确", "QQ 歌词头冲突时回退并跳过分数更高的错误歌手");
}

using (var provider = new LyricsProvider(new StubHandler((req, _) => Task.FromResult(req.RequestUri!.Host switch
{
    "u.y.qq.com" => "<unavailable>",
    "c.y.qq.com" => Lrc("[ti:偏流行]\n[ar:张靓颖]\n[00:01.23]有效"),
    "songsearch.kugou.com" => """
        {"data":{"lists":[
          {"SongName":"偏流行","SingerName":"张靓颖","Duration":311,"AlbumName":"集简","Image":"https://example.org/image"},
          {"SongName":"偏流行","SingerName":"张靓颖","Duration":311,"AlbumName":"集简","Image":"http://imge.kugou.com/stdmusic/{size}/test.jpg"}]}}
        """,
    _ => "{}",
}))))
{
    var queueMid = qq with { SongMid = "00TEST01abcDEF" };
    var got = await WaitFor(provider, queueMid, r => r.CoverUrl.Length > 0);
    Check(got.Lyrics?.LineCount == 1 && got.CoverUrl == "https://imge.kugou.com/stdmusic/400/test.jpg", "队列 MID 直取歌词并使用匹配专辑的 HTTPS 封面");
}

using (var provider = new LyricsProvider(new StubHandler((req, _) => Task.FromResult(req.RequestUri!.Host switch
{
    "u.y.qq.com" => Detail(cover),
    "c.y.qq.com" => Lrc("[00:01.00]保留"),
    "songsearch.kugou.com" => """
        {"data":{"lists":[{"SongName":"抓住我","SingerName":"张靓颖","Duration":287,"AlbumName":"集简","Image":"https://imge.kugou.com/art.jpg"}]}}
        """,
    _ => "{}",
}))))
{
    var original = await WaitFor(provider, cover, r => r.Lyrics != null);
    provider.ReportQqCoverFailure(original.CoverUrl);
    var alternate = await WaitFor(provider, cover, r => r.CoverUrl == "https://imge.kugou.com/art.jpg");
    Check(ReferenceEquals(original.Lyrics, alternate.Lyrics), "QQ 封面下载失败后切换备用封面，保留已加载的歌词");
}

var wrongIdQueried = false;
using (var provider = new LyricsProvider(new StubHandler((req, _) =>
{
    if (req.RequestUri!.Host == "c.y.qq.com" && req.RequestUri.AbsolutePath.StartsWith("/lyric/"))
        wrongIdQueried = true;
    return Task.FromResult(req.RequestUri.Host switch
    {
        "u.y.qq.com" => Detail(qq with { Seconds = 230 }),
        "c.y.qq.com" => Lrc("[ti:偏流行]\n[ar:张靓颖]\n[00:01.00]错版"),
        "music.163.com" when req.RequestUri.AbsolutePath.Contains("lyric") =>
            """{"lrc":{"lyric":"[00:01.00]经核对的备用歌词"}}""",
        "music.163.com" => candidates,
        _ => "{}",
    });
})))
{
    var got = await WaitFor(provider, qq, r => r.Lyrics != null);
    Check(!wrongIdQueried && got.VerifiedSongId == 0 && got.LyricOrigin == MediaOrigin.NetEase
        && got.CoverUrl == "" && got.LineAt(TimeSpan.FromSeconds(2), default).Text == "经核对的备用歌词",
        "详情时长冲突时弃用该 ID 的封面和歌词，仍可使用网易云精确匹配");
}

using (var provider = new LyricsProvider(new StubHandler((req, _) => Task.FromResult(req.RequestUri!.Host switch
{
    "u.y.qq.com" => Detail(qq),
    "c.y.qq.com" => Lrc("[ti:偏流行]\n[ar:张靓颖]\n[00:00.00]偏流行 - 张靓颖\n[00:01.00]词 Lyric by：测试\n[00:10.50]首句"),
    _ => "{}",
}))))
{
    var got = await WaitFor(provider, qq with { Artist = "" }, r => r.Lyrics != null);
    Check(got.Artist == qq.Artist && got.Lyrics?.LineCount == 1 && got.LineAt(default, default).NextText == "首句",
        "歌手空白时使用 QQ 歌曲详情，过滤歌词开头的标题和制作信息");
}

await QqLyricsCases.RunAsync(Check);
RegressionCases.Run(Check);
await RefreshCases.RunAsync(Check);
if (Array.IndexOf(args, "--package") is var packageIndex && packageIndex >= 0)
    PackageChecks.Verify(args[packageIndex + 1], Check, args.Contains("--smoke"));

if (args.Contains("--live"))
{
    using var provider = new LyricsProvider();
    foreach (var item in tracks)
    {
        provider.RequestBySongId(item.Id, title, solo);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(24));
        while (!provider.TryGetDuration(title, solo, out _, item.Id)) await Task.Delay(100, deadline.Token);
        var detail = provider.GetNetEaseDetail(item.Id);
        Check(detail?.Artist == item.Artist && detail.AlbumName == item.AlbumName
            && detail.DurationMs == item.DurationMs && detail.CoverUrl.Length > 0
            && provider.GetCurrentLineState(title, solo, TimeSpan.FromSeconds(65), default, item.Id).Text.Length > 0,
            $"在线网易云 {item.Id} / {item.Artist} / {item.AlbumName} / 同步歌词");
        var folder = Directory.CreateTempSubdirectory("bmc-netease-");
        try
        {
            var path = NativePlaylistCoverCache.ResolveUrl(detail!.CoverUrl, folder.FullName);
            while (!File.Exists(path)) await Task.Delay(100, deadline.Token);
            Check(CoverImageProcessor.CanDecode(path), $"网易云 {item.Id} 专辑图可解码");
        }
        finally { folder.Delete(recursive: true); }
    }
    foreach (var track in new[] { qqDuet, qqSolo, qqDuet with { SongId = 0 }, qqSolo with { SongId = 0 } })
    {
        var got = await WaitFor(provider, track, r => r.Artist.Length > 0 && r.CoverUrl.Length > 0, 28);
        Check(got.Artist == (track.Album == title ? qqArtists : solo),
            $"在线 QQ {track.SongId} / {got.Artist} / {track.Album}");
    }
    foreach (var track in new[] { cover, qq, cover with { SongId = 0 }, qq with { SongId = 0 } })
    {
        var got = await WaitFor(provider, track, r => r.Lyrics?.LineCount > 10 && r.CoverUrl.Length > 0, 28);
        var line = got.LineAt(TimeSpan.FromSeconds(245), TimeSpan.FromSeconds(track.Seconds));
        var host = new Uri(got.CoverUrl).Host;
        Check((host == "y.gtimg.cn" || (track.SongId == 0 && host == "imge.kugou.com")) && got.DurationMs == track.DurationMs
            && line.Text.Length > 0 && line.Text.Any(c => c is >= '\u4e00' and <= '\u9fff'),
            $"在线 {track.Title} ({track.SongId}) | {got.DurationMs / 1000}s | {got.Lyrics!.LineCount} 行 | {host}");
        var folder = Directory.CreateTempSubdirectory("bmc-test-");
        try
        {
            var path = NativePlaylistCoverCache.ResolveUrl(got.CoverUrl, folder.FullName);
            var start = Stopwatch.StartNew();
            while (!File.Exists(path) && start.Elapsed.TotalSeconds < 12) await Task.Delay(100);
            Check(File.Exists(path) && CoverImageProcessor.CanDecode(path), "封面成功落盘并解码");
        }
        finally { folder.Delete(recursive: true); }
    }
}

static void Check(bool passed, string name)
{
    if (!passed) throw new Exception(name);
    Console.WriteLine("PASS " + name);
}

static async Task<QqResult> WaitFor(LyricsProvider provider, QqTrack track, Func<QqResult, bool> ready, int seconds = 6)
{
    var clock = Stopwatch.StartNew();
    while (true)
    {
        var got = provider.RequestQq(track);
        if (ready(got)) return got;
        if (clock.Elapsed.TotalSeconds >= seconds) throw new TimeoutException($"{track} => {got}");
        await Task.Delay(30);
    }
}

static string Detail(QqTrack track) => JsonSerializer.Serialize(new { req_1 = new { data = new { track_info = new
{
    id = track.SongId, title = track.Title, interval = track.Seconds,
    album = new { name = track.Album, mid = "001AFhMD208BNk" }, singer = track.Artist.Split(" / ").Select(name => new { name }),
} } } });

static string Lrc(string lyric) => JsonSerializer.Serialize(new { code = 0, lyric });

sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<string>> respond) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
        new(HttpStatusCode.OK) { Content = new StringContent(await respond(request, token), Encoding.UTF8, "application/json") };
}

sealed class StubResponseHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
        respond(request, token);
}
