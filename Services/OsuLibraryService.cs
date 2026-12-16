using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Json.Serialization;

namespace OsuMusicPlayer.Services;

public sealed class TrackDto
{
    public int Id { get; set; }
    public string Title { get; set; } = "";
    public string TitleUnicode { get; set; } = "";
    public string Artist { get; set; } = "";
    public string ArtistUnicode { get; set; } = "";
    public string Creator { get; set; } = "";
    public string Source { get; set; } = "";
    public string Tags { get; set; } = "";
    public int DurationMs { get; set; }
    public int Bpm { get; set; }
    public int SetId { get; set; }
    public long AddedTicks { get; set; }
    public string Key { get; set; } = ""; // Stable key for favorites/playlists: relative audio path
    public List<int> Collections { get; set; } = new();

    [JsonIgnore] public string FullAudioPath { get; set; } = "";
    [JsonIgnore] public string FolderPath { get; set; } = "";
    [JsonIgnore] public string? SampleOsuPath { get; set; }
}

public sealed class CollectionDto
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public int TrackCount { get; set; }
}

public sealed class LibrarySnapshot
{
    public string OsuDir { get; set; } = "";
    public string SongsDir { get; set; } = "";
    public int TotalTracks { get; set; }
    public List<CollectionDto> Collections { get; set; } = new();
    public List<TrackDto> Tracks { get; set; } = new();
    public long ScanMs { get; set; }
}

public sealed class OsuLibraryService
{
    private readonly object _lock = new();
    private readonly ConcurrentDictionary<int, string?> _coverCache = new();
    private LibrarySnapshot _snapshot = new();
    private Dictionary<int, TrackDto> _byId = new();

