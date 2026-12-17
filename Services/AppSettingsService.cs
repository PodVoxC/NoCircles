using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace OsuMusicPlayer.Services;

public sealed class AppSettings
{
    public string? OsuDir { get; set; }
    public float Volume { get; set; } = 0.7f;
    public bool Shuffle { get; set; } = false;
    public string RepeatMode { get; set; } = "all"; // all | one | off
    public double Speed { get; set; } = 1.0;
    public bool PreservePitch { get; set; } = true;
    public bool UseUnicode { get; set; } = false;
    public string SortMode { get; set; } = "added";
    public bool SidebarVisible { get; set; } = true;
    public bool ShowListCovers { get; set; } = true;
    public string? LastTrackKey { get; set; }
    public double LastPositionSec { get; set; }
    public double? MiniLeft { get; set; }
    public double? MiniTop { get; set; }
    public bool MiniPlayerAutoFade { get; set; } = true;
    public bool MiniOnDeactivate { get; set; } = false;
    public string Language { get; set; } = "ru"; // ru | en
    public bool DiscordRpcEnabled { get; set; } = true;
    public string LastSearchQuery { get; set; } = "";
    public string LastViewType { get; set; } = "all";
    public string LastViewId { get; set; } = "";
}

public sealed class SessionQueueState
{
    public List<string> PlayOrderKeys { get; set; } = new();
    public int PlayOrderIndex { get; set; } = -1;
    public List<string> ManualQueueKeys { get; set; } = new();
}

public sealed class AppSettingsService
{
    private readonly string _filePath;
    private readonly string _queueFilePath;
    private readonly object _lock = new();
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
    private static readonly JsonSerializerOptions CompactJsonOpts = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public AppSettings Settings { get; private set; }

    public AppSettingsService(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        _filePath = Path.Combine(dataDir, "settings.json");
        _queueFilePath = Path.Combine(dataDir, "session_queue.json");
        Settings = Load();
    }

    private AppSettings Load()
    {
        try
        {
            if (File.Exists(_filePath))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_filePath), JsonOpts);
                if (loaded != null) return loaded;
            }
        }
        catch { }
        return new AppSettings();
    }

    public void Save()
    {
        lock (_lock)
        {
            try
            {
                File.WriteAllText(_filePath, JsonSerializer.Serialize(Settings, JsonOpts));
            }
            catch { }
        }
    }

    public SessionQueueState LoadQueueState()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(_queueFilePath))
                {
                    var loaded = JsonSerializer.Deserialize<SessionQueueState>(File.ReadAllText(_queueFilePath), CompactJsonOpts);
                    if (loaded != null) return loaded;
                }
            }
            catch { }
            return new SessionQueueState();
        }
    }

    public void SaveQueueState(SessionQueueState state)
    {
        lock (_lock)
        {
            try
            {
                File.WriteAllText(_queueFilePath, JsonSerializer.Serialize(state, CompactJsonOpts));
            }
            catch { }
        }
    }

    private const string RunRegKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "NoCircles";

    public static bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegKey, false);
            var val = key?.GetValue(RunValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch { return false; }
    }

    public static bool SetAutoStart(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegKey, true)
                ?? Registry.CurrentUser.CreateSubKey(RunRegKey);
            if (key == null) return false;

            if (enabled)
            {
                string? exe = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exe)) return false;
                key.SetValue(RunValueName, $"\"{exe}\" --minimized");
            }
            else
            {
                key.DeleteValue(RunValueName, false);
            }
            return true;
        }
        catch { return false; }
    }

    public static string ResolveWritableDataDir(string appDir)
    {
        string preferred = Path.Combine(ResolvePlayerRoot(appDir), "data");
        try
        {
            Directory.CreateDirectory(preferred);
            string probe = Path.Combine(preferred, ".write_test");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return preferred;
        }
        catch
        {
            string fallback = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "NoCircles",
                "data");
            Directory.CreateDirectory(fallback);
            return fallback;
        }
    }

    public static string ResolvePlayerRoot(string appDir)
    {
        var dir = new DirectoryInfo(appDir);
        for (int i = 0; i < 5 && dir != null; i++)
        {
            if (File.Exists(Path.Combine(dir.FullName, "OsuMusicPlayer.csproj")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return appDir;
    }

    public static string DetectOsuDir(string appDir, string? savedOsuDir)
    {
        if (!string.IsNullOrWhiteSpace(savedOsuDir) && Directory.Exists(savedOsuDir))
            return savedOsuDir;

        var dir = new DirectoryInfo(appDir);
        for (int i = 0; i < 6 && dir != null; i++)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "Songs")) &&
                (File.Exists(Path.Combine(dir.FullName, "osu!.db")) || File.Exists(Path.Combine(dir.FullName, "osu!.exe"))))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        var fromReg = DetectOsuDirFromRegistry();
        if (fromReg != null) return fromReg;

        string[] common =
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "osu!"),
            @"C:\osu!",
            @"D:\osu!",
            @"E:\osu!",
            @"D:\Games\osu!",
            @"C:\Games\osu!"
        };
        foreach (var c in common)
        {
            if (Directory.Exists(Path.Combine(c, "Songs"))) return c;
        }
        return appDir;
    }

    private static string? DetectOsuDirFromRegistry()
    {
        string[] regPaths =
        {
            @"Software\Classes\osu\shell\open\command",
            @"Software\Classes\osustable.File.osz\shell\open\command",
            @"osu\shell\open\command"
        };
        RegistryKey[] roots = { Registry.CurrentUser, Registry.ClassesRoot };

        foreach (var root in roots)
        {
            foreach (var path in regPaths)
            {
                try
                {
                    using var key = root.OpenSubKey(path);
                    var raw = key?.GetValue(null) as string;
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    string exePath = raw.Trim();
                    if (exePath.StartsWith("\""))
                    {
                        int end = exePath.IndexOf('"', 1);
                        if (end > 1) exePath = exePath[1..end];
                    }
                    else
                    {
                        int sp = exePath.IndexOf(' ');
                        if (sp > 0) exePath = exePath[..sp];
                    }
                    var dir = Path.GetDirectoryName(exePath);
                    if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(Path.Combine(dir, "Songs")))
                        return dir;
                }
                catch { }
            }
        }
        return null;
    }
}
