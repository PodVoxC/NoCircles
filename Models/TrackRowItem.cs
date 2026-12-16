using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OsuMusicPlayer.Services;

namespace OsuMusicPlayer.Models;

/// <summary>
/// Ultra-lightweight row wrapper: computes text properties on demand only for the ~15 visible rows in WPF VirtualizingStackPanel.
/// </summary>
public sealed class TrackRowItem : INotifyPropertyChanged
{
    private readonly CoverThumbnailCache? _thumbCache;
    private readonly bool _useUnicode;
    private readonly bool _showCover;
    private bool _coverRequested;
    private BitmapImage? _coverImage;

    public TrackDto Track { get; }
    public int RowNumber { get; }

    public string DisplayTitle =>
        (_useUnicode && !string.IsNullOrEmpty(Track.TitleUnicode)) ? Track.TitleUnicode : Track.Title;

    public string DisplayArtist =>
        (_useUnicode && !string.IsNullOrEmpty(Track.ArtistUnicode)) ? Track.ArtistUnicode : Track.Artist;

    public string SourceLine
    {
        get
        {
            bool hasSrc = !string.IsNullOrEmpty(Track.Source);
            bool hasCre = !string.IsNullOrEmpty(Track.Creator);
            if (hasSrc && hasCre) return $"{Track.Source} · by {Track.Creator}";
            if (hasSrc) return Track.Source;
            if (hasCre) return $"by {Track.Creator}";
            return "";
        }
    }

    public string BpmText => Track.Bpm > 0 ? Track.Bpm.ToString() : "—";
    public string DurationText => FormatTime(Track.DurationMs / 1000.0);
    public Visibility CoverVisibility => _showCover ? Visibility.Visible : Visibility.Collapsed;

    public ImageSource? CoverImage
    {
        get
        {
            if (!_showCover || _thumbCache == null) return null;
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
        _useUnicode = useUnicode;
        _isLiked = isLiked;
        _isPlaying = isPlaying;
        _showCover = showCover;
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
