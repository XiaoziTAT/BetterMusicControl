using BetterMusicControl.Core;

namespace BetterMusicControl.Services;

// Owned by one request. No raw response, URI, track information or exception
// text may escape to the diagnostics shown and copied by the frontend.
internal sealed class QqLyricsDiagnostics(int attempt)
{
    private readonly long started = Environment.TickCount64;
    public QqLyricRoute Route { get; set; }
    public int Candidates { get; set; }
    public QqLyricStatus? Failure { get; private set; }
    public void Fail(QqLyricStatus reason)
    {
        if (reason == QqLyricStatus.Ambiguous || Failure is null) Failure = reason;
    }

    public QqLyricDiagnostics Snapshot(QqLyricStatus status) =>
        new(status, Route, attempt, (int)Math.Clamp(Environment.TickCount64 - started, 0, int.MaxValue),
            Candidates, PrimaryFailure: Failure != status ? Failure : null);
}
