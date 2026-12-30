namespace BetterMusicControl.Services;

// Mode commands and refreshes are serialized by the session controller.
internal sealed class PlaybackModeFeedback
{
    private string source = "";
    private string requested = "";
    private long until;

    public void Set(string player, string mode, long expiresAt)
    {
        source = player;
        requested = mode;
        until = expiresAt;
    }

    public void Reset() => requested = "";

    public string Resolve(string player, string observed, long now, bool standby = false)
    {
        if (requested.Length == 0) return observed;
        if (!string.Equals(source, player, StringComparison.OrdinalIgnoreCase)
            || now >= until || (!standby && requested == observed))
        {
            Reset();
            return observed;
        }

        return standby || observed.Length > 0 ? requested : observed;
    }
}