    private static readonly HashSet<string> AudioExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".ogg", ".wav", ".flac", ".m4a", ".aac"
    };

    private static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".bmp"
    };

    public string OsuDir { get; private set; }

    public OsuLibraryService(string osuDir, bool loadImmediately = false)
    {
        OsuDir = osuDir;
        if (loadImmediately)
            Reload(osuDir);
    }

    public LibrarySnapshot GetSnapshot()
    {
        lock (_lock) return _snapshot;
    }

    public TrackDto? GetTrack(int id)
    {
        lock (_lock) return _byId.TryGetValue(id, out var t) ? t : null;
    }

    public string? GetCoverPath(int id)
    {
        if (_coverCache.TryGetValue(id, out var cached))
            return cached;

        var track = GetTrack(id);
        if (track == null || !Directory.Exists(track.FolderPath))
        {
            _coverCache[id] = null;
            return null;
        }

        string? resolved = ResolveCoverForTrack(track);
        _coverCache[id] = resolved;
        return resolved;
    }

    public LibrarySnapshot Reload(string? newOsuDir = null)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (!string.IsNullOrWhiteSpace(newOsuDir) && Directory.Exists(newOsuDir))
            OsuDir = newOsuDir;

        // Support selecting either the osu! root folder OR the Songs folder directly
        string songsDir;
        string baseOsuDir = OsuDir;
        if (Directory.Exists(Path.Combine(OsuDir, "Songs")))
        {
            songsDir = Path.Combine(OsuDir, "Songs");
        }
        else if (Path.GetFileName(OsuDir.TrimEnd('\\', '/')).Equals("Songs", StringComparison.OrdinalIgnoreCase))
        {
            songsDir = OsuDir;
            baseOsuDir = Directory.GetParent(OsuDir.TrimEnd('\\', '/'))?.FullName ?? OsuDir;
        }
        else
        {
            songsDir = Path.Combine(OsuDir, "Songs");
        }

        var osuDbPath = Path.Combine(baseOsuDir, "osu!.db");
        var colDbPath = Path.Combine(baseOsuDir, "collection.db");

        // 1. Load collections (md5 -> list of collection indices)
        var collections = new List<CollectionDto>();
        var md5ToCols = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(colDbPath))
        {
            try
            {
                LoadCollections(colDbPath, collections, md5ToCols);
            }
            catch { }
        }

        // 2. Load tracks from osu!.db (deduplicated by full audio path)
        var byAudioPath = new Dictionary<string, TrackDto>(StringComparer.OrdinalIgnoreCase);
        var trackColSets = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        var seenFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (File.Exists(osuDbPath) && Directory.Exists(songsDir))
        {
            try
            {
                LoadFromOsuDb(osuDbPath, songsDir, md5ToCols, byAudioPath, trackColSets, seenFolders);
            }
            catch { }
        }

        // 3. Fallback disk scan ONLY if osu!.db was missing or empty
        if (byAudioPath.Count == 0 && Directory.Exists(songsDir))
        {
            ScanUnindexedFolders(songsDir, byAudioPath, seenFolders);
        }

        // Finalize list
        var list = byAudioPath.Values
            .OrderByDescending(t => t.AddedTicks)
            .ThenBy(t => t.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var colCounts = new int[collections.Count];
        var byId = new Dictionary<int, TrackDto>(list.Count);
        for (int i = 0; i < list.Count; i++)
        {
            var t = list[i];
            t.Id = i + 1;
            if (trackColSets.TryGetValue(t.FullAudioPath, out var colSet) && colSet.Count > 0)
            {
                t.Collections = colSet.OrderBy(x => x).ToList();
                foreach (var cid in t.Collections)
                    if (cid >= 0 && cid < colCounts.Length) colCounts[cid]++;
            }
            byId[t.Id] = t;
        }

        for (int i = 0; i < collections.Count; i++)
            collections[i].TrackCount = colCounts[i];

        sw.Stop();

        var snap = new LibrarySnapshot
        {
            OsuDir = OsuDir,
            SongsDir = songsDir,
            TotalTracks = list.Count,
            Collections = collections.Where(c => c.TrackCount > 0).ToList(),
            Tracks = list,
            ScanMs = sw.ElapsedMilliseconds
        };

        lock (_lock)
        {
            _snapshot = snap;
            _byId = byId;
            _coverCache.Clear();
        }

        return snap;
    }

    private static string ReadOsuString(BinaryReader r)
    {
        byte b = r.ReadByte();
        if (b == 0) return "";
        if (b != 11) throw new InvalidDataException($"Unexpected string marker {b}");
        int len = 0, shift = 0;
        while (true)
        {
            byte c = r.ReadByte();
            len |= (c & 0x7F) << shift;
            if ((c & 0x80) == 0) break;
            shift += 7;
        }
        return Encoding.UTF8.GetString(r.ReadBytes(len));
    }

    private static void SkipOsuString(BinaryReader r)
    {
        byte b = r.ReadByte();
        if (b == 0) return;
        int len = 0, shift = 0;
        while (true)
        {
            byte c = r.ReadByte();
            len |= (c & 0x7F) << shift;
            if ((c & 0x80) == 0) break;
            shift += 7;
        }
        r.BaseStream.Seek(len, SeekOrigin.Current);
    }

    private static void LoadCollections(string path, List<CollectionDto> collections, Dictionary<string, List<int>> md5ToCols)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var r = new BinaryReader(fs);
        _ = r.ReadInt32(); // version
        int count = r.ReadInt32();
        for (int i = 0; i < count; i++)
        {
            string name = ReadOsuString(r);
            int maps = r.ReadInt32();
            collections.Add(new CollectionDto { Id = i, Name = name });
            for (int j = 0; j < maps; j++)
            {
                string md5 = ReadOsuString(r);
                if (string.IsNullOrEmpty(md5)) continue;
                if (!md5ToCols.TryGetValue(md5, out var list))
                {
                    list = new List<int>(2);
                    md5ToCols[md5] = list;
                }
                list.Add(i);
            }
        }
    }

    private static void LoadFromOsuDb(
        string dbPath,
        string songsDir,
        Dictionary<string, List<int>> md5ToCols,
        Dictionary<string, TrackDto> byAudioPath,
        Dictionary<string, HashSet<int>> trackColSets,
        HashSet<string> seenFolders)
    {
        using var fs = new FileStream(dbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var r = new BinaryReader(fs);
        int ver = r.ReadInt32();
        _ = r.ReadInt32(); // folder count
        _ = r.ReadBoolean(); // account unlocked
        _ = r.ReadInt64(); // unlock date
        SkipOsuString(r); // player name
        int count = r.ReadInt32();

        // Pre-list top-level Songs folders in one fast sequential directory read (avoids 60,000+ random HDD seeks!)
        var existingDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var d in Directory.EnumerateDirectories(songsDir))
                existingDirs.Add(d);
            string nestedSongs = Path.Combine(songsDir, "Songs");
            if (Directory.Exists(nestedSongs))
            {
                foreach (var d in Directory.EnumerateDirectories(nestedSongs))
                    existingDirs.Add(d);
            }
        }
        catch { }

        for (int i = 0; i < count; i++)
        {
            if (ver < 20191106) r.ReadInt32();
            string artist = ReadOsuString(r);
            string artistUni = ReadOsuString(r);
            string title = ReadOsuString(r);
            string titleUni = ReadOsuString(r);
            string creator = ReadOsuString(r);
            SkipOsuString(r); // difficulty name
            string audioFile = ReadOsuString(r);
            string md5 = ReadOsuString(r);
            string osuFile = ReadOsuString(r);
            _ = r.ReadByte(); // ranked status
            r.BaseStream.Seek(6, SeekOrigin.Current); // circles, sliders, spinners
            long lastMod = r.ReadInt64();
            r.BaseStream.Seek(ver < 20140609 ? 4 : 16, SeekOrigin.Current); // AR/CS/HP/OD
            _ = r.ReadDouble(); // slider velocity
            if (ver >= 20140609)
            {
                for (int m = 0; m < 4; m++)
                {
                    int pairs = r.ReadInt32();
                    if (pairs < 0 || pairs > 10000) throw new InvalidDataException($"Unexpected SR pair count {pairs}");
                    for (int p = 0; p < pairs; p++)
                    {
                        _ = r.ReadByte(); // 0x08
                        _ = r.ReadInt32(); // mods
                        byte t2 = r.ReadByte(); // 0x0C (float) or 0x0D (double)
                        if (t2 == 0x0C) _ = r.ReadSingle();
                        else _ = r.ReadDouble();
                    }
                }
            }
            _ = r.ReadInt32(); // drain time
            int totalMs = r.ReadInt32();
            _ = r.ReadInt32(); // preview time

            int tpCount = r.ReadInt32();
            double firstBpm = 0;
            if (tpCount > 0)
            {
                for (int t = 0; t < tpCount; t++)
                {
                    double beatLen = r.ReadDouble();
                    _ = r.ReadDouble(); // offset
                    bool uninherited = r.ReadBoolean();
                    if (firstBpm == 0 && uninherited && beatLen > 0)
                    {
                        firstBpm = 60000.0 / beatLen;
                    }
                }
            }

            _ = r.ReadInt32(); // diff id
            int setId = r.ReadInt32();
            _ = r.ReadInt32(); // thread id
            r.BaseStream.Seek(4 + 2 + 4 + 1, SeekOrigin.Current); // grades, offset, stack, mode
            string source = ReadOsuString(r);
            string tags = ReadOsuString(r);
            _ = r.ReadInt16(); // online offset
            SkipOsuString(r); // font
            _ = r.ReadBoolean(); // unplayed
            _ = r.ReadInt64(); // last played
            _ = r.ReadBoolean(); // osz2
            string folder = ReadOsuString(r);
            _ = r.ReadInt64(); // last checked
            r.BaseStream.Seek(5, SeekOrigin.Current);
            if (ver < 20140609) r.ReadInt16();
            _ = r.ReadInt32();
            _ = r.ReadByte();

            if (string.IsNullOrWhiteSpace(folder) || string.IsNullOrWhiteSpace(audioFile))
                continue;

            string folderPath = Path.Combine(songsDir, folder);
            if (existingDirs.Count > 0 && !existingDirs.Contains(folderPath))
            {
                // Only hit disk for unusual deeper nesting
                if (!folder.Contains('\\') && !folder.Contains('/')) continue;
                if (!Directory.Exists(folderPath)) continue;
                existingDirs.Add(folderPath);
            }

            seenFolders.Add(folderPath);

            string fullAudioPath;
            try
            {
                fullAudioPath = Path.Combine(folderPath, audioFile);
            }
            catch
            {
                continue;
            }

            // Register collection membership even if track was already added via another diff
            if (!string.IsNullOrEmpty(md5) && md5ToCols.TryGetValue(md5, out var colList))
            {
                if (!trackColSets.TryGetValue(fullAudioPath, out var cset))
                {
                    cset = new HashSet<int>();
                    trackColSets[fullAudioPath] = cset;
                }
                foreach (var cid in colList) cset.Add(cid);
            }

            if (byAudioPath.TryGetValue(fullAudioPath, out var existing))
            {
                // Keep longest duration & latest timestamp across diffs
                if (totalMs > existing.DurationMs) existing.DurationMs = totalMs;
                if (lastMod > existing.AddedTicks) existing.AddedTicks = lastMod;
                if (existing.SampleOsuPath == null && !string.IsNullOrWhiteSpace(osuFile))
                {
                    existing.SampleOsuPath = Path.Combine(folderPath, osuFile);
                }
                continue;
            }

            string relKey = Path.Combine(folder, audioFile).Replace('\\', '/');
            string? sampleOsu = !string.IsNullOrWhiteSpace(osuFile) ? Path.Combine(folderPath, osuFile) : null;

            byAudioPath[fullAudioPath] = new TrackDto
            {
                Title = string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(audioFile) : title,
                TitleUnicode = string.IsNullOrWhiteSpace(titleUni) ? title : titleUni,
                Artist = string.IsNullOrWhiteSpace(artist) ? "Unknown Artist" : artist,
                ArtistUnicode = string.IsNullOrWhiteSpace(artistUni) ? artist : artistUni,
                Creator = creator,
                Source = source,
                Tags = tags,
                DurationMs = Math.Max(0, totalMs),
                Bpm = firstBpm > 0 && firstBpm < 1000 ? (int)Math.Round(firstBpm) : 0,
                SetId = setId,
                AddedTicks = lastMod,
                Key = relKey,
                FullAudioPath = fullAudioPath,
                FolderPath = folderPath,
                SampleOsuPath = sampleOsu
            };
        }
    }

    private static void ScanUnindexedFolders(string songsDir, Dictionary<string, TrackDto> byAudioPath, HashSet<string> seenFolders)
    {
        var candidateDirs = new List<DirectoryInfo>();
        try
        {
            foreach (var d in new DirectoryInfo(songsDir).GetDirectories())
            {
                if (d.Name.Equals("Songs", StringComparison.OrdinalIgnoreCase)) continue;
                candidateDirs.Add(d);
            }
            var inner = Path.Combine(songsDir, "Songs");
            if (Directory.Exists(inner))
            {
                candidateDirs.AddRange(new DirectoryInfo(inner).GetDirectories());
            }
        }
        catch { return; }

        foreach (var dir in candidateDirs)
        {
            if (seenFolders.Contains(dir.FullName)) continue;

            try
            {
                var osuFiles = dir.GetFiles("*.osu");
                if (osuFiles.Length == 0) continue; // skip empty/broken folders without maps

                string? audioName = null, title = null, titleUni = null, artist = null, artistUni = null, creator = null, source = null, tags = null;
                int setId = -1;
                ParseOsuMetadataQuick(osuFiles[0].FullName, ref audioName, ref title, ref titleUni, ref artist, ref artistUni, ref creator, ref source, ref tags, ref setId);

                string? fullAudio = null;
                if (!string.IsNullOrWhiteSpace(audioName))
                {
                    var p = Path.Combine(dir.FullName, audioName);
                    if (File.Exists(p)) fullAudio = p;
                }
                if (fullAudio == null)
                {
                    var largest = dir.GetFiles()
                        .Where(f => AudioExts.Contains(f.Extension))
                        .OrderByDescending(f => f.Length)
                        .FirstOrDefault();
                    if (largest != null) fullAudio = largest.FullName;
                }
                if (fullAudio == null || byAudioPath.ContainsKey(fullAudio)) continue;

                string relKey = Path.GetRelativePath(songsDir, fullAudio).Replace('\\', '/');
                byAudioPath[fullAudio] = new TrackDto
                {
                    Title = string.IsNullOrWhiteSpace(title) ? dir.Name : title,
                    TitleUnicode = string.IsNullOrWhiteSpace(titleUni) ? (title ?? dir.Name) : titleUni,
                    Artist = string.IsNullOrWhiteSpace(artist) ? "Unknown Artist" : artist,
                    ArtistUnicode = string.IsNullOrWhiteSpace(artistUni) ? (artist ?? "Unknown Artist") : artistUni,
                    Creator = creator ?? "",
                    Source = source ?? "",
                    Tags = tags ?? "",
                    DurationMs = 0,
                    Bpm = 0,
                    SetId = setId,
                    AddedTicks = dir.LastWriteTimeUtc.Ticks,
                    Key = relKey,
                    FullAudioPath = fullAudio,
                    FolderPath = dir.FullName,
                    SampleOsuPath = osuFiles[0].FullName
                };
            }
            catch { }
        }
    }

    private static void ParseOsuMetadataQuick(
        string osuPath,
        ref string? audioName, ref string? title, ref string? titleUni,
        ref string? artist, ref string? artistUni, ref string? creator,
        ref string? source, ref string? tags, ref int setId)
    {
        string section = "";
        using var sr = new StreamReader(osuPath);
        string? raw;
        while ((raw = sr.ReadLine()) != null)
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("//")) continue;
            if (line[0] == '[' && line[^1] == ']')
            {
                section = line;
                if (section is "[Difficulty]" or "[Events]" or "[TimingPoints]" or "[HitObjects]") break;
                continue;
            }
            if (section == "[General]" && line.StartsWith("AudioFilename:", StringComparison.OrdinalIgnoreCase))
                audioName = line[14..].Trim();
            else if (section == "[Metadata]")
            {
                int idx = line.IndexOf(':');
                if (idx <= 0) continue;
                var k = line[..idx].Trim();
                var v = line[(idx + 1)..].Trim();
                if (k.Equals("Title", StringComparison.OrdinalIgnoreCase)) title = v;
                else if (k.Equals("TitleUnicode", StringComparison.OrdinalIgnoreCase)) titleUni = v;
                else if (k.Equals("Artist", StringComparison.OrdinalIgnoreCase)) artist = v;
                else if (k.Equals("ArtistUnicode", StringComparison.OrdinalIgnoreCase)) artistUni = v;
                else if (k.Equals("Creator", StringComparison.OrdinalIgnoreCase)) creator = v;
                else if (k.Equals("Source", StringComparison.OrdinalIgnoreCase)) source = v;
                else if (k.Equals("Tags", StringComparison.OrdinalIgnoreCase)) tags = v;
                else if (k.Equals("BeatmapSetID", StringComparison.OrdinalIgnoreCase) && int.TryParse(v, out int id)) setId = id;
            }
        }
    }

    private static string? ResolveCoverForTrack(TrackDto track)
    {
        // 1. Try reading [Events] background from sample .osu (or first .osu in folder)
        string? osuPath = track.SampleOsuPath;
        if (osuPath == null || !File.Exists(osuPath))
        {
            try
            {
                osuPath = Directory.EnumerateFiles(track.FolderPath, "*.osu").FirstOrDefault();
            }
            catch { }
        }

        if (osuPath != null)
        {
            try
            {
                string section = "";
                using var sr = new StreamReader(osuPath);
                string? raw;
                while ((raw = sr.ReadLine()) != null)
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("//")) continue;
                    if (line[0] == '[' && line[^1] == ']')
                    {
                        section = line;
                        if (section is "[TimingPoints]" or "[Colours]" or "[HitObjects]") break;
                        continue;
                    }
                    if (section == "[Events]" && line.StartsWith("0,"))
                    {
                        var parts = line.Split(',');
                        if (parts.Length >= 3)
                        {
                            string bg = parts[2].Trim().Trim('"').Replace('/', '\\').TrimStart('\\');
                            if (bg.Length > 0)
                            {
                                string fullBg = Path.Combine(track.FolderPath, bg);
                                if (File.Exists(fullBg) && ImageExts.Contains(Path.GetExtension(fullBg)))
                                    return fullBg;
                            }
                        }
                    }
                }
            }
            catch { }
        }

        // 2. Fallback: largest image in folder root
        try
        {
            var img = new DirectoryInfo(track.FolderPath)
                .GetFiles()
                .Where(f => ImageExts.Contains(f.Extension))
                .OrderByDescending(f => f.Length)
                .FirstOrDefault();
            return img?.FullName;
        }
        catch
        {
            return null;
        }
    }
}
