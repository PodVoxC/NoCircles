using System.IO;
using System.Text.Json;

namespace OsuMusicPlayer.Services;

public sealed class CustomPlaylist
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public List<string> TrackKeys { get; set; } = new();
}

public sealed class UserDataState
{
    public List<string> Favorites { get; set; } = new();
    public List<CustomPlaylist> Playlists { get; set; } = new();
    public List<string> Recent { get; set; } = new();
}

public sealed class UserDataService
{
    private readonly string _filePath;
    private readonly object _lock = new();
    private UserDataState _state;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public UserDataService(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        _filePath = Path.Combine(dataDir, "user-data.json");
        _state = Load();
    }

    private UserDataState Load()
    {
        try
        {
            if (File.Exists(_filePath))
            {
                var json = File.ReadAllText(_filePath);
                var loaded = JsonSerializer.Deserialize<UserDataState>(json, JsonOpts);
                if (loaded != null) return loaded;
            }
        }
        catch { }
        return new UserDataState();
    }

    private void SaveUnsafe()
    {
        try
        {
            var json = JsonSerializer.Serialize(_state, JsonOpts);
            File.WriteAllText(_filePath, json);
        }
        catch { }
    }

    public UserDataState GetState()
    {
        lock (_lock) return _state;
    }

    public bool ToggleFavorite(string trackKey)
    {
        lock (_lock)
        {
            int idx = _state.Favorites.FindIndex(k => k.Equals(trackKey, StringComparison.OrdinalIgnoreCase));
            bool added;
            if (idx >= 0)
            {
                _state.Favorites.RemoveAt(idx);
                added = false;
            }
            else
            {
                _state.Favorites.Insert(0, trackKey);
                added = true;
            }
            SaveUnsafe();
            return added;
        }
    }

    public void RecordRecent(string trackKey)
    {
        lock (_lock)
        {
            _state.Recent.RemoveAll(k => k.Equals(trackKey, StringComparison.OrdinalIgnoreCase));
            _state.Recent.Insert(0, trackKey);
            if (_state.Recent.Count > 150)
                _state.Recent.RemoveRange(150, _state.Recent.Count - 150);
            SaveUnsafe();
        }
    }

    public CustomPlaylist CreatePlaylist(string name)
    {
        lock (_lock)
        {
            var pl = new CustomPlaylist
            {
                Id = Guid.NewGuid().ToString("N")[..10],
                Name = string.IsNullOrWhiteSpace(name) ? "Новый плейлист" : name.Trim(),
                TrackKeys = new List<string>()
            };
            _state.Playlists.Add(pl);
            SaveUnsafe();
            return pl;
        }
    }

    public bool RenamePlaylist(string id, string newName)
    {
        lock (_lock)
        {
            var pl = _state.Playlists.FirstOrDefault(p => p.Id == id);
            if (pl == null || string.IsNullOrWhiteSpace(newName)) return false;
            pl.Name = newName.Trim();
            SaveUnsafe();
            return true;
        }
    }

    public bool DeletePlaylist(string id)
    {
        lock (_lock)
        {
            int removed = _state.Playlists.RemoveAll(p => p.Id == id);
            if (removed > 0) SaveUnsafe();
            return removed > 0;
        }
    }

    public bool AddToPlaylist(string id, string trackKey)
    {
        lock (_lock)
        {
            var pl = _state.Playlists.FirstOrDefault(p => p.Id == id);
            if (pl == null) return false;
            if (!pl.TrackKeys.Any(k => k.Equals(trackKey, StringComparison.OrdinalIgnoreCase)))
            {
                pl.TrackKeys.Add(trackKey);
                SaveUnsafe();
            }
            return true;
        }
    }

    public bool RemoveFromPlaylist(string id, string trackKey)
    {
        lock (_lock)
        {
            var pl = _state.Playlists.FirstOrDefault(p => p.Id == id);
            if (pl == null) return false;
            int removed = pl.TrackKeys.RemoveAll(k => k.Equals(trackKey, StringComparison.OrdinalIgnoreCase));
            if (removed > 0) SaveUnsafe();
            return removed > 0;
        }
    }
}
