using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OsuMusicPlayer.Services;

namespace OsuMusicPlayer.Models;

public sealed class TrackRowItem : INotifyPropertyChanged
{
    private readonly CoverThumbnailCache? _thumbCache;
    private bool _coverRequested;
    private BitmapImage? _coverImage;

    public TrackDto Track { get; }
    public int RowNumber { get; }
    public string DisplayTitle { get; }
    public string DisplayArtist { get; }
    public string SourceLine { get; }
    public string BpmText { get; }
    public string DurationText { get; }
    public Visibility CoverVisibility { get; }

    public ImageSource? CoverImage
    {
        get
        {
            if (CoverVisibility != Visibility.Visible || _thumbCache == null) return null;
            if (_coverImage != null) return _coverImage;
            if (_thumbCache.TryGetCached(Track.Id, out var cached))
            {
                _coverImage = cached;
                return _coverImage;
            }
            if (!_coverRequested)
            {
                _coverRequested = true;
                _thumbCache.RequestLoad(Track.Id, bmp =>
                {
                    _coverImage = bmp;
                    var disp = System.Windows.Application.Current?.Dispatcher;
                    if (disp != null && !disp.HasShutdownStarted)
                    {
                        disp.BeginInvoke(() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CoverImage))));
                    }
                });
            }
            return null;
        }
    }

    private bool _isLiked;
    public bool IsLiked
    {
        get => _isLiked;
        set
        {
            if (_isLiked == value) return;
            _isLiked = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsLiked)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LikeIcon)));
        }
    }

    public string LikeIcon => _isLiked ? "♥" : "♡";

    private bool _isPlaying;
    public bool IsPlaying
    {
        get => _isPlaying;
        set
        {
            if (_isPlaying == value) return;
            _isPlaying = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPlaying)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NumberText)));
        }
    }

    public string NumberText => _isPlaying ? "▶" : RowNumber.ToString();

    public event PropertyChangedEventHandler? PropertyChanged;

    public TrackRowItem(
        TrackDto track,
        int rowNumber,
        bool useUnicode,
        bool isLiked,
        bool isPlaying,
        bool showCover = false,
        CoverThumbnailCache? thumbCache = null)
    {
        Track = track;
        RowNumber = rowNumber;
        DisplayTitle = (useUnicode && !string.IsNullOrWhiteSpace(track.TitleUnicode)) ? track.TitleUnicode : track.Title;
        DisplayArtist = (useUnicode && !string.IsNullOrWhiteSpace(track.ArtistUnicode)) ? track.ArtistUnicode : track.Artist;
        SourceLine = string.Join(" · ", new[] { track.Source, string.IsNullOrWhiteSpace(track.Creator) ? "" : $"by {track.Creator}" }.Where(s => !string.IsNullOrWhiteSpace(s)));
        BpmText = track.Bpm > 0 ? track.Bpm.ToString() : "—";
        DurationText = FormatTime(track.DurationMs / 1000.0);
        _isLiked = isLiked;
        _isPlaying = isPlaying;
        CoverVisibility = showCover ? Visibility.Visible : Visibility.Collapsed;
        _thumbCache = thumbCache;
    }

    public static string FormatTime(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds <= 0) return "0:00";
        int s = (int)seconds;
        return $"{s / 60}:{s % 60:00}";
    }
}

public sealed class SidebarNavItem
{
    public string Type { get; set; } = ""; // all | favorites | recent | collection | playlist
    public string Id { get; set; } = "";
    public string Icon { get; set; } = "";
    public string Title { get; set; } = "";
    public int Count { get; set; }
    public bool CanDelete => Type == "playlist";
}
