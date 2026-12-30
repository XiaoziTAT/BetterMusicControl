using System.Text.Json;
using BetterMusicControl.Core;

namespace BetterMusicControl.Services;
internal sealed class SessionHistory
{
    private readonly object historyGate = new();
    private readonly List<PlaylistItem> sessionHistory = [];
    private readonly string historyFilePath;
    private string sessionHistorySource = string.Empty;
    private int sessionHistoryIndex = -1;
    public SessionHistory(string cacheDirectory)
    {
        historyFilePath = Path.Combine(cacheDirectory, "session-history.json");
        LoadSessionHistory();
    }

    public PlaylistSnapshot? GetPlaylist(MediaSnapshot snap)
    {
        lock (historyGate)
        {
            if (sessionHistory.Count == 0
                || !string.Equals(sessionHistorySource, snap.SourceAppUserModelId, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return new PlaylistSnapshot
            {
                PlaylistName = $"{snap.SourceDisplayName} 播放记录",
                Items = sessionHistory.ToList(),
                CurrentIndex = Math.Clamp(sessionHistoryIndex, -1, sessionHistory.Count - 1),
            };
        }
    }

    public bool TryGetDelta(int targetIndex, out int delta)
    {
        lock (historyGate)
        {
            delta = targetIndex - sessionHistoryIndex;
            return targetIndex >= 0 && targetIndex < sessionHistory.Count;
        }
    }

    private sealed class PersistedSessionHistory
    {
        public string Source { get; set; } = string.Empty;
        public int CurrentIndex { get; set; } = -1;
        public List<PlaylistItem> Items { get; set; } = [];
    }

    private void LoadSessionHistory()
    {
        try
        {
            if (!File.Exists(historyFilePath))
            {
                return;
            }

            var json = File.ReadAllText(historyFilePath);
            var loaded = JsonSerializer.Deserialize<PersistedSessionHistory>(json);
            if (loaded is null || loaded.Items.Count == 0 || string.IsNullOrWhiteSpace(loaded.Source))
            {
                return;
            }

            lock (historyGate)
            {
                sessionHistorySource = loaded.Source;
                sessionHistory.Clear();
                for (var i = 0; i < loaded.Items.Count && i < 100; i++)
                {
                    var item = loaded.Items[i];
                    if (!string.IsNullOrWhiteSpace(item.Title))
                    {
                        sessionHistory.Add(new PlaylistItem("hist:" + sessionHistory.Count, item.Title, item.Artist ?? string.Empty));
                    }
                }

                sessionHistoryIndex = sessionHistory.Count > 0
                    ? Math.Clamp(loaded.CurrentIndex, 0, sessionHistory.Count - 1)
                    : -1;
            }
        }
        catch
        {
        }
    }

    private void SaveSessionHistoryUnlocked()
    {
        try
        {
            var payload = new PersistedSessionHistory
            {
                Source = sessionHistorySource,
                CurrentIndex = sessionHistoryIndex,
                Items = sessionHistory.ToList(),
            };
            var json = JsonSerializer.Serialize(payload);
            var temp = historyFilePath + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, historyFilePath, overwrite: true);
        }
        catch
        {
        }
    }

    public void Record(string sourceId, string title, string artist)
    {
        lock (historyGate)
        {
            if (!string.Equals(sessionHistorySource, sourceId, StringComparison.OrdinalIgnoreCase))
            {
                sessionHistory.Clear();
                sessionHistorySource = sourceId;
                sessionHistoryIndex = -1;
            }

            var displayArtist = string.IsNullOrWhiteSpace(artist) ? "未知歌手" : artist;
            if (sessionHistoryIndex >= 0
                && sessionHistoryIndex < sessionHistory.Count
                && string.Equals(sessionHistory[sessionHistoryIndex].Title, title, StringComparison.OrdinalIgnoreCase)
                && string.Equals(sessionHistory[sessionHistoryIndex].Artist, displayArtist, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // If the user navigated back/forward to an existing entry in the
            // history list, move the current pointer instead of duplicating it.
            for (var i = sessionHistory.Count - 1; i >= 0; i--)
            {
                if (string.Equals(sessionHistory[i].Title, title, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(sessionHistory[i].Artist, displayArtist, StringComparison.OrdinalIgnoreCase))
                {
                    sessionHistoryIndex = i;
                    SaveSessionHistoryUnlocked();
                    return;
                }
            }

            const int maxHistory = 100;
            if (sessionHistory.Count >= maxHistory)
            {
                sessionHistory.RemoveAt(0);
                for (var i = 0; i < sessionHistory.Count; i++)
                {
                    sessionHistory[i] = sessionHistory[i] with { Id = "hist:" + i };
                }
            }

            var nextIndex = sessionHistory.Count;
            sessionHistory.Add(new PlaylistItem("hist:" + nextIndex, title, displayArtist));
            sessionHistoryIndex = nextIndex;
            SaveSessionHistoryUnlocked();
        }
    }
}
