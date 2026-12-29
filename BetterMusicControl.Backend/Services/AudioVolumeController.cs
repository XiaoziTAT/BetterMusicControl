using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace BetterMusicControl.Services;

/// <summary>
/// Per-application Core Audio volume controller using raw COM vtable calls
/// (CoCreateInstance + IUnknown::QueryInterface/Release) with zero CLR
/// [ComImport] RCWs.
///
/// MMDeviceEnumerator is an in-process COM singleton in MMDevApi.dll. Using
/// [ComImport] classes inside a collectible AssemblyLoadContext collides in the
/// CLR's process-wide RCW cache whenever any other plugin, host component, or
/// reloaded instance holds an MMDeviceEnumerator RCW, causing
/// InvalidCastException ("Unable to cast object of type 'MMDeviceEnumerator' to
/// type 'MMDeviceEnumerator'") and locking the volume slider at 0%. Calling
/// raw COM vtables directly bypasses the RCW table completely and guarantees
/// deterministic native Release() isolation across reloads and coexisting plugins.
/// </summary>
internal sealed unsafe class AudioVolumeController : IDisposable
{
    private const int DataFlowRender = 0;
    private const int RoleMultimedia = 1;
    private const uint DeviceStateActive = 0x00000001u;
    private const uint ClsCtxAll = 0x17u;
    private const uint CoInitMultithreaded = 0x0u;
    private const int CoENotInitialized = unchecked((int)0x800401F0);
    private const int SessionStateInactive = 0;
    private const int SessionStateActive = 1;
    private const int SessionStateExpired = 2;

    private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid IidAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
    private static readonly Guid IidAudioSessionControl2 = new("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D");
    private static readonly Guid IidSimpleAudioVolume = new("87CE5498-68D6-44E5-9215-6DA47EF883D8");
    private static readonly Guid IidAudioMeterInformation = new("C02216F6-8C67-4B5B-9D00-D008E73E0064");
    private static readonly Guid IidAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");

    private const uint ProcessQueryLimitedInformation = 0x1000u;
    private const long PidNameCacheTtlMs = 20_000;
    private const long VolumeReadCacheTtlMs = 1_500;
    private const long CachedActiveSessionVerifyMs = 10_000;
    private const long CachedInactiveSessionVerifyMs = 4_000;

