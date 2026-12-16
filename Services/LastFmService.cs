using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OsuMusicPlayer.Services;

public sealed class PendingScrobble
{
    public string Artist { get; set; } = "";
    public string Track { get; set; } = "";
    public long Timestamp { get; set; }
    public int DurationSec { get; set; }
}

public sealed class LastFmState
{
    public string ApiKey { get; set; } = "";
    public string ApiSecret { get; set; } = "";
    public string SessionKey { get; set; } = "";
    public string Username { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool SyncLikes { get; set; } = true;
    public bool CleanTitles { get; set; } = true;
    public List<PendingScrobble> PendingScrobbles { get; set; } = new();
}

public sealed class LastFmStatusDto
{
    public bool Connected { get; set; }
    public bool HasApiKeys { get; set; }
    public string ApiKey { get; set; } = "";
    public string Username { get; set; } = "";
    public string ProfileUrl { get; set; } = "";
    public bool Enabled { get; set; }
    public bool SyncLikes { get; set; }
    public bool CleanTitles { get; set; }
    public int PendingCount { get; set; }
    public int SessionScrobbles { get; set; }
    public long? TotalPlaycount { get; set; }
}

public sealed class LastFmResult
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public bool Queued { get; set; }
    public string? Username { get; set; }
    public string? AuthUrl { get; set; }
}

public sealed class LastFmService
{
    private const string ApiBase = "https://ws.audioscrobbler.com/2.0/";

    private static readonly Regex CleanTitleRegex = new(
        @"\s*[\(\[](tv\s*size|cut\s*ver\.?|short\s*ver\.?|game\s*ver\.?|full\s*ver\.?|tv\s*edit|radio\s*edit|osu!\s*ver\.?)[\)\]]\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _filePath;
    private readonly object _lock = new();
    private readonly HttpClient _http;
    private LastFmState _state;
    private int _sessionScrobbles;
    private long? _cachedPlaycount;

    public LastFmService(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        _filePath = Path.Combine(dataDir, "lastfm.json");
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("NoCircles/1.0");
        _state = Load();
    }

    private LastFmState Load()
    {
        try
        {
            if (File.Exists(_filePath))
            {
                var loaded = JsonSerializer.Deserialize<LastFmState>(File.ReadAllText(_filePath), JsonOpts);
                if (loaded != null)
                {
                    loaded.PendingScrobbles ??= new List<PendingScrobble>();
                    return loaded;
                }
            }
        }
        catch { }
        return new LastFmState();
    }

    private void SaveUnsafe()
    {
        try
        {
            File.WriteAllText(_filePath, JsonSerializer.Serialize(_state, JsonOpts));
        }
        catch { }
    }

    public LastFmStatusDto GetStatus()
    {
        lock (_lock)
        {
            bool connected = !string.IsNullOrWhiteSpace(_state.SessionKey) && !string.IsNullOrWhiteSpace(_state.Username);
            return new LastFmStatusDto
            {
                Connected = connected,
                HasApiKeys = !string.IsNullOrWhiteSpace(_state.ApiKey) && !string.IsNullOrWhiteSpace(_state.ApiSecret),
                ApiKey = _state.ApiKey,
                Username = _state.Username,
                ProfileUrl = connected ? $"https://www.last.fm/user/{Uri.EscapeDataString(_state.Username)}" : "",
                Enabled = _state.Enabled,
                SyncLikes = _state.SyncLikes,
                CleanTitles = _state.CleanTitles,
                PendingCount = _state.PendingScrobbles.Count,
                SessionScrobbles = _sessionScrobbles,
                TotalPlaycount = _cachedPlaycount
            };
        }
    }

    public void UpdateSettings(bool? enabled, bool? syncLikes, bool? cleanTitles)
    {
        lock (_lock)
        {
            if (enabled.HasValue) _state.Enabled = enabled.Value;
            if (syncLikes.HasValue) _state.SyncLikes = syncLikes.Value;
            if (cleanTitles.HasValue) _state.CleanTitles = cleanTitles.Value;
            SaveUnsafe();
        }
    }

    public void SaveApiCredentials(string? apiKey, string? apiSecret)
    {
        lock (_lock)
        {
            if (!string.IsNullOrWhiteSpace(apiKey)) _state.ApiKey = apiKey.Trim();
            if (!string.IsNullOrWhiteSpace(apiSecret)) _state.ApiSecret = apiSecret.Trim();
            SaveUnsafe();
        }
    }

    public LastFmResult StartWebAuth(string? apiKey, string? apiSecret, string callbackUrl)
    {
        string key;
        lock (_lock)
        {
            if (!string.IsNullOrWhiteSpace(apiKey)) _state.ApiKey = apiKey.Trim();
            if (!string.IsNullOrWhiteSpace(apiSecret)) _state.ApiSecret = apiSecret.Trim();
            SaveUnsafe();
            key = _state.ApiKey;
            if (string.IsNullOrWhiteSpace(_state.ApiKey) || string.IsNullOrWhiteSpace(_state.ApiSecret))
                return new LastFmResult { Ok = false, Error = "Укажите API Key и Shared Secret с last.fm/api/account/create" };
        }

        string authUrl = $"https://www.last.fm/api/auth/?api_key={Uri.EscapeDataString(key)}&cb={Uri.EscapeDataString(callbackUrl)}";
        return new LastFmResult { Ok = true, AuthUrl = authUrl };
    }

    public async Task<LastFmResult> CompleteWebAuthAsync(string token)
    {
        string apiKey, apiSecret;
        lock (_lock)
        {
            apiKey = _state.ApiKey;
            apiSecret = _state.ApiSecret;
        }
        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(apiSecret))
            return new LastFmResult { Ok = false, Error = "API Key / Shared Secret не заданы" };

        var p = new Dictionary<string, string>
        {
            ["method"] = "auth.getSession",
            ["api_key"] = apiKey,
            ["token"] = token.Trim()
        };

        var (ok, doc, err) = await PostSignedAsync(p, apiSecret);
        if (!ok || doc == null)
            return new LastFmResult { Ok = false, Error = err ?? "Не удалось получить сессию Last.fm" };

        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("session", out var sess))
                return new LastFmResult { Ok = false, Error = "Некорректный ответ Last.fm (нет session)" };

