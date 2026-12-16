using System.Collections.Concurrent;
using System.IO;
using System.Windows.Media.Imaging;

namespace OsuMusicPlayer.Services;

/// <summary>
/// Thread-safe bounded LRU cache of tiny 76px frozen cover thumbnails for 60 FPS virtualized list scrolling.
/// </summary>
public sealed class CoverThumbnailCache
{
    private const int MaxCached = 320;
    private readonly OsuLibraryService _library;
    private readonly object _lruLock = new();
    private readonly Dictionary<int, LinkedListNode<(int Id, BitmapImage? Img)>> _map = new();
    private readonly LinkedList<(int Id, BitmapImage? Img)> _lru = new();
    private readonly ConcurrentDictionary<int, byte> _inFlight = new();
    private readonly SemaphoreSlim _ioGate = new(4, 4);

    public CoverThumbnailCache(OsuLibraryService library)
    {
        _library = library;
    }

    public bool TryGetCached(int trackId, out BitmapImage? img)
    {
        lock (_lruLock)
        {
            if (_map.TryGetValue(trackId, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                img = node.Value.Img;
                return true;
            }
        }
        img = null;
        return false;
    }

    public void RequestLoad(int trackId, Action<BitmapImage?> onLoaded)
    {
        if (TryGetCached(trackId, out var cached))
        {
            if (cached != null) onLoaded(cached);
            return;
        }

        if (!_inFlight.TryAdd(trackId, 0)) return;

        _ = Task.Run(async () =>
        {
            await _ioGate.WaitAsync().ConfigureAwait(false);
            try
            {
                BitmapImage? bmp = null;
                string? path = _library.GetCoverPath(trackId);
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    try
                    {
                        var bi = new BitmapImage();
                        bi.BeginInit();
                        bi.CacheOption = BitmapCacheOption.OnLoad;
                        bi.DecodePixelWidth = 76;
                        bi.UriSource = new Uri(path, UriKind.Absolute);
                        bi.EndInit();
                        bi.Freeze();
                        bmp = bi;
                    }
                    catch { bmp = null; }
                }

                Store(trackId, bmp);
                if (bmp != null) onLoaded(bmp);
            }
            finally
            {
                _inFlight.TryRemove(trackId, out _);
                _ioGate.Release();
            }
        });
    }

    private void Store(int trackId, BitmapImage? img)
    {
        lock (_lruLock)
        {
            if (_map.TryGetValue(trackId, out var existing))
            {
                _lru.Remove(existing);
                _map.Remove(trackId);
            }
            var node = _lru.AddFirst((trackId, img));
            _map[trackId] = node;
            while (_lru.Count > MaxCached)
            {
                var last = _lru.Last!;
                _map.Remove(last.Value.Id);
                _lru.RemoveLast();
            }
        }
    }

    public void Clear()
    {
        lock (_lruLock)
        {
            _map.Clear();
            _lru.Clear();
        }
    }
}
