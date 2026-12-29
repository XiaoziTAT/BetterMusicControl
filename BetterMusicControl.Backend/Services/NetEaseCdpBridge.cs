using System.Globalization;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace BetterMusicControl.Services;

internal enum NetEaseCdpPlayResult
{
    Failed = 0,
    Succeeded = 1,
    Unavailable = 2,
}

/// <summary>
/// Local Chromium DevTools Protocol (CDP) bridge for NetEase Cloud Music 3.x.
/// When NetEase is launched with <c>--remote-debugging-address=127.0.0.1
/// --remote-debugging-port=&lt;port&gt;</c> (automatically attached by QuickLaunch),
/// this bridge dispatches NetEase's native Redux actions directly over
/// <c>127.0.0.1</c> with zero child processes, zero window flashing, zero SMTC
/// disconnects, and 100% native playlist ordering.
///
/// Whenever CDP is unavailable (e.g., user launched NetEase manually) or any
/// action fails, every method returns <c>false</c> immediately so callers fall
/// back seamlessly to the <see cref="NetEaseSeekBridge"/> (<c>orpheus://</c>) path.
/// </summary>
internal sealed class NetEaseCdpBridge : IDisposable
{
    public static readonly int[] CandidatePorts = [29223, 29224, 29225, 29226, 29227, 9223];
    private const long NegativeProbeTtlMs = 5_000;

    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly CancellationTokenSource disposeCts = new();
    private readonly HttpClient http;
    private ClientWebSocket? socket;
    private string connectedWsUrl = string.Empty;
    private int activePort;
    private long negativeCacheUntilTick;
    private int nextMessageId;
    private int disposed;

    // Idempotent page-side bootstrap: locates NetEase's dva app/store module once
    // via window.webpackJsonp (no hardcoded module IDs) and caches helpers on
    // window.__bmc_cdp__ so subsequent calls run in < 5ms.
    private const string BootstrapHelperJs = """
(() => {
    if (window.__bmc_cdp__ && window.__bmc_cdp__.ok) return true;
    if (!Array.isArray(window.webpackJsonp)) return false;
    let wpReq = null;
    try {
        window.webpackJsonp.push([
            ['__bmc_cdp_boot__'],
            { '__bmc_cdp_boot__': (m, e, r) => { wpReq = r; } },
            [['__bmc_cdp_boot__']]
        ]);
    } catch { return false; }
    if (!wpReq || !wpReq.c) return false;

    let appMod = null;
    for (const k of Object.keys(wpReq.c)) {
        const exp = wpReq.c[k]?.exports;
        const cands = [exp, exp?.a, exp?.default].filter(x => x && (typeof x === 'object' || typeof x === 'function'));
        for (const c of cands) {
            if (typeof c.getStore === 'function' && typeof c.getDispatch === 'function') {
                appMod = c;
                break;
            }
        }
        if (appMod) break;
    }
    if (!appMod) return false;

    window.__bmc_cdp__ = {
        ok: true,
        getStore: () => appMod.getStore(),
        getDispatch: () => appMod.getDispatch(),
    };
    return true;
})()
""";