            string sk = sess.TryGetProperty("key", out var kEl) ? (kEl.GetString() ?? "") : "";
            string name = sess.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
            if (string.IsNullOrWhiteSpace(sk) || string.IsNullOrWhiteSpace(name))
                return new LastFmResult { Ok = false, Error = "Пустой session key от Last.fm" };

            lock (_lock)
            {
                _state.SessionKey = sk;
                _state.Username = name;
                SaveUnsafe();
            }
            _ = RefreshProfileInfoAsync();
            _ = FlushPendingScrobblesAsync();
            return new LastFmResult { Ok = true, Username = name };
        }
    }

    public async Task<LastFmResult> LoginWithPasswordAsync(string? apiKey, string? apiSecret, string username, string password)
    {
        string key, secret;
        lock (_lock)
        {
            if (!string.IsNullOrWhiteSpace(apiKey)) _state.ApiKey = apiKey.Trim();
            if (!string.IsNullOrWhiteSpace(apiSecret)) _state.ApiSecret = apiSecret.Trim();
            SaveUnsafe();
            key = _state.ApiKey;
            secret = _state.ApiSecret;
        }
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(secret))
            return new LastFmResult { Ok = false, Error = "Укажите API Key и Shared Secret" };
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
            return new LastFmResult { Ok = false, Error = "Укажите логин и пароль Last.fm" };

        var p = new Dictionary<string, string>
        {
            ["method"] = "auth.getMobileSession",
            ["api_key"] = key,
            ["username"] = username.Trim(),
            ["password"] = password
        };

        var (ok, doc, err) = await PostSignedAsync(p, secret);
        if (!ok || doc == null)
            return new LastFmResult { Ok = false, Error = err ?? "Ошибка входа в Last.fm" };

        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("session", out var sess))
                return new LastFmResult { Ok = false, Error = "Некорректный ответ Last.fm" };

            string sk = sess.TryGetProperty("key", out var kEl) ? (kEl.GetString() ?? "") : "";
            string name = sess.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : username.Trim();
            if (string.IsNullOrWhiteSpace(sk))
                return new LastFmResult { Ok = false, Error = "Не получен session key" };

            lock (_lock)
            {
                _state.SessionKey = sk;
                _state.Username = name;
                SaveUnsafe();
            }
            _ = RefreshProfileInfoAsync();
            _ = FlushPendingScrobblesAsync();
            return new LastFmResult { Ok = true, Username = name };
        }
    }

    public void Logout()
    {
        lock (_lock)
        {
            _state.SessionKey = "";
            _state.Username = "";
            _cachedPlaycount = null;
            _sessionScrobbles = 0;
            SaveUnsafe();
        }
    }

    public async Task RefreshProfileInfoAsync()
    {
        string apiKey, user;
        lock (_lock)
        {
            apiKey = _state.ApiKey;
            user = _state.Username;
        }
        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(user)) return;

        try
        {
            string url = $"{ApiBase}?method=user.getinfo&user={Uri.EscapeDataString(user)}&api_key={Uri.EscapeDataString(apiKey)}&format=json";
            using var resp = await _http.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return;
            var json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("user", out var u) &&
                u.TryGetProperty("playcount", out var pcEl) &&
                long.TryParse(pcEl.GetString(), out long pc))
            {
                lock (_lock) _cachedPlaycount = pc;
            }
        }
        catch { }
    }

    private string NormalizeTitle(string title, bool clean)
    {
        if (!clean) return title.Trim();
        string cleaned = CleanTitleRegex.Replace(title, "").Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? title.Trim() : cleaned;
    }

    public async Task<LastFmResult> UpdateNowPlayingAsync(string artist, string track, int durationSec)
    {
        string key, secret, sk;
        bool enabled, clean;
        lock (_lock)
        {
            key = _state.ApiKey; secret = _state.ApiSecret; sk = _state.SessionKey;
            enabled = _state.Enabled; clean = _state.CleanTitles;
        }
        if (!enabled || string.IsNullOrWhiteSpace(sk) || string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(secret))
            return new LastFmResult { Ok = false, Error = "Not connected" };

        var p = new Dictionary<string, string>
        {
            ["method"] = "track.updateNowPlaying",
            ["artist"] = artist.Trim(),
            ["track"] = NormalizeTitle(track, clean),
            ["sk"] = sk,
            ["api_key"] = key
        };
        if (durationSec > 0) p["duration"] = durationSec.ToString();

        var (ok, doc, err) = await PostSignedAsync(p, secret);
        doc?.Dispose();
        return new LastFmResult { Ok = ok, Error = err };
    }

    public async Task<LastFmResult> ScrobbleAsync(string artist, string track, long timestampUnix, int durationSec)
    {
        string key, secret, sk;
        bool enabled, clean;
        lock (_lock)
        {
            key = _state.ApiKey; secret = _state.ApiSecret; sk = _state.SessionKey;
            enabled = _state.Enabled; clean = _state.CleanTitles;
        }
        if (!enabled || string.IsNullOrWhiteSpace(sk) || string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(secret))
            return new LastFmResult { Ok = false, Error = "Not connected" };

        string cleanArtist = artist.Trim();
        string cleanTrack = NormalizeTitle(track, clean);
        if (timestampUnix <= 0) timestampUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var p = new Dictionary<string, string>
        {
            ["method"] = "track.scrobble",
            ["artist"] = cleanArtist,
            ["track"] = cleanTrack,
            ["timestamp"] = timestampUnix.ToString(),
            ["sk"] = sk,
            ["api_key"] = key
        };
        if (durationSec > 0) p["duration"] = durationSec.ToString();

        var (ok, doc, err) = await PostSignedAsync(p, secret);
        doc?.Dispose();

        if (ok)
        {
            lock (_lock)
            {
                _sessionScrobbles++;
                if (_cachedPlaycount.HasValue) _cachedPlaycount++;
            }
            _ = FlushPendingScrobblesAsync();
            return new LastFmResult { Ok = true };
        }

        // Save to offline retry queue so no scrobble is lost
        lock (_lock)
        {
            _state.PendingScrobbles.Add(new PendingScrobble
            {
                Artist = cleanArtist,
                Track = cleanTrack,
                Timestamp = timestampUnix,
                DurationSec = durationSec
            });
            if (_state.PendingScrobbles.Count > 500)
                _state.PendingScrobbles.RemoveRange(0, _state.PendingScrobbles.Count - 500);
            SaveUnsafe();
        }
        return new LastFmResult { Ok = false, Queued = true, Error = err };
    }

    public async Task<int> FlushPendingScrobblesAsync()
    {
        List<PendingScrobble> batch;
        string key, secret, sk;
        lock (_lock)
        {
            if (_state.PendingScrobbles.Count == 0 || string.IsNullOrWhiteSpace(_state.SessionKey))
                return 0;
            key = _state.ApiKey; secret = _state.ApiSecret; sk = _state.SessionKey;
            batch = _state.PendingScrobbles.Take(50).ToList();
        }

        var p = new Dictionary<string, string>
        {
            ["method"] = "track.scrobble",
            ["sk"] = sk,
            ["api_key"] = key
        };
        for (int i = 0; i < batch.Count; i++)
        {
            p[$"artist[{i}]"] = batch[i].Artist;
            p[$"track[{i}]"] = batch[i].Track;
            p[$"timestamp[{i}]"] = batch[i].Timestamp.ToString();
            if (batch[i].DurationSec > 0) p[$"duration[{i}]"] = batch[i].DurationSec.ToString();
        }

        var (ok, doc, _) = await PostSignedAsync(p, secret);
        doc?.Dispose();
        if (!ok) return 0;

        lock (_lock)
        {
            int removeCount = Math.Min(batch.Count, _state.PendingScrobbles.Count);
            _state.PendingScrobbles.RemoveRange(0, removeCount);
            _sessionScrobbles += removeCount;
            if (_cachedPlaycount.HasValue) _cachedPlaycount += removeCount;
            SaveUnsafe();
            return removeCount;
        }
    }

    public async Task<LastFmResult> SetLoveAsync(string artist, string track, bool love)
    {
        string key, secret, sk;
        bool syncLikes, clean;
        lock (_lock)
        {
            key = _state.ApiKey; secret = _state.ApiSecret; sk = _state.SessionKey;
            syncLikes = _state.SyncLikes; clean = _state.CleanTitles;
        }
        if (!syncLikes || string.IsNullOrWhiteSpace(sk) || string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(secret))
            return new LastFmResult { Ok = false, Error = "Skipped" };

        var p = new Dictionary<string, string>
        {
            ["method"] = love ? "track.love" : "track.unlove",
            ["artist"] = artist.Trim(),
            ["track"] = NormalizeTitle(track, clean),
            ["sk"] = sk,
            ["api_key"] = key
        };

        var (ok, doc, err) = await PostSignedAsync(p, secret);
        doc?.Dispose();
        return new LastFmResult { Ok = ok, Error = err };
    }

    private async Task<(bool Ok, JsonDocument? Doc, string? Error)> PostSignedAsync(Dictionary<string, string> parameters, string apiSecret)
    {
        string sig = ComputeApiSig(parameters, apiSecret);
        var formPairs = new List<KeyValuePair<string, string>>(parameters.Count + 2);
        foreach (var kv in parameters)
            formPairs.Add(new KeyValuePair<string, string>(kv.Key, kv.Value));
        formPairs.Add(new KeyValuePair<string, string>("api_sig", sig));
        formPairs.Add(new KeyValuePair<string, string>("format", "json"));

        try
        {
            using var content = new FormUrlEncodedContent(formPairs);
            using var resp = await _http.PostAsync(ApiBase, content);
            var body = await resp.Content.ReadAsStringAsync();

            JsonDocument? doc = null;
            try { doc = JsonDocument.Parse(body); } catch { }

            if (doc != null && doc.RootElement.TryGetProperty("error", out var errCode))
            {
                string msg = doc.RootElement.TryGetProperty("message", out var mEl) ? (mEl.GetString() ?? "Last.fm API error") : "Last.fm API error";
                int code = errCode.ValueKind == JsonValueKind.Number ? errCode.GetInt32() : 0;
                doc.Dispose();
                return (false, null, $"Last.fm ({code}): {msg}");
            }

            if (!resp.IsSuccessStatusCode)
            {
                doc?.Dispose();
                return (false, null, $"HTTP {(int)resp.StatusCode}");
            }

            return (true, doc, null);
        }
        catch (Exception ex)
        {
            return (false, null, ex.Message);
        }
    }

    public static string ComputeApiSig(Dictionary<string, string> parameters, string apiSecret)
    {
        var sb = new StringBuilder();
        foreach (var kv in parameters.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            if (kv.Key.Equals("format", StringComparison.OrdinalIgnoreCase) ||
                kv.Key.Equals("callback", StringComparison.OrdinalIgnoreCase) ||
                kv.Key.Equals("api_sig", StringComparison.OrdinalIgnoreCase))
                continue;
            sb.Append(kv.Key).Append(kv.Value);
        }
        sb.Append(apiSecret);

        var bytes = Encoding.UTF8.GetBytes(sb.ToString());
        var hash = MD5.HashData(bytes);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
