using System.Text;
using DiscordRPC;
using DiscordRPC.Logging;

namespace OsuMusicPlayer.Services;

public sealed class DiscordRpcService : IDisposable
{
    private const string ApplicationId = "1582950414171643946";
    private readonly object _lock = new();
    private DiscordRpcClient? _client;
    private bool _enabled;
    private bool _disposed;

    public DiscordRpcService(bool enabled)
    {
        _enabled = enabled;
        if (_enabled) EnsureInitialized();
    }

    public void SetEnabled(bool enabled)
    {
        lock (_lock)
        {
            if (_disposed || _enabled == enabled) return;
            _enabled = enabled;
            if (!_enabled)
            {
                ShutdownClientLocked();
            }
            else
            {
                EnsureInitialized();
            }
        }
    }

    public void UpdateTrack(
        string title,
        string artist,
        string? source,
        int setId,
        bool isPlaying,
        double currentSec,
        double totalSec,
        double speed,
        bool preservePitch,
        string openOsuLabel)
    {
        lock (_lock)
        {
            if (_disposed || !_enabled) return;
            EnsureInitialized();
            if (_client == null || _client.IsDisposed) return;

            if (!isPlaying)
            {
                try { _client.ClearPresence(); } catch { }
                return;
            }

            try
            {
                string safeTitle = ClampDiscordText(string.IsNullOrWhiteSpace(title) ? "Unknown Track" : title, 128);
                string artistLine = string.IsNullOrWhiteSpace(artist) ? "Unknown Artist" : artist;

                string? modBadge = FormatSpeedMod(speed, preservePitch);
                if (modBadge != null)
                    artistLine = $"{artistLine} · {modBadge}";
                string safeState = ClampDiscordText(artistLine, 128);

                string largeImg = setId > 0
                    ? $"https://assets.ppy.sh/beatmaps/{setId}/covers/list@2x.jpg"
                    : "logo";
                string largeText = !string.IsNullOrWhiteSpace(source)
                    ? ClampDiscordText(source, 128)
                    : "NoCircles";

                Timestamps? timestamps = null;
                if (totalSec > 1.0)
                {
                    double effSpeed = Math.Clamp(speed, 0.5, 2.0);
                    double elapsedReal = Math.Max(0, currentSec) / effSpeed;
                    double remainingReal = Math.Max(0, totalSec - currentSec) / effSpeed;
                    var now = DateTime.UtcNow;
                    timestamps = new Timestamps
                    {
                        Start = now - TimeSpan.FromSeconds(elapsedReal),
                        End = now + TimeSpan.FromSeconds(remainingReal)
                    };
                }

                DiscordRPC.Button[]? buttons = setId > 0
                    ? new[]
                    {
                        new DiscordRPC.Button
                        {
                            Label = ClampDiscordText(openOsuLabel, 32),
                            Url = $"https://osu.ppy.sh/s/{setId}"
                        }
                    }
                    : null;

                var presence = new RichPresence
                {
                    Type = ActivityType.Listening,
                    StatusDisplay = StatusDisplayType.Details,
                    Details = safeTitle,
                    State = safeState,
                    Timestamps = timestamps,
                    Assets = new Assets
                    {
                        LargeImageKey = largeImg,
                        LargeImageText = largeText,
                        SmallImageKey = "logo",
                        SmallImageText = "NoCircles"
                    },
                    Buttons = buttons
                };

                _client.SetPresence(presence);
            }
            catch
            {
                // Never let Discord RPC errors disrupt playback
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            if (_client == null || _client.IsDisposed) return;
            try { _client.ClearPresence(); } catch { }
        }
    }

    private void EnsureInitialized()
    {
        if (_client != null && !_client.IsDisposed) return;
        try
        {
            var client = new DiscordRpcClient(ApplicationId)
            {
                Logger = new NullLogger(),
                SkipIdenticalPresence = true
            };
            client.Initialize();
            _client = client;
        }
        catch
        {
            _client = null;
        }
    }

    private void ShutdownClientLocked()
    {
        if (_client == null) return;
        try { _client.ClearPresence(); } catch { }
        try { _client.Dispose(); } catch { }
        _client = null;
    }

    private static string? FormatSpeedMod(double speed, bool preservePitch)
    {
        if (Math.Abs(speed - 1.0) <= 0.01 && preservePitch) return null;
        if (!preservePitch)
        {
            string tag = speed < 1.0 ? "DC" : "NC";
            return $"{tag} {speed:0.##}x";
        }
        if (Math.Abs(speed - 1.5) <= 0.01) return "DT 1.5x";
        if (Math.Abs(speed - 0.75) <= 0.01) return "HT 0.75x";
        return $"{speed:0.##}x";
    }

    private static string ClampDiscordText(string input, int maxUtf8Bytes)
    {
        string s = input.Trim();
        if (s.Length < 2) s = s.PadRight(2, '\u200B');

        if (Encoding.UTF8.GetByteCount(s) <= maxUtf8Bytes)
            return s;

        int limit = maxUtf8Bytes - 3; // leave room for "…" (3 UTF-8 bytes)
        var sb = new StringBuilder(s.Length);
        int bytes = 0;
        foreach (var rune in s.EnumerateRunes())
        {
            int b = rune.Utf8SequenceLength;
            if (bytes + b > limit) break;
            sb.Append(rune);
            bytes += b;
        }
        sb.Append('…');
        return sb.ToString();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            ShutdownClientLocked();
        }
    }
}
