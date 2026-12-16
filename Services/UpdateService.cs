using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace OsuMusicPlayer.Services;

public sealed class UpdateInfo
{
    public string TagName { get; set; } = "";
    public Version Version { get; set; } = new(1, 0, 0);
    public string ReleaseUrl { get; set; } = "";
    public string ReleaseNotes { get; set; } = "";
    public string DownloadUrl { get; set; } = "";
    public string AssetName { get; set; } = "";
    public long SizeBytes { get; set; }
}

public sealed class UpdateService
{
    public const string RepoOwner = "PodVoxC";
    public const string RepoName = "NoCircles";
    private const string LatestReleaseApi = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";

    private readonly HttpClient _http;

    public Version CurrentVersion { get; }
    public string CurrentVersionString => $"v{CurrentVersion.Major}.{CurrentVersion.Minor}.{CurrentVersion.Build}";

    public UpdateService()
    {
        CurrentVersion = ResolveCurrentVersion();
        _http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"NoCircles/{CurrentVersion}");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    private static Version ResolveCurrentVersion()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var infoAttr = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(infoAttr))
            {
                string clean = infoAttr.Split('+', '-')[0].TrimStart('v', 'V');
                if (Version.TryParse(clean, out var parsed))
                    return NormalizeVersion(parsed);
            }
            var v = asm.GetName().Version;
            if (v != null) return NormalizeVersion(v);
        }
        catch { }
        return new Version(1, 0, 0);
    }

    private static Version NormalizeVersion(Version v) =>
        new(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build));

    public async Task<UpdateInfo?> CheckForUpdateAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await _http.GetAsync(LatestReleaseApi, ct);
            if (!resp.IsSuccessStatusCode) return null;

            string json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("draft", out var draftEl) && draftEl.GetBoolean()) return null;
            if (root.TryGetProperty("prerelease", out var preEl) && preEl.GetBoolean()) return null;

            string tag = root.TryGetProperty("tag_name", out var tagEl) ? (tagEl.GetString() ?? "") : "";
            string cleanTag = tag.Trim().TrimStart('v', 'V').Split('-')[0];
            if (!Version.TryParse(cleanTag, out var remoteRaw)) return null;

            var remoteVer = NormalizeVersion(remoteRaw);
            if (remoteVer <= CurrentVersion) return null;

            string releaseUrl = root.TryGetProperty("html_url", out var urlEl)
                ? (urlEl.GetString() ?? $"https://github.com/{RepoOwner}/{RepoName}/releases")
                : $"https://github.com/{RepoOwner}/{RepoName}/releases";
            string body = root.TryGetProperty("body", out var bodyEl) ? (bodyEl.GetString() ?? "") : "";

            string? exeUrl = null, exeName = null;
            long exeSize = 0;
            string? zipUrl = null, zipName = null;
            long zipSize = 0;

            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assets.EnumerateArray())
                {
                    string name = a.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                    string dl = a.TryGetProperty("browser_download_url", out var dEl) ? (dEl.GetString() ?? "") : "";
                    long sz = a.TryGetProperty("size", out var sEl) && sEl.ValueKind == JsonValueKind.Number ? sEl.GetInt64() : 0;
                    if (string.IsNullOrWhiteSpace(dl)) continue;

                    if (name.Equals("NoCircles.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        exeUrl = dl; exeName = name; exeSize = sz;
                    }
                    else if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && zipUrl == null)
                    {
                        zipUrl = dl; zipName = name; zipSize = sz;
                    }
                }
            }

            string finalUrl = exeUrl ?? zipUrl ?? "";
            string finalName = exeName ?? zipName ?? "";
            long finalSize = exeUrl != null ? exeSize : zipSize;
            if (string.IsNullOrWhiteSpace(finalUrl)) return null;

            return new UpdateInfo
            {
                TagName = tag,
                Version = remoteVer,
                ReleaseUrl = releaseUrl,
                ReleaseNotes = body.Trim(),
                DownloadUrl = finalUrl,
                AssetName = finalName,
                SizeBytes = finalSize
            };
        }
        catch
        {
            return null;
        }
    }

    public async Task<(bool Ok, string? Error)> DownloadAndLaunchUpdaterAsync(UpdateInfo info, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        string? currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe) || !currentExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return (false, "Не удалось определить путь к текущему NoCircles.exe.");

        string tempDir = Path.Combine(Path.GetTempPath(), "NoCirclesUpdate");
        Directory.CreateDirectory(tempDir);
        string downloadedFile = Path.Combine(tempDir, info.AssetName);
        string stagedExe = Path.Combine(tempDir, "NoCircles.new.exe");

        try
        {
            // 1. Stream download with progress
            using (var resp = await _http.GetAsync(info.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                if (!resp.IsSuccessStatusCode)
                    return (false, $"Ошибка скачивания (HTTP {(int)resp.StatusCode})");

                long total = resp.Content.Headers.ContentLength ?? info.SizeBytes;
                await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
                await using var fileStream = new FileStream(downloadedFile, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

                var buffer = new byte[81920];
                long readTotal = 0;
                int read;
                while ((read = await netStream.ReadAsync(buffer, ct)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
                    readTotal += read;
                    if (total > 0) progress?.Report(Math.Clamp((double)readTotal / total, 0, 1));
                }
            }

            // 2. If asset is a ZIP, extract NoCircles.exe from it
            if (info.AssetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                using var archive = ZipFile.OpenRead(downloadedFile);
                var entry = archive.Entries.FirstOrDefault(e => e.Name.Equals("NoCircles.exe", StringComparison.OrdinalIgnoreCase));
                if (entry == null) return (false, "В архиве обновления не найден NoCircles.exe.");
                entry.ExtractToFile(stagedExe, overwrite: true);
                try { File.Delete(downloadedFile); } catch { }
            }
            else
            {
                if (File.Exists(stagedExe)) File.Delete(stagedExe);
                File.Move(downloadedFile, stagedExe);
            }

            // 3. Validate PE header ("MZ") and sane size (> 1 MB)
            var fi = new FileInfo(stagedExe);
            if (!fi.Exists || fi.Length < 1024 * 1024)
                return (false, "Скачанный файл повреждён или слишком мал.");

            byte[] header = new byte[2];
            using (var fs = File.OpenRead(stagedExe))
                _ = fs.Read(header, 0, 2);
            if (header[0] != (byte)'M' || header[1] != (byte)'Z')
                return (false, "Скачанный файл не является корректным Windows-приложением.");

            // 4. Write atomic self-replacing batch script & run it hidden
            string batPath = Path.Combine(tempDir, "apply-update.cmd");
            string batContent = $@"@echo off
chcp 65001 >nul
set /a tries=0
:retry
timeout /t 1 /nobreak >nul
set /a tries+=1
move /y ""{stagedExe}"" ""{currentExe}"" >nul 2>&1
if errorlevel 1 (
    if %tries% LSS 25 goto retry
    exit /b 1
)
start """" ""{currentExe}""
del ""%~f0"" >nul 2>&1
";
            File.WriteAllText(batPath, batContent, new UTF8Encoding(false));

            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c \"\"{batPath}\"\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden
            });

            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }
}