    private readonly ConcurrentDictionary<uint, (string Name, long ExpireTick)> pidNameCache = new();
    private readonly object volumeCacheGate = new();
    private readonly object sessionCacheGate = new();
    private string cachedVolumeSource = string.Empty;
    private (float Percent, bool IsMuted)? cachedVolumeValue;
    private long cachedVolumeTicks;
    private string cachedSessionSource = string.Empty;
    private nint cachedSessionControl2;
    private nint cachedSimpleVolume;
    private long cachedSessionVerifiedTick;
    private volatile bool systemMutedByFallback;
    private volatile bool disposed;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(nint hProcess, uint dwFlags, char* lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(
        in Guid rclsid,
        nint pUnkOuter,
        uint dwClsContext,
        in Guid riid,
        out nint ppv);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(nint pvReserved, uint dwCoInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    public (float Percent, bool IsMuted)? GetVolume(string? sourceAppUserModelId)
    {
        var key = sourceAppUserModelId ?? string.Empty;
        var now = Environment.TickCount64;
        lock (volumeCacheGate)
        {
            if (cachedVolumeValue.HasValue
                && string.Equals(cachedVolumeSource, key, StringComparison.Ordinal)
                && now - cachedVolumeTicks < VolumeReadCacheTtlMs)
            {
                return cachedVolumeValue;
            }
        }

        (float Percent, bool IsMuted)? result = null;
        try
        {
            if (TryReadApplicationVolume(sourceAppUserModelId, out var appPercent, out var appMuted))
            {
                result = (appPercent, appMuted);
            }
            else if (TryReadSystemVolume(out var sysPercent, out var sysMuted))
            {
                result = (sysPercent, sysMuted);
            }
        }
        catch
        {
        }

        lock (volumeCacheGate)
        {
            cachedVolumeSource = key;
            cachedVolumeValue = result;
            cachedVolumeTicks = Environment.TickCount64;
        }

        return result;
    }

    private void InvalidateVolumeCache()
    {
        lock (volumeCacheGate)
        {
            cachedVolumeValue = null;
            cachedVolumeTicks = 0;
        }
    }

    private void ClearCachedSession()
    {
        lock (sessionCacheGate)
        {
            ReleaseCachedSessionLocked();
        }
    }

    private void ReleaseCachedSessionLocked()
    {
        cachedSessionSource = string.Empty;
        cachedSessionVerifiedTick = 0;
        if (cachedSimpleVolume != nint.Zero)
        {
            try
            {
                UnknownRelease(cachedSimpleVolume);
            }
            catch
            {
            }

            cachedSimpleVolume = nint.Zero;
        }

        if (cachedSessionControl2 != nint.Zero)
        {
            try
            {
                UnknownRelease(cachedSessionControl2);
            }
            catch
            {
            }

            cachedSessionControl2 = nint.Zero;
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        InvalidateVolumeCache();
        ClearCachedSession();
    }

    public bool SetVolume(string? sourceAppUserModelId, float volumePercent)
    {
        InvalidateVolumeCache();
        ClearCachedSession();
        var scalar = Math.Clamp(volumePercent, 0f, 100f) / 100f;
        try
        {
            if (TryUpdateApplicationSessions(sourceAppUserModelId, simpleVolume =>
                {
                    var context = Guid.Empty;
                    if (SimpleAudioVolumeSetMasterVolume(simpleVolume, scalar, &context) < 0)
                    {
                        return false;
                    }

                    // Changing the Windows volume also lifts a mute, matching
                    // the behaviour of the normal Windows volume flyout.
                    var unmuteContext = Guid.Empty;
                    SimpleAudioVolumeSetMute(simpleVolume, 0, &unmuteContext);
                    return true;
                }))
            {
                if (systemMutedByFallback)
                {
                    systemMutedByFallback = false;
                    _ = TryWithSystemVolume(endpointVolume =>
                    {
                        var unmuteContext = Guid.Empty;
                        return EndpointVolumeSetMute(endpointVolume, 0, &unmuteContext) >= 0;
                    });
                }

                return true;
            }

            var ok = TryWithSystemVolume(endpointVolume =>
            {
                var context = Guid.Empty;
                if (EndpointVolumeSetMasterVolumeLevelScalar(endpointVolume, scalar, &context) < 0)
                {
                    return false;
                }

                var unmuteContext = Guid.Empty;
                EndpointVolumeSetMute(endpointVolume, 0, &unmuteContext);
                return true;
            });
            if (ok)
            {
                systemMutedByFallback = false;
            }

            return ok;
        }
        catch
        {
            return false;
        }
    }

    public bool SetMuted(string? sourceAppUserModelId, bool muted)
    {
        InvalidateVolumeCache();
        ClearCachedSession();
        var muteFlag = muted ? 1 : 0;
        try
        {
            if (TryUpdateApplicationSessions(sourceAppUserModelId, simpleVolume =>
                {
                    var context = Guid.Empty;
                    return SimpleAudioVolumeSetMute(simpleVolume, muteFlag, &context) >= 0;
                }))
            {
                if (systemMutedByFallback && !muted)
                {
                    systemMutedByFallback = false;
                    _ = TryWithSystemVolume(endpointVolume =>
                    {
                        var context = Guid.Empty;
                        return EndpointVolumeSetMute(endpointVolume, 0, &context) >= 0;
                    });
                }

                return true;
            }

            var ok = TryWithSystemVolume(endpointVolume =>
            {
                var context = Guid.Empty;
                return EndpointVolumeSetMute(endpointVolume, muteFlag, &context) >= 0;
            });
            if (ok)
            {
                systemMutedByFallback = muted;
            }

            return ok;
        }
        catch
        {
            return false;
        }
    }

    private readonly record struct SessionCandidate(nint SessionControl2, nint SimpleVolume, int State, float Peak);

    private bool TryReadCachedSessionVolume(string sourceKey, out float percent, out bool muted)
    {
        percent = 0f;
        muted = false;
        if (disposed)
        {
            return false;
        }

        lock (sessionCacheGate)
        {
            if (disposed
                || cachedSessionControl2 == nint.Zero
                || cachedSimpleVolume == nint.Zero
                || !string.Equals(cachedSessionSource, sourceKey, StringComparison.Ordinal))
            {
                return false;
            }

            var now = Environment.TickCount64;
            if (SessionControl2GetState(cachedSessionControl2, out var state) >= 0
                && state != SessionStateExpired)
            {
                var verifyWindow = state == SessionStateActive
                    ? CachedActiveSessionVerifyMs
                    : CachedInactiveSessionVerifyMs;
                if (now - cachedSessionVerifiedTick < verifyWindow
                    && TryReadSimpleVolume(cachedSimpleVolume, out percent, out muted))
                {
                    return true;
                }
            }

            ReleaseCachedSessionLocked();
            return false;
        }
    }

    private void CacheMatchedSession(string sourceKey, nint sessionControl2, nint simpleVolume)
    {
        if (disposed || sessionControl2 == nint.Zero || simpleVolume == nint.Zero)
        {
            return;
        }

        lock (sessionCacheGate)
        {
            if (disposed)
            {
                return;
            }

            ReleaseCachedSessionLocked();
            UnknownAddRef(sessionControl2);
            UnknownAddRef(simpleVolume);
            cachedSessionSource = sourceKey;
            cachedSessionControl2 = sessionControl2;
            cachedSimpleVolume = simpleVolume;
            cachedSessionVerifiedTick = Environment.TickCount64;
        }
    }

    private bool TryReadApplicationVolume(
        string? sourceAppUserModelId,
        out float percent,
        out bool muted)
    {
        percent = 0f;
        muted = false;
        var sourceKey = sourceAppUserModelId ?? string.Empty;
        if (TryReadCachedSessionVolume(sourceKey, out percent, out muted))
        {
            return true;
        }

        var owned = new List<nint>(32);
        var comInitialized = false;
        try
        {
            var candidates = CollectMatchingSessions(sourceAppUserModelId, owned, ref comInitialized, stopAfterDefaultHit: true);
            if (candidates.Count == 0)
            {
                ClearCachedSession();
                return false;
            }

            // Pick the best non-expired matching session:
            // 1. Active session with highest audio peak (so a live stream beats a silent helper).
            // 2. Any other Active session.
            // 3. Inactive session (e.g. paused track).
            var bestIndex = -1;
            var bestState = -1;
            var bestPeak = -1f;
            for (var i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                var isBetter = bestIndex < 0
                    || (c.State == SessionStateActive && bestState != SessionStateActive)
                    || (c.State == bestState && c.Peak > bestPeak + 0.0001f);
                if (isBetter)
                {
                    bestIndex = i;
                    bestState = c.State;
                    bestPeak = c.Peak;
                }
            }

            if (bestIndex >= 0 && TryReadSimpleVolume(candidates[bestIndex].SimpleVolume, out percent, out muted))
            {
                // Only retain raw COM interfaces when the calling thread already owns an initialized
                // MTA apartment (WinRtDispatcher / ThreadPool), never across CoUninitialize().
                if (!comInitialized)
                {
                    CacheMatchedSession(sourceKey, candidates[bestIndex].SessionControl2, candidates[bestIndex].SimpleVolume);
                }

                return true;
            }

            // Fall back to any remaining candidate if the top one failed to read.
            for (var i = 0; i < candidates.Count; i++)
            {
                if (i != bestIndex && TryReadSimpleVolume(candidates[i].SimpleVolume, out percent, out muted))
                {
                    if (!comInitialized)
                    {
                        CacheMatchedSession(sourceKey, candidates[i].SessionControl2, candidates[i].SimpleVolume);
                    }

                    return true;
                }
            }

            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            ReleaseAll(owned);
            if (comInitialized)
            {
                CoUninitialize();
            }
        }
    }

    private bool TryUpdateApplicationSessions(
        string? sourceAppUserModelId,
        Func<nint, bool> updateAction)
    {
        var owned = new List<nint>(32);
        var comInitialized = false;
        try
        {
            var candidates = CollectMatchingSessions(sourceAppUserModelId, owned, ref comInitialized, stopAfterDefaultHit: false);
            if (candidates.Count == 0)
            {
                return false;
            }

            // Update ALL matching non-expired sessions for the player so if the
            // player creates a secondary/replacement stream on track switch,
            // every stream stays synchronized to the requested volume/mute.
            var updatedAny = false;
            foreach (var candidate in candidates)
            {
                if (updateAction(candidate.SimpleVolume))
                {
                    updatedAny = true;
                }
            }

            return updatedAny;
        }
        catch
        {
            return false;
        }
        finally
        {
            ReleaseAll(owned);
            if (comInitialized)
            {
                CoUninitialize();
            }
        }
    }

    private List<SessionCandidate> CollectMatchingSessions(
        string? sourceAppUserModelId,
        List<nint> owned,
        ref bool comInitialized,
        bool stopAfterDefaultHit)
    {
        var candidates = new List<SessionCandidate>(4);
        var sourceLower = (sourceAppUserModelId ?? string.Empty).ToLowerInvariant();
        var enumerator = CreateDeviceEnumerator(ref comInitialized);
        if (enumerator == nint.Zero)
        {
            return candidates;
        }

        owned.Add(enumerator);

        string? defaultId = null;
        if (EnumeratorGetDefaultAudioEndpoint(enumerator, DataFlowRender, RoleMultimedia, out var defaultDevice) >= 0
            && defaultDevice != nint.Zero)
        {
            owned.Add(defaultDevice);
            ScanEndpointSessions(defaultDevice, sourceLower, owned, candidates);
            if (stopAfterDefaultHit && candidates.Any(static c => c.State == SessionStateActive))
            {
                // Fast path: default playback endpoint already has an active matching session,
                // skip enumerating secondary HDMI/monitor/virtual audio endpoints.
                return candidates;
            }

            defaultId = TryGetDeviceId(defaultDevice);
        }

        // Only inspect secondary active render devices when updating all sessions
        // or when the default endpoint had no matching player session.
        if (EnumeratorEnumAudioEndpoints(enumerator, DataFlowRender, DeviceStateActive, out var collection) >= 0
            && collection != nint.Zero)
        {
            owned.Add(collection);
            if (CollectionGetCount(collection, out var deviceCount) >= 0)
            {
                for (uint d = 0; d < deviceCount; d++)
                {
                    if (CollectionItem(collection, d, out var extraDevice) < 0 || extraDevice == nint.Zero)
                    {
                        continue;
                    }

                    owned.Add(extraDevice);
                    if (defaultId is not null)
                    {
                        var extraId = TryGetDeviceId(extraDevice);
                        if (string.Equals(defaultId, extraId, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                    }

                    ScanEndpointSessions(extraDevice, sourceLower, owned, candidates);
                    if (stopAfterDefaultHit && candidates.Count > 0)
                    {
                        return candidates;
                    }
                }
            }
        }

        return candidates;
    }

    private void ScanEndpointSessions(
        nint device,
        string sourceLower,
        List<nint> owned,
        List<SessionCandidate> candidates)
    {
        var mgrIid = IidAudioSessionManager2;
        if (DeviceActivate(device, &mgrIid, ClsCtxAll, nint.Zero, out var sessionManager) < 0
            || sessionManager == nint.Zero)
        {
            return;
        }

        owned.Add(sessionManager);
        if (SessionManagerGetSessionEnumerator(sessionManager, out var sessionEnum) < 0
            || sessionEnum == nint.Zero)
        {
            return;
        }

        owned.Add(sessionEnum);
        if (SessionEnumeratorGetCount(sessionEnum, out var count) < 0 || count <= 0)
        {
            return;
        }

        for (var i = 0; i < count; i++)
        {
            if (SessionEnumeratorGetSession(sessionEnum, i, out var sessionControl) < 0
                || sessionControl == nint.Zero)
            {
                continue;
            }

            owned.Add(sessionControl);

            var ctrl2Iid = IidAudioSessionControl2;
            if (UnknownQueryInterface(sessionControl, &ctrl2Iid, out var sessionControl2) < 0
                || sessionControl2 == nint.Zero)
            {
                continue;
            }

            owned.Add(sessionControl2);

            if (SessionControl2GetState(sessionControl2, out var state) < 0
                || state == SessionStateExpired)
            {
                continue;
            }

            if (SessionControl2GetProcessId(sessionControl2, out var processId) < 0
                || processId == 0
                || !MatchesProcess(processId, sourceLower))
            {
                continue;
            }

            var volIid = IidSimpleAudioVolume;
            if (UnknownQueryInterface(sessionControl, &volIid, out var simpleVolume) < 0
                || simpleVolume == nint.Zero)
            {
                continue;
            }

            owned.Add(simpleVolume);

            var peak = 0f;
            if (state == SessionStateActive)
            {
                var meterIid = IidAudioMeterInformation;
                if (UnknownQueryInterface(sessionControl, &meterIid, out var meter) >= 0
                    && meter != nint.Zero)
                {
                    owned.Add(meter);
                    if (AudioMeterGetPeakValue(meter, out var measuredPeak) >= 0)
                    {
                        peak = measuredPeak;
                    }
                }
            }

            candidates.Add(new SessionCandidate(sessionControl2, simpleVolume, state, peak));
        }
    }

    private static bool TryReadSystemVolume(out float percent, out bool muted)
    {
        var readPercent = 0f;
        var readMuted = false;
        var ok = TryWithSystemVolume(endpointVolume =>
        {
            if (EndpointVolumeGetMasterVolumeLevelScalar(endpointVolume, out var level) < 0)
            {
                return false;
            }

            readMuted = EndpointVolumeGetMute(endpointVolume, out var muteFlag) >= 0 && muteFlag != 0;
            readPercent = Math.Clamp(level, 0f, 1f) * 100f;
            return true;
        });

        percent = readPercent;
        muted = readMuted;
        return ok;
    }

    private static bool TryWithSystemVolume(Func<nint, bool> action)
    {
        var owned = new List<nint>();
        var comInitialized = false;
        try
        {
            var enumerator = CreateDeviceEnumerator(ref comInitialized);
            if (enumerator == nint.Zero)
            {
                return false;
            }

            owned.Add(enumerator);
            if (EnumeratorGetDefaultAudioEndpoint(enumerator, DataFlowRender, RoleMultimedia, out var device) < 0
                || device == nint.Zero)
            {
                return false;
            }

            owned.Add(device);
            var iid = IidAudioEndpointVolume;
            if (DeviceActivate(device, &iid, ClsCtxAll, nint.Zero, out var endpointVolume) < 0
                || endpointVolume == nint.Zero)
            {
                return false;
            }

            owned.Add(endpointVolume);
            return action(endpointVolume);
        }
        catch
        {
            return false;
        }
        finally
        {
            ReleaseAll(owned);
            if (comInitialized)
            {
                CoUninitialize();
            }
        }
    }

    private static nint CreateDeviceEnumerator(ref bool comInitialized)
    {
        var hr = CoCreateInstance(
            in ClsidMMDeviceEnumerator,
            nint.Zero,
            ClsCtxAll,
            in IidMMDeviceEnumerator,
            out var enumerator);
        if (hr == CoENotInitialized)
        {
            var initHr = CoInitializeEx(nint.Zero, CoInitMultithreaded);
            if (initHr >= 0)
            {
                comInitialized = true;
            }

            hr = CoCreateInstance(
                in ClsidMMDeviceEnumerator,
                nint.Zero,
                ClsCtxAll,
                in IidMMDeviceEnumerator,
                out enumerator);
        }

        return hr >= 0 ? enumerator : nint.Zero;
    }

    private static bool TryReadSimpleVolume(nint simpleVolume, out float percent, out bool muted)
    {
        if (SimpleAudioVolumeGetMasterVolume(simpleVolume, out var level) < 0)
        {
            percent = 0f;
            muted = false;
            return false;
        }

        muted = SimpleAudioVolumeGetMute(simpleVolume, out var muteFlag) >= 0 && muteFlag != 0;
        percent = Math.Clamp(level, 0f, 1f) * 100f;
        return true;
    }

    private static string? TryGetDeviceId(nint device)
    {
        if (DeviceGetId(device, out var ptr) < 0 || ptr == nint.Zero)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUni(ptr);
        }
        finally
        {
            Marshal.FreeCoTaskMem(ptr);
        }
    }

    private static void ReleaseAll(List<nint> owned)
    {
        for (var i = owned.Count - 1; i >= 0; i--)
        {
            var ptr = owned[i];
            if (ptr != nint.Zero)
            {
                try
                {
                    UnknownRelease(ptr);
                }
                catch
                {
                }
            }
        }
    }

    // --- Raw COM vtable dispatch helpers (Windows CoreAudio SDK ABI) ---

    private static nint VTableSlot(nint comPtr, int index) =>
        (*(nint**)comPtr)[index];

    private static int UnknownQueryInterface(nint ptr, Guid* riid, out nint ppv)
    {
        nint result = nint.Zero;
        var hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)VTableSlot(ptr, 0))(ptr, riid, &result);
        ppv = result;
        return hr;
    }

    private static uint UnknownAddRef(nint ptr) =>
        ((delegate* unmanaged[Stdcall]<nint, uint>)VTableSlot(ptr, 1))(ptr);

    private static uint UnknownRelease(nint ptr) =>
        ((delegate* unmanaged[Stdcall]<nint, uint>)VTableSlot(ptr, 2))(ptr);

    private static int EnumeratorEnumAudioEndpoints(nint ptr, int dataFlow, uint stateMask, out nint collection)
    {
        nint result = nint.Zero;
        var hr = ((delegate* unmanaged[Stdcall]<nint, int, uint, nint*, int>)VTableSlot(ptr, 3))(ptr, dataFlow, stateMask, &result);
        collection = result;
        return hr;
    }

    private static int EnumeratorGetDefaultAudioEndpoint(nint ptr, int dataFlow, int role, out nint device)
    {
        nint result = nint.Zero;
        var hr = ((delegate* unmanaged[Stdcall]<nint, int, int, nint*, int>)VTableSlot(ptr, 4))(ptr, dataFlow, role, &result);
        device = result;
        return hr;
    }

    private static int CollectionGetCount(nint ptr, out uint count)
    {
        uint result = 0;
        var hr = ((delegate* unmanaged[Stdcall]<nint, uint*, int>)VTableSlot(ptr, 3))(ptr, &result);
        count = result;
        return hr;
    }

    private static int CollectionItem(nint ptr, uint index, out nint device)
    {
        nint result = nint.Zero;
        var hr = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)VTableSlot(ptr, 4))(ptr, index, &result);
        device = result;
        return hr;
    }

