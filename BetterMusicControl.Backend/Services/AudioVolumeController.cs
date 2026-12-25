using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BetterMusicControl.Services;

/// <summary>
/// Minimal Core Audio interop for the current player's per-application volume.
/// Falls back to the default multimedia endpoint volume when a process session
/// cannot be matched (for example package-hosted players).
/// </summary>
internal sealed class AudioVolumeController
{
    private enum EDataFlow
    {
        eRender,
        eCapture,
        eAll,
    }

    private enum ERole
    {
        eConsole,
        eMultimedia,
        eCommunications,
    }

    [Flags]
    private enum CLSCTX : uint
    {
        CLSCTX_ALL = 0x17,
    }

    private const uint DeviceStateActive = 0x00000001u;

    [ComImport]
    [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumerator
    {
    }

    [ComImport]
    [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig]
        int GetCount(out uint pcDevices);

        [PreserveSig]
        int Item(uint nDevice, out IMMDevice ppDevice);
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(EDataFlow dataFlow, uint dwStateMask, out IMMDeviceCollection ppDevices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice ppEndpoint);

        [PreserveSig]
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);

        [PreserveSig]
        int RegisterEndpointNotificationCallback(nint pClient);

        [PreserveSig]
        int UnregisterEndpointNotificationCallback(nint pClient);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, CLSCTX dwClsCtx, nint pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);

        [PreserveSig]
        int OpenPropertyStore(uint stgmAccess, out nint ppProperties);

        [PreserveSig]
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);

        [PreserveSig]
        int GetState(out uint pdwState);
    }

    [ComImport]
    [Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig]
        int GetAudioSessionControl(nint audioSessionGuid, uint streamFlags, out nint sessionControl);

        [PreserveSig]
        int GetSimpleAudioVolume(nint audioSessionGuid, uint streamFlags, out ISimpleAudioVolume audioVolume);

        [PreserveSig]
        int GetSessionEnumerator(out IAudioSessionEnumerator sessionEnum);

        [PreserveSig]
        int RegisterSessionNotification(nint sessionNotification);

        [PreserveSig]
        int UnregisterSessionNotification(nint sessionNotification);

        [PreserveSig]
        int RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string sessionId, nint duckNotification);

        [PreserveSig]
        int UnregisterDuckNotification(nint duckNotification);
    }

    [ComImport]
    [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig]
        int GetCount(out int sessionCount);

        [PreserveSig]
        int GetSession(int sessionCount, out IAudioSessionControl2 session);
    }

    [ComImport]
    [Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        [PreserveSig]
        int GetState(out int state);

        [PreserveSig]
        int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string displayName);

        [PreserveSig]
        int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string displayName, ref Guid eventContext);

        [PreserveSig]
        int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string iconPath);

        [PreserveSig]
        int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string iconPath, ref Guid eventContext);

        [PreserveSig]
        int GetGroupingParam(out Guid groupingId);

        [PreserveSig]
        int SetGroupingParam(ref Guid groupingId, ref Guid eventContext);

        [PreserveSig]
        int RegisterAudioSessionNotification(nint newNotifications);

        [PreserveSig]
        int UnregisterAudioSessionNotification(nint newNotifications);

        [PreserveSig]
        int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string retVal);

        [PreserveSig]
        int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string retVal);

        [PreserveSig]
        int GetProcessId(out uint retVal);

        [PreserveSig]
        int IsSystemSoundsSession();

        [PreserveSig]
        int SetDuckingPreference(bool optOut);
    }

    [ComImport]
    [Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        [PreserveSig]
        int SetMasterVolume(float level, ref Guid eventContext);

        [PreserveSig]
        int GetMasterVolume(out float level);

        [PreserveSig]
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool isMuted, ref Guid eventContext);

        [PreserveSig]
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool isMuted);
    }

    [ComImport]
    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig]
        int RegisterControlChangeNotify(nint notify);

        [PreserveSig]
        int UnregisterControlChangeNotify(nint notify);

        [PreserveSig]
        int GetChannelCount(out uint channelCount);

        [PreserveSig]
        int SetMasterVolumeLevel(float levelDb, ref Guid eventContext);

        [PreserveSig]
        int SetMasterVolumeLevelScalar(float level, ref Guid eventContext);

        [PreserveSig]
        int GetMasterVolumeLevel(out float levelDb);

        [PreserveSig]
        int GetMasterVolumeLevelScalar(out float level);

        [PreserveSig]
        int SetChannelVolumeLevel(uint channelNumber, float levelDb, ref Guid eventContext);

        [PreserveSig]
        int SetChannelVolumeLevelScalar(uint channelNumber, float level, ref Guid eventContext);

        [PreserveSig]
        int GetChannelVolumeLevel(uint channelNumber, out float levelDb);

        [PreserveSig]
        int GetChannelVolumeLevelScalar(uint channelNumber, out float level);

        [PreserveSig]
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool isMuted, ref Guid eventContext);

        [PreserveSig]
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool isMuted);

        [PreserveSig]
        int GetVolumeStepInfo(out uint step, out uint stepCount);

        [PreserveSig]
        int VolumeStepUp(ref Guid eventContext);

        [PreserveSig]
        int VolumeStepDown(ref Guid eventContext);

        [PreserveSig]
        int QueryHardwareSupport(out uint hardwareSupportMask);

        [PreserveSig]
        int GetVolumeRange(out float volumeMinDb, out float volumeMaxDb, out float volumeIncrementDb);
    }

    public (float Percent, bool IsMuted)? GetVolume(string? sourceAppUserModelId)
    {
        try
        {
            var observedVolume = 0f;
            var observedMute = false;
            if (TryWithApplicationSession(sourceAppUserModelId, volume =>
                {
                    if (volume.GetMasterVolume(out var level) < 0)
                    {
                        return false;
                    }

                    observedMute = volume.GetMute(out var muted) >= 0 && muted;
                    observedVolume = Math.Clamp(level, 0f, 1f) * 100f;
                    return true;
                }))
            {
                return (observedVolume, observedMute);
            }

            if (TryWithSystemVolume(volume =>
                {
                    if (volume.GetMasterVolumeLevelScalar(out var level) < 0)
                    {
                        return false;
                    }

                    observedMute = volume.GetMute(out var muted) >= 0 && muted;
                    observedVolume = Math.Clamp(level, 0f, 1f) * 100f;
                    return true;
                }))
            {
                return (observedVolume, observedMute);
            }
        }
        catch
        {
        }

        return null;
    }

    public bool SetVolume(string? sourceAppUserModelId, float volumePercent)
    {
        var scalar = Math.Clamp(volumePercent, 0f, 100f) / 100f;
        try
        {
            if (TryWithApplicationSession(sourceAppUserModelId, volume =>
                {
                    var context = Guid.Empty;
                    if (volume.SetMasterVolume(scalar, ref context) < 0)
                    {
                        return false;
                    }

                    // Changing the Windows volume also lifts a mute, matching
                    // the behaviour of the normal Windows volume flyout.
                    var unmuteContext = Guid.Empty;
                    volume.SetMute(false, ref unmuteContext);
                    return true;
                }))
            {
                return true;
            }

            return TryWithSystemVolume(volume =>
            {
                var context = Guid.Empty;
                if (volume.SetMasterVolumeLevelScalar(scalar, ref context) < 0)
                {
                    return false;
                }

                var unmuteContext = Guid.Empty;
                volume.SetMute(false, ref unmuteContext);
                return true;
            });
        }
        catch
        {
            return false;
        }
    }

    public bool SetMuted(string? sourceAppUserModelId, bool muted)
    {
        try
        {
            if (TryWithApplicationSession(sourceAppUserModelId, volume =>
                {
                    var context = Guid.Empty;
                    return volume.SetMute(muted, ref context) >= 0;
                }))
            {
                return true;
            }

            return TryWithSystemVolume(volume =>
            {
                var context = Guid.Empty;
                return volume.SetMute(muted, ref context) >= 0;
            });
        }
        catch
        {
            return false;
        }
    }

    private static bool TryWithApplicationSession(string? sourceAppUserModelId, Func<ISimpleAudioVolume, bool> action)
    {
        var owned = new List<object>();
        try
        {
            var enumeratorObject = new MMDeviceEnumerator();
            owned.Add(enumeratorObject);
            var enumerator = (IMMDeviceEnumerator)enumeratorObject;

            var endpoints = new List<IMMDevice>();
            string? defaultId = null;
            if (enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out var defaultDevice) >= 0
                && defaultDevice is not null)
            {
                owned.Add(defaultDevice);
                endpoints.Add(defaultDevice);
                if (defaultDevice.GetId(out var id) >= 0)
                {
                    defaultId = id;
                }
            }

            // Also inspect secondary active render devices in case the player is routed
            // to headphones/virtual cable in Windows per-app audio settings.
            if (enumerator.EnumAudioEndpoints(EDataFlow.eRender, DeviceStateActive, out var collection) >= 0
                && collection is not null)
            {
                owned.Add(collection);
                if (collection.GetCount(out var deviceCount) >= 0)
                {
                    for (uint d = 0; d < deviceCount; d++)
                    {
                        if (collection.Item(d, out var extraDevice) < 0 || extraDevice is null)
                        {
                            continue;
                        }

                        owned.Add(extraDevice);
                        if (defaultId is not null
                            && extraDevice.GetId(out var extraId) >= 0
                            && string.Equals(defaultId, extraId, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        endpoints.Add(extraDevice);
                    }
                }
            }

            var candidates = new List<IAudioSessionControl2>();
            foreach (var device in endpoints)
            {
                var iid = typeof(IAudioSessionManager2).GUID;
                if (device.Activate(ref iid, CLSCTX.CLSCTX_ALL, 0, out var managerObject) < 0
                    || managerObject is not IAudioSessionManager2 manager)
                {
                    continue;
                }

                owned.Add(managerObject);
                if (manager.GetSessionEnumerator(out var sessions) < 0
                    || sessions is null)
                {
                    continue;
                }

                owned.Add(sessions);
                if (sessions.GetCount(out var count) < 0 || count <= 0)
                {
                    continue;
                }

                for (var i = 0; i < count; i++)
                {
                    if (sessions.GetSession(i, out var session) < 0 || session is null)
                    {
                        continue;
                    }

                    owned.Add(session);
                    if (session.GetProcessId(out var processId) < 0
                        || processId == 0
                        || !MatchesProcess(processId, sourceAppUserModelId))
                    {
                        continue;
                    }

                    candidates.Add(session);
                }
            }

            // Prefer an active audio session; fall back to any matching one.
            for (var pass = 0; pass < 2; pass++)
            {
                foreach (var session in candidates)
                {
                    if (session.GetState(out var state) < 0)
                    {
                        state = -1;
                    }

                    if ((pass == 0 && state != 1) || (pass == 1 && state == 1))
                    {
                        continue;
                    }

                    if (session is not ISimpleAudioVolume volume)
                    {
                        continue;
                    }

                    if (action(volume))
                    {
                        return true;
                    }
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
            ReleaseOwned(owned);
        }
    }

    private static bool TryWithSystemVolume(Func<IAudioEndpointVolume, bool> action)
    {
        var owned = new List<object>();
        try
        {
            var enumerator = new MMDeviceEnumerator();
            owned.Add(enumerator);
            if (((IMMDeviceEnumerator)enumerator).GetDefaultAudioEndpoint(
                    EDataFlow.eRender,
                    ERole.eMultimedia,
                    out var device) < 0
                || device is null)
            {
                return false;
            }

            owned.Add(device);
            var iid = typeof(IAudioEndpointVolume).GUID;
            if (device.Activate(ref iid, CLSCTX.CLSCTX_ALL, 0, out var volumeObject) < 0
                || volumeObject is not IAudioEndpointVolume volume)
            {
                return false;
            }

            owned.Add(volumeObject);
            return action(volume);
        }
        catch
        {
            return false;
        }
        finally
        {
            ReleaseOwned(owned);
        }
    }

    private static readonly HashSet<string> GenericAumidTokens = new(StringComparer.Ordinal)
    {
        "app", "exe", "com", "org", "net", "inc", "corp", "ltd", "microsoft", "windows", "client", "desktop",
    };

    private static bool MatchesProcess(uint processId, string? sourceAppUserModelId)
    {
        try
        {
            using var process = Process.GetProcessById((int)processId);
            var processName = process.ProcessName.ToLowerInvariant();
            var source = (sourceAppUserModelId ?? string.Empty).ToLowerInvariant();

            if (source.Contains("cloudmusic") || source.Contains("netease"))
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

            if (source.Contains("zunemusic"))
            {
                return processName.Contains("mediaplayer") || processName.Contains("music.ui") || processName.Contains("zunemusic");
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
                    && (processName.Contains(sourceName) || sourceName.Contains(processName)))
                {
                    return true;
                }
            }

            foreach (var rawToken in (packagePart + "." + appTail).Split(['.', '/', '\\', '-'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (rawToken.Length < 4 || GenericAumidTokens.Contains(rawToken))
                {
                    continue;
                }

                if (processName.Length >= 3 && (processName.Contains(rawToken) || rawToken.Contains(processName)))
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

    private static void ReleaseOwned(List<object> owned)
    {
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        for (var i = owned.Count - 1; i >= 0; i--)
        {
            var item = owned[i];
            if (!seen.Add(item) || !Marshal.IsComObject(item))
            {
                continue;
            }

            try
            {
                Marshal.ReleaseComObject(item);
            }
            catch
            {
            }
        }
    }
}
