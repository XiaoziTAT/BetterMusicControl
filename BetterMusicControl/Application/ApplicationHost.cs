using Dalamud.Plugin.Services;

namespace BetterMusicControl;

// Services are created before LoadAsync. Resolve the live backend/configuration only when used.
internal sealed record ApplicationHost(
    Func<BackendClient?> GetBackend,
    Func<Configuration> GetConfig,
    Func<bool> IsDisposed,
    Action<Action> RunOnMainThread,
    Action RequestRefresh,
    Action<string> Chat,
    Action<string> ChatError,
    IPluginLog Log);