    private static int DeviceActivate(nint ptr, Guid* iid, uint clsCtx, nint activationParams, out nint iface)
    {
        nint result = nint.Zero;
        var hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, uint, nint, nint*, int>)VTableSlot(ptr, 3))(ptr, iid, clsCtx, activationParams, &result);
        iface = result;
        return hr;
    }

    private static int DeviceGetId(nint ptr, out nint idPtr)
    {
        nint result = nint.Zero;
        var hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)VTableSlot(ptr, 5))(ptr, &result);
        idPtr = result;
        return hr;
    }

    private static int SessionManagerGetSessionEnumerator(nint ptr, out nint sessionEnum)
    {
        nint result = nint.Zero;
        var hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)VTableSlot(ptr, 5))(ptr, &result);
        sessionEnum = result;
        return hr;
    }

    private static int SessionEnumeratorGetCount(nint ptr, out int count)
    {
        int result = 0;
        var hr = ((delegate* unmanaged[Stdcall]<nint, int*, int>)VTableSlot(ptr, 3))(ptr, &result);
        count = result;
        return hr;
    }

    private static int SessionEnumeratorGetSession(nint ptr, int index, out nint sessionControl)
    {
        nint result = nint.Zero;
        var hr = ((delegate* unmanaged[Stdcall]<nint, int, nint*, int>)VTableSlot(ptr, 4))(ptr, index, &result);
        sessionControl = result;
        return hr;
    }

    private static int SessionControl2GetState(nint ptr, out int state)
    {
        int result = -1;
        var hr = ((delegate* unmanaged[Stdcall]<nint, int*, int>)VTableSlot(ptr, 3))(ptr, &result);
        state = result;
        return hr;
    }

    private static int SessionControl2GetProcessId(nint ptr, out uint processId)
    {
        uint result = 0;
        var hr = ((delegate* unmanaged[Stdcall]<nint, uint*, int>)VTableSlot(ptr, 14))(ptr, &result);
        processId = result;
        return hr;
    }

    private static int SimpleAudioVolumeSetMasterVolume(nint ptr, float level, Guid* eventContext) =>
        ((delegate* unmanaged[Stdcall]<nint, float, Guid*, int>)VTableSlot(ptr, 3))(ptr, level, eventContext);

    private static int SimpleAudioVolumeGetMasterVolume(nint ptr, out float level)
    {
        float result = 0f;
        var hr = ((delegate* unmanaged[Stdcall]<nint, float*, int>)VTableSlot(ptr, 4))(ptr, &result);
        level = result;
        return hr;
    }

    private static int SimpleAudioVolumeSetMute(nint ptr, int muted, Guid* eventContext) =>
        ((delegate* unmanaged[Stdcall]<nint, int, Guid*, int>)VTableSlot(ptr, 5))(ptr, muted, eventContext);

    private static int SimpleAudioVolumeGetMute(nint ptr, out int muted)
    {
        int result = 0;
        var hr = ((delegate* unmanaged[Stdcall]<nint, int*, int>)VTableSlot(ptr, 6))(ptr, &result);
        muted = result;
        return hr;
    }

    private static int AudioMeterGetPeakValue(nint ptr, out float peak)
    {
        float result = 0f;
        var hr = ((delegate* unmanaged[Stdcall]<nint, float*, int>)VTableSlot(ptr, 3))(ptr, &result);
        peak = result;
        return hr;
    }

    private static int EndpointVolumeSetMasterVolumeLevelScalar(nint ptr, float level, Guid* eventContext) =>
        ((delegate* unmanaged[Stdcall]<nint, float, Guid*, int>)VTableSlot(ptr, 7))(ptr, level, eventContext);

    private static int EndpointVolumeGetMasterVolumeLevelScalar(nint ptr, out float level)
    {
        float result = 0f;
        var hr = ((delegate* unmanaged[Stdcall]<nint, float*, int>)VTableSlot(ptr, 9))(ptr, &result);
        level = result;
        return hr;
    }

    private static int EndpointVolumeSetMute(nint ptr, int muted, Guid* eventContext) =>
        ((delegate* unmanaged[Stdcall]<nint, int, Guid*, int>)VTableSlot(ptr, 14))(ptr, muted, eventContext);

    private static int EndpointVolumeGetMute(nint ptr, out int muted)
    {
        int result = 0;
        var hr = ((delegate* unmanaged[Stdcall]<nint, int*, int>)VTableSlot(ptr, 15))(ptr, &result);
        muted = result;
        return hr;
    }

    private static readonly HashSet<string> GenericAumidTokens = new(StringComparer.Ordinal)
    {
        "app", "exe", "com", "org", "net", "inc", "corp", "ltd", "microsoft", "windows", "client", "desktop",
        "win", "gui", "x64", "x86",
    };

    private string? TryGetProcessNameLower(uint processId)
    {
        var now = Environment.TickCount64;
        if (pidNameCache.TryGetValue(processId, out var cached) && now < cached.ExpireTick)
        {
            return cached.Name.Length > 0 ? cached.Name : null;
        }

        if (pidNameCache.Count > 128)
        {
            pidNameCache.Clear();
        }

        // Use lightweight QueryFullProcessImageNameW instead of Process.GetProcessById().ProcessName,
        // avoiding full-system NtQuerySystemInformation(SystemProcessInformation) snapshots.
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (handle == nint.Zero)
        {
            pidNameCache[processId] = (string.Empty, now + 4_000);
            return null;
        }

        try
        {
            char* buffer = stackalloc char[1024];
            uint len = 1024;
            if (!QueryFullProcessImageNameW(handle, 0, buffer, ref len) || len == 0)
            {
                pidNameCache[processId] = (string.Empty, now + 4_000);
                return null;
            }

            var fullPath = new ReadOnlySpan<char>(buffer, (int)len);
            var slash = fullPath.LastIndexOfAny('\\', '/');
            var fileName = slash >= 0 ? fullPath[(slash + 1)..] : fullPath;
            if (fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                fileName = fileName[..^4];
            }

            var lower = fileName.ToString().ToLowerInvariant();
            pidNameCache[processId] = (lower, now + PidNameCacheTtlMs);
            return lower;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private bool MatchesProcess(uint processId, string source)
    {
        try
        {
            var processName = TryGetProcessNameLower(processId);
            if (string.IsNullOrEmpty(processName))
            {
                return false;
            }

            if (source.Contains("cloudmusic") || source.Contains("netease") || source.Contains("网易云"))
            {
                return processName.Contains("cloudmusic") || processName.Contains("netease");
            }

            if (source.Contains("spotify"))
            {
                return processName.Contains("spotify");
            }

            if (source.Contains("qqmusic"))
            {
                return processName.Contains("qqmusic");
            }

            if (source.Contains("kugou"))
            {
                return processName.Contains("kugou");
            }

            if (source.Contains("microsoftedge") || source.Contains("msedge"))
            {
                return processName.Contains("msedge");
            }

            if (source.Contains("zunemusic"))
            {
                return processName.Contains("mediaplayer") || processName.Contains("music.ui") || processName.Contains("zunemusic");
            }

            if (GenericAumidTokens.Contains(processName))
            {
                return false;
            }

            // Handle both win32 paths/names and packaged MSIX/UWP AUMIDs
            // (e.g. "AppleInc.AppleMusicWin_nzyj5cx40ttqa!App").
            var packagePart = source;
            var bangIdx = packagePart.IndexOf('!');
            var appTail = bangIdx >= 0 ? packagePart[(bangIdx + 1)..] : string.Empty;
            if (bangIdx >= 0)
            {
                packagePart = packagePart[..bangIdx];
            }

            var underscoreIdx = packagePart.IndexOf('_');
            if (underscoreIdx > 0)
            {
                packagePart = packagePart[..underscoreIdx];
            }

            if (bangIdx < 0)
            {
                var sourceName = Path.GetFileNameWithoutExtension(source);
                if (sourceName.Length >= 3
                    && !GenericAumidTokens.Contains(sourceName)
                    && (processName.Contains(sourceName) || (processName.Length >= 4 && sourceName.Contains(processName))))
                {
                    return true;
                }

                // For Win32 full paths, do not split parent directory names into generic tokens.
                if (source.IndexOfAny(['\\', '/']) >= 0)
                {
                    return false;
                }
            }

            foreach (var rawToken in (packagePart + "." + appTail).Split(['.', '/', '\\', '-'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (rawToken.Length < 3 || GenericAumidTokens.Contains(rawToken))
                {
                    continue;
                }

                if (processName.Length >= 3 && (processName.Contains(rawToken) || (processName.Length >= 4 && rawToken.Contains(processName))))
                {
                    return true;
                }
            }

            return false;
        }
        catch
        {
            return false;
        }
    }
}