    public NetEaseCdpBridge()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromMilliseconds(220),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        };
        http = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromMilliseconds(450),
        };
    }

    /// <summary>
    /// Clears the short negative-discovery cache (e.g. when a new NetEase session
    /// appears so a freshly launched CDP instance is picked up immediately).
    /// </summary>
    public void InvalidateNegativeCache() => Volatile.Write(ref negativeCacheUntilTick, 0);

    /// <summary>
    /// Atomically replaces NetEase's playingList with <paramref name="playlistId"/>
    /// in exact native order and starts directly on <paramref name="songId"/>
    /// (or lets NetEase pick the opening track when <paramref name="songId"/> is empty).
    /// </summary>
    public async Task<NetEaseCdpPlayResult> TryPlayPlaylistTrackAsync(
        string playlistId,
        string? songId,
        CancellationToken token = default)
    {
        if (Volatile.Read(ref disposed) != 0
            || string.IsNullOrWhiteSpace(playlistId)
            || playlistId.Any(c => !char.IsAsciiDigit(c)))
        {
            return NetEaseCdpPlayResult.Failed;
        }

        var cleanSongId = string.IsNullOrWhiteSpace(songId) ? string.Empty : songId.Trim();
        if (cleanSongId.Length > 0 && cleanSongId.Any(c => !char.IsAsciiDigit(c)))
        {
            return NetEaseCdpPlayResult.Failed;
        }

        var js = $$"""
(async () => {
    const api = window.__bmc_cdp__;
    if (!api || !api.ok) return { ok: false, reason: 'no_api' };
    const dispatch = api.getDispatch();
    if (typeof dispatch !== 'function') return { ok: false, reason: 'no_dispatch' };

    const pid = '{{playlistId}}';
    const targetId = '{{cleanSongId}}';

    let j = null;
    for (const url of [
        `https://music.163.com/api/v6/playlist/detail?id=${pid}&n=1000`,
        `https://music.163.com/api/v3/playlist/detail?id=${pid}&n=1000`
    ]) {
        try {
            const resp = await fetch(url);
            if (!resp.ok) continue;
            const parsed = await resp.json();
            if (parsed && parsed.playlist && Array.isArray(parsed.playlist.tracks) && parsed.playlist.tracks.length > 0) {
                j = parsed;
                break;
            }
        } catch {}
    }
    if (!j) return { ok: false, reason: 'fetch_failed' };

    const privMap = new Map((j.privileges || []).map(p => [String(p.id), p]));
    const isTrackPlayable = (t, priv) => {
        if (!priv) return true;
        const st = priv.status ?? priv.st;
        if (typeof st === 'number' && st < 0) return false;
        if (Boolean(priv.cloudSong ?? priv.cs)) return true;
        const fee = Number(priv.fee ?? t?.fee ?? 0);
        // Unauthenticated detail API returns pl=dl=fl=0 for VIP (fee=1) and
        // paid-album (fee=4) tracks even when the desktop client is logged in as VIP/SVIP.
        if (fee === 1 || fee === 4) return true;
        const maxPlay = priv.maxPlayBr ?? priv.pl ?? priv.playMaxbr ?? 0;
        const maxDown = priv.maxDownBr ?? priv.dl ?? priv.downloadMaxbr ?? 0;
        const maxFree = priv.maxFreeBr ?? priv.fl ?? 0;
        const maxSong = priv.maxSongBr ?? priv.maxbr ?? 0;
        if (maxPlay <= 0 && maxDown <= 0 && maxFree <= 0 && maxSong <= 0) return false;
        return true;
    };

    const toKbps = v => {
        const n = Number(v || 0);
        if (!Number.isFinite(n) || n <= 0) return 0;
        return n >= 1000 ? Math.ceil(n / 1000) : Math.ceil(n);
    };
    const normalizePriv = (rawP, fallbackId, fallbackFee) => {
        const src = rawP || {
            id: fallbackId, st: 0, pl: 320000, dl: 320000, fl: 320000, maxbr: 320000,
            fee: fallbackFee || 0, cp: 1, sp: 7, subp: 1, payed: 0, cs: false, toast: false, flag: 0
        };
        const st = src.status ?? src.st ?? 0;
        const fee = src.fee ?? fallbackFee ?? 0;
        const maxSongBr = src.maxSongBr !== undefined ? toKbps(src.maxSongBr) : toKbps(src.maxbr ?? 0);
        let maxPlayBr = src.maxPlayBr !== undefined ? toKbps(src.maxPlayBr) : toKbps(src.pl ?? src.playMaxbr ?? 0);
        if (maxPlayBr <= 0 && st >= 0 && (fee === 1 || fee === 4)) {
            maxPlayBr = maxSongBr > 0 ? maxSongBr : 320;
        }
        const maxDownBr = src.maxDownBr !== undefined ? toKbps(src.maxDownBr) : toKbps(src.dl ?? src.downloadMaxbr ?? 0);
        const maxFreeBr = src.maxFreeBr !== undefined ? toKbps(src.maxFreeBr) : toKbps(src.fl ?? 0);
        const cloudSong = Boolean(src.cloudSong ?? src.cs);
        const cp = src.commentPriv ?? src.cp ?? 1;
        const sp = src.sharePriv ?? src.sp ?? 7;
        const subp = src.subPriv ?? src.subp ?? 1;
        const payed = src.payed ?? 0;
        return {
            ...src,
            id: src.id ?? fallbackId,
            fee,
            payed,
            flag: src.flag ?? 0,
            status: st,
            commentPriv: cp,
            sharePriv: sp,
            subPriv: subp,
            toast: Boolean(src.toast),
            cloudSong,
            maxPlayBr,
            maxDownBr,
            maxSongBr,
            maxFreeBr,
            version: src.version || [fee, payed, st, maxPlayBr, maxDownBr, maxSongBr, maxFreeBr, sp, cp, subp, cloudSong].join('-')
        };
    };

    const allTracks = j.playlist.tracks.map(t => {
        const rawP = privMap.get(String(t.id));
        const priv = normalizePriv(rawP, t.id, t.fee || 0);
        const al = t.album || t.al || {};
        const ars = t.artists || t.ar || [];
        return {
            ...t,
            id: String(t.id),
            name: t.name || '',
            commentThreadId: t.commentThreadId || ('R_SO_4_' + t.id),
            copyrightId: typeof t.cp === 'number' ? t.cp : (t.copyrightId || 0),
            duration: t.duration || t.dt || 0,
            mvid: t.mv || t.mvid || 0,
            status: t.status ?? priv.status ?? 0,
            pstatus: t.pstatus ?? t.pst ?? 0,
            fee: t.fee ?? priv.fee ?? 0,
            songType: t.songType ?? t.t ?? 0,
            artists: ars.map(a => ({ ...a, id: String(a.id) })),
            album: {
                ...al,
                id: String(al.id ?? ''),
                picId: String(al.picId_str || al.pic_str || al.picId || al.pic || ''),
                picUrl: al.picUrl || ''
            },
            privilege: priv,
            __playable: isTrackPlayable(t, priv),
        };
    });

    if (targetId) {
        const target = allTracks.find(t => t.id === targetId);
        if (!target) return { ok: false, reason: 'target_missing' };
        if (!target.__playable) return { ok: false, unavailable: true, reason: 'no_source' };
    }

    const playableTracks = allTracks.filter(t => t.__playable);
    if (playableTracks.length === 0) {
        return { ok: false, unavailable: true, reason: 'playlist_no_source' };
    }

    const opts = {
        clear: true,
        offset: -1,
        play: true,
        fromDoubleClick: true
    };
    if (targetId) opts.playId = targetId;

    await dispatch({
        type: 'playing/play',
        payload: {
            tracks: playableTracks,
            from: {
                text: j.playlist.name || '',
                href: `/playlist/${pid}`,
                scene: 'playlist',
                resourceType: 'track',
                fromInfo: {
                    originalScene: 'playlist',
                    originalResourceType: 'playlist',
                    computeSourceResourceType: 'playlist',
                    sourceData: { id: pid }
                }
            },
            options: opts,
            triggerScene: 'playlist',
            triggerAction: 'playAll'
        }
    });

    let listLen = 0;
    let curId = '';
    for (let i = 0; i < 15; i++) {
        const st = api.getStore();
        listLen = st?.playingList?.curPlayingList?.length ?? 0;
        curId = String(st?.playing?.curPlaying?.track?.id ?? st?.playing?.curPlaying?.id ?? '');
        if (listLen > 0 && (!targetId || curId === targetId)) {
            return { ok: true, listLen, curId };
        }
        await new Promise(r => setTimeout(r, 40));
    }
    return { ok: listLen > 0 && (!targetId || curId === targetId), listLen, curId };
})()
""";

        return await EvaluatePlayResultAsync(js, awaitPromise: true, timeoutMs: 4500, token).ConfigureAwait(false);
    }

    /// <summary>
    /// Jumps directly to <paramref name="songId"/> inside NetEase's active
    /// playingList without clearing or rebuilding the queue and without window flash.
    /// </summary>
    public async Task<NetEaseCdpPlayResult> TryPlayTrackInCurrentListAsync(string songId, CancellationToken token = default)
    {
        if (Volatile.Read(ref disposed) != 0
            || string.IsNullOrWhiteSpace(songId)
            || songId.Any(c => !char.IsAsciiDigit(c)))
        {
            return NetEaseCdpPlayResult.Failed;
        }

        var js = $$"""
(async () => {
    const api = window.__bmc_cdp__;
    if (!api || !api.ok) return { ok: false, reason: 'no_api' };
    const st = api.getStore();
    const dispatch = api.getDispatch();
    const list = st?.playingList?.curPlayingList;
    if (!Array.isArray(list) || list.length === 0) return { ok: false };

    const targetId = '{{songId}}';
    const item = list.find(x =>
        String(x?.track?.id ?? '') === targetId
        || String(x?.trackId ?? '') === targetId
        || String(x?.id ?? '') === targetId);
    if (!item) return { ok: false };

    const priv = item?.track?.privilege || item?.privilege;
    if (priv) {
        const stVal = priv.status ?? priv.st;
        if (typeof stVal === 'number' && stVal < 0) return { ok: false, unavailable: true };
        const isCloud = Boolean(priv.cloudSong ?? priv.cs);
        const fee = Number(priv.fee ?? item?.track?.fee ?? 0);
        const maxSong = priv.maxSongBr ?? priv.maxbr ?? 0;
        const rawPlay = priv.maxPlayBr ?? priv.pl ?? priv.playMaxbr;
        const rawDown = priv.maxDownBr ?? priv.dl ?? priv.downloadMaxbr;
        const rawFree = priv.maxFreeBr ?? priv.fl;
        const hasBitrate = rawPlay !== undefined || rawDown !== undefined || rawFree !== undefined;
        if (!isCloud && fee !== 1 && fee !== 4 && maxSong <= 0 && hasBitrate && (rawPlay ?? 0) <= 0 && (rawDown ?? 0) <= 0 && (rawFree ?? 0) <= 0) {
            return { ok: false, unavailable: true };
        }
        // Patch missing desktop camelCase privilege fields (kbps) only from real source fields
        const toKbps = v => { const n = Number(v || 0); return n >= 1000 ? Math.ceil(n / 1000) : Math.ceil(n); };
        const srcPlay = priv.pl ?? priv.playMaxbr;
        const srcDown = priv.dl ?? priv.downloadMaxbr;
        if (priv.maxPlayBr === undefined && srcPlay !== undefined && srcPlay > 0) priv.maxPlayBr = toKbps(srcPlay);
        if (priv.maxDownBr === undefined && srcDown !== undefined && srcDown > 0) priv.maxDownBr = toKbps(srcDown);
        if (priv.maxSongBr === undefined && priv.maxbr > 0) priv.maxSongBr = toKbps(priv.maxbr);
        if (priv.maxFreeBr === undefined && priv.fl !== undefined && priv.fl >= 0) priv.maxFreeBr = toKbps(priv.fl);
        if (priv.status === undefined && priv.st !== undefined) priv.status = priv.st;
        if (priv.commentPriv === undefined && priv.cp !== undefined) priv.commentPriv = priv.cp;
        if (priv.sharePriv === undefined && priv.sp !== undefined) priv.sharePriv = priv.sp;
        if (priv.subPriv === undefined && priv.subp !== undefined) priv.subPriv = priv.subp;
        if (priv.cloudSong === undefined && priv.cs !== undefined) priv.cloudSong = Boolean(priv.cs);
    }

    await dispatch({
        type: 'playing/playOneTrackInPlayingList',
        payload: {
            item,
            flag: 0,
            switchType: 'call',
            triggerScene: 'playingList',
            triggerAction: 'click'
        }
    });
    for (let i = 0; i < 8; i++) {
        const stAfter = api.getStore();
        const curId = String(stAfter?.playing?.curPlaying?.track?.id ?? stAfter?.playing?.curPlaying?.id ?? '');
        if (curId === targetId) return { ok: true };
        await new Promise(r => setTimeout(r, 35));
    }
    const stFinal = api.getStore();
    const curFinal = String(stFinal?.playing?.curPlaying?.track?.id ?? stFinal?.playing?.curPlaying?.id ?? '');
    return { ok: curFinal === targetId };
})()
""";

        return await EvaluatePlayResultAsync(js, awaitPromise: true, timeoutMs: 1800, token).ConfigureAwait(false);
    }

    public async Task<bool> TryStepTrackAsync(bool next, CancellationToken token = default)
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return false;
        }

        var delta = next ? 1 : -1;
        var js = $$"""
(async () => {
    const api = window.__bmc_cdp__;
    if (!api || !api.ok) return { ok: false, reason: 'no_api' };
    const st = api.getStore();
    const dispatch = api.getDispatch();
    const list = st?.playingList?.curPlayingList;
    if (!Array.isArray(list) || list.length === 0) return { ok: false };

    // Self-heal any un-normalized privilege items in the active queue so jump2Track never falsely rejects playable tracks
    const toKbps = v => { const n = Number(v || 0); return n >= 1000 ? Math.ceil(n / 1000) : Math.ceil(n); };
    for (const entry of list) {
        const priv = entry?.track?.privilege || entry?.privilege;
        if (!priv || priv.maxPlayBr !== undefined) continue;
        const maxPlay = priv.pl ?? priv.playMaxbr ?? 0;
        const maxDown = priv.dl ?? priv.downloadMaxbr ?? 0;
        priv.maxPlayBr = toKbps(maxPlay);
        if (priv.maxDownBr === undefined) priv.maxDownBr = toKbps(maxDown);
        if (priv.maxSongBr === undefined) priv.maxSongBr = toKbps(priv.maxbr ?? 0);
        if (priv.maxFreeBr === undefined) priv.maxFreeBr = toKbps(priv.fl ?? 0);
        if (priv.status === undefined && priv.st !== undefined) priv.status = priv.st;
        if (priv.commentPriv === undefined && priv.cp !== undefined) priv.commentPriv = priv.cp;
        if (priv.sharePriv === undefined && priv.sp !== undefined) priv.sharePriv = priv.sp;
        if (priv.subPriv === undefined && priv.subp !== undefined) priv.subPriv = priv.subp;
        if (priv.cloudSong === undefined && priv.cs !== undefined) priv.cloudSong = Boolean(priv.cs);
    }

    const flag = {{delta}};
    await dispatch({
        type: 'playingList/jump2Track',
        payload: {
            flag,
            type: 'call',
            triggerScene: 'miniPlayer'
        }
    });
    return { ok: true };
})()
""";

        return await EvaluateOkAsync(js, awaitPromise: true, timeoutMs: 1500, token).ConfigureAwait(false);
    }

    /// <summary>
    /// Seeks the currently playing NetEase track natively via Redux without
    /// spawning <c>cloudmusic.exe --webcmd</c>.
    /// </summary>
    public async Task<bool> TrySeekAsync(TimeSpan position, CancellationToken token = default)
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return false;
        }

        var seconds = Math.Round(Math.Max(0.0, position.TotalSeconds), 3)
            .ToString("0.###", CultureInfo.InvariantCulture);

        var js = $$"""
(async () => {
    const api = window.__bmc_cdp__;
    if (!api || !api.ok) return { ok: false, reason: 'no_api' };
    const st = api.getStore();
    if (!st?.playing?.curPlaying) return { ok: false };
    const dispatch = api.getDispatch();
    await dispatch({
        type: 'playing/setPlayingPosition',
        payload: { duration: {{seconds}} }
    });
    return { ok: true };
})()
""";

        return await EvaluateOkAsync(js, awaitPromise: true, timeoutMs: 1200, token).ConfigureAwait(false);
    }

    public async Task<bool> TryResumeAsync(CancellationToken token = default)
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return false;
        }

        const string js = """
(async () => {
    const api = window.__bmc_cdp__;
    if (!api || !api.ok) return { ok: false, reason: 'no_api' };
    const dispatch = api.getDispatch();
    await dispatch({ type: 'playing/resume' });
    return { ok: true };
})()
""";

        return await EvaluateOkAsync(js, awaitPromise: true, timeoutMs: 1000, token).ConfigureAwait(false);
    }

    public async Task<bool> TrySetPlaybackModeAsync(string mode, CancellationToken token = default)
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return false;
        }

        var mapped = mode switch
        {
            "cycle" => "playCycle",
            "single" => "playOneCycle",
            "random" => "playRandom",
            "order" => "playOrder",
            _ => string.Empty,
        };
        if (mapped.Length == 0)
        {
            return false;
        }

        var js = $$"""
(async () => {
    const api = window.__bmc_cdp__;
    if (!api || !api.ok) return { ok: false, reason: 'no_api' };
    const dispatch = api.getDispatch();
    await dispatch({
        type: 'playing/switchPlayingMode',
        payload: { playingMode: '{{mapped}}' }
    });
    for (let i = 0; i < 6; i++) {
        if (api.getStore()?.playing?.playingMode === '{{mapped}}') {
            return { ok: true };
        }
        await new Promise(r => setTimeout(r, 25));
    }
    return { ok: api.getStore()?.playing?.playingMode === '{{mapped}}' };
})()
""";

        return await EvaluateOkAsync(js, awaitPromise: true, timeoutMs: 1200, token).ConfigureAwait(false);
    }

    private async Task<bool> EvaluateOkAsync(string js, bool awaitPromise, int timeoutMs, CancellationToken externalToken) =>
        await EvaluatePlayResultAsync(js, awaitPromise, timeoutMs, externalToken).ConfigureAwait(false) == NetEaseCdpPlayResult.Succeeded;

    private async Task<NetEaseCdpPlayResult> EvaluatePlayResultAsync(string js, bool awaitPromise, int timeoutMs, CancellationToken externalToken)
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return NetEaseCdpPlayResult.Failed;
        }

        var now = Environment.TickCount64;
        if (socket is null && now < Volatile.Read(ref negativeCacheUntilTick))
        {
            return NetEaseCdpPlayResult.Failed;
        }

        CancellationTokenSource? timeoutCts = null;
        try
        {
            timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(externalToken, disposeCts.Token);
        }
        catch (ObjectDisposedException)
        {
            return NetEaseCdpPlayResult.Failed;
        }

        using var timeoutCtsOwner = timeoutCts;
        timeoutCts.CancelAfter(timeoutMs);
        var token = timeoutCts.Token;

        var gateTaken = false;
        try
        {
            await gate.WaitAsync(token).ConfigureAwait(false);
            gateTaken = true;
            if (Volatile.Read(ref disposed) != 0)
            {
                return NetEaseCdpPlayResult.Failed;
            }

            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (!await EnsureConnectedAndBootstrappedUnlockedAsync(token, externalToken).ConfigureAwait(false))
                {
                    return NetEaseCdpPlayResult.Failed;
                }

                using var doc = await SendEvalUnlockedAsync(js, awaitPromise, token).ConfigureAwait(false);
                if (doc is null)
                {
                    DisconnectUnlocked();
                    return NetEaseCdpPlayResult.Failed;
                }

                if (doc.RootElement.TryGetProperty("result", out var r1))
                {
                    if (r1.TryGetProperty("exceptionDetails", out _) && attempt == 0)
                    {
                        DisconnectUnlocked();
                        continue;
                    }

                    if (r1.TryGetProperty("result", out var r2)
                        && r2.TryGetProperty("value", out var val)
                        && val.ValueKind == JsonValueKind.Object)
                    {
                        if (val.TryGetProperty("ok", out var okProp) && okProp.ValueKind == JsonValueKind.True)
                        {
                            return NetEaseCdpPlayResult.Succeeded;
                        }

                        if (val.TryGetProperty("unavailable", out var unavailProp) && unavailProp.ValueKind == JsonValueKind.True)
                        {
                            return NetEaseCdpPlayResult.Unavailable;
                        }

                        // Renderer reloaded/navigated and wiped window.__bmc_cdp__ while keeping
                        // the CDP WebSocket open: re-bootstrap once and retry.
                        if (attempt == 0
                            && val.TryGetProperty("reason", out var reasonProp)
                            && reasonProp.ValueKind == JsonValueKind.String
                            && string.Equals(reasonProp.GetString(), "no_api", StringComparison.Ordinal))
                        {
                            if (await TryBootstrapUnlockedAsync(token).ConfigureAwait(false))
                            {
                                continue;
                            }

                            DisconnectUnlocked();
                            continue;
                        }
                    }
                }

                return NetEaseCdpPlayResult.Failed;
            }

            return NetEaseCdpPlayResult.Failed;
        }
        catch
        {
            DisconnectUnlocked();
            return NetEaseCdpPlayResult.Failed;
        }
        finally
        {
            if (gateTaken)
            {
                try
                {
                    gate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    private async Task<bool> EnsureConnectedAndBootstrappedUnlockedAsync(CancellationToken token, CancellationToken externalToken)
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return false;
        }

        if (socket is { State: WebSocketState.Open })
        {
            return true;
        }

        DisconnectUnlocked();

        var now = Environment.TickCount64;
        if (now < Volatile.Read(ref negativeCacheUntilTick))
        {
            return false;
        }

        var wsUrl = await DiscoverAppPageWsUrlAsync(token).ConfigureAwait(false);
        if (string.IsNullOrEmpty(wsUrl))
        {
            if (!externalToken.IsCancellationRequested && Volatile.Read(ref disposed) == 0)
            {
                Volatile.Write(ref negativeCacheUntilTick, Environment.TickCount64 + NegativeProbeTtlMs);
            }

            return false;
        }

        var ws = new ClientWebSocket();
        ws.Options.Proxy = null;
        try
        {
            await ws.ConnectAsync(new Uri(wsUrl), token).ConfigureAwait(false);
            if (Volatile.Read(ref disposed) != 0)
            {
                ws.Dispose();
                return false;
            }

            socket = ws;
            connectedWsUrl = wsUrl;
        }
        catch
        {
            ws.Dispose();
            if (!externalToken.IsCancellationRequested && Volatile.Read(ref disposed) == 0)
            {
                Volatile.Write(ref negativeCacheUntilTick, Environment.TickCount64 + NegativeProbeTtlMs);
            }

            return false;
        }

        if (!await TryBootstrapUnlockedAsync(token).ConfigureAwait(false))
        {
            DisconnectUnlocked();
            return false;
        }

        Volatile.Write(ref negativeCacheUntilTick, 0);
        return true;
    }

    private async Task<bool> TryBootstrapUnlockedAsync(CancellationToken token)
    {
        using var bootDoc = await SendEvalUnlockedAsync(BootstrapHelperJs, awaitPromise: false, token).ConfigureAwait(false);
        return bootDoc is not null
            && bootDoc.RootElement.TryGetProperty("result", out var r1)
            && r1.TryGetProperty("result", out var r2)
            && r2.TryGetProperty("value", out var val)
            && val.ValueKind == JsonValueKind.True;
    }

    private async Task<string?> DiscoverAppPageWsUrlAsync(CancellationToken token)
    {
        var failedActivePort = 0;
        if (activePort > 0)
        {
            var found = await ProbePortAsync(activePort, token).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(found))
            {
                return found;
            }

            failedActivePort = activePort;
            activePort = 0;
        }

        // Probe all candidate loopback ports in parallel so Windows loopback SYN retries
        // (~220ms per closed port) complete in <= 220ms total instead of 1.3-1.5s sequentially.
        var portsToProbe = CandidatePorts.Where(p => p != failedActivePort).ToArray();
        if (portsToProbe.Length == 0)
        {
            return null;
        }

        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        probeCts.CancelAfter(450);
        var tasks = portsToProbe
            .Select(p => ProbePortAsync(p, probeCts.Token))
            .ToArray();

        try
        {
            var results = await Task.WhenAll(tasks).ConfigureAwait(false);
            for (var i = 0; i < results.Length; i++)
            {
                if (!string.IsNullOrEmpty(results[i]))
                {
                    activePort = portsToProbe[i];
                    return results[i];
                }
            }
        }
        catch
        {
        }

        return null;
    }

    private async Task<string?> ProbePortAsync(int port, CancellationToken token)
    {
        try
        {
            using var resp = await http.GetAsync($"http://127.0.0.1:{port}/json", token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            var json = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            string? fallbackOrpheus = null;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (!item.TryGetProperty("type", out var typeEl)
                    || !string.Equals(typeEl.GetString(), "page", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var url = item.TryGetProperty("url", out var urlEl) ? (urlEl.GetString() ?? string.Empty) : string.Empty;
                var ws = item.TryGetProperty("webSocketDebuggerUrl", out var wsEl) ? wsEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(ws)
                    || !Uri.TryCreate(ws, UriKind.Absolute, out var wsUri)
                    || !string.Equals(wsUri.Scheme, "ws", StringComparison.OrdinalIgnoreCase)
                    || !wsUri.IsLoopback
                    || wsUri.Port != port)
                {
                    continue;
                }

                if (url.Contains("orpheus/pub/app.html", StringComparison.OrdinalIgnoreCase))
                {
                    return ws;
                }

                if (fallbackOrpheus is null && url.StartsWith("orpheus://", StringComparison.OrdinalIgnoreCase))
                {
                    fallbackOrpheus = ws;
                }
            }

            return fallbackOrpheus;
        }
        catch
        {
            return null;
        }
    }

    private async Task<JsonDocument?> SendEvalUnlockedAsync(string expression, bool awaitPromise, CancellationToken token)
    {
        var ws = socket;
        if (ws is null || ws.State != WebSocketState.Open)
        {
            return null;
        }

        var id = Interlocked.Increment(ref nextMessageId);
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            id,
            method = "Runtime.evaluate",
            @params = new
            {
                expression,
                returnByValue = true,
                awaitPromise,
            },
        });

        await ws.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, token).ConfigureAwait(false);

        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream(16 * 1024);
        while (true)
        {
            ms.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(buffer, token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                ms.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            if (result.MessageType != WebSocketMessageType.Text)
            {
                continue;
            }

            var doc = JsonDocument.Parse(ms.GetBuffer().AsMemory(0, (int)ms.Length));
            if (doc.RootElement.TryGetProperty("id", out var idEl)
                && idEl.ValueKind == JsonValueKind.Number
                && idEl.TryGetInt32(out var receivedId)
                && receivedId == id)
            {
                return doc;
            }

            doc.Dispose();
        }
    }

    private void DisconnectUnlocked()
    {
        var ws = socket;
        socket = null;
        connectedWsUrl = string.Empty;
        if (ws is not null)
        {
            try
            {
                ws.Abort();
            }
            catch
            {
            }

            try
            {
                ws.Dispose();
            }
            catch
            {
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        try
        {
            disposeCts.Cancel();
        }
        catch
        {
        }

        var gateTaken = false;
        try
        {
            gateTaken = gate.Wait(350);
        }
        catch
        {
        }

        try
        {
            DisconnectUnlocked();
        }
        finally
        {
            if (gateTaken)
            {
                try
                {
                    gate.Release();
                }
                catch
                {
                }
            }
        }

        try
        {
            http.Dispose();
        }
        catch
        {
        }

        try
        {
            disposeCts.Dispose();
        }
        catch
        {
        }
    }
}
