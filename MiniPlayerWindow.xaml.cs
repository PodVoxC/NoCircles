using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using OsuMusicPlayer.Models;

namespace OsuMusicPlayer;

public partial class MiniPlayerWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_APPWINDOW = 0x00040000;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);

    private readonly Action _onPlayPause;
    private readonly Action _onPrev;
    private readonly Action _onNext;
    private readonly Action _onLike;
    private readonly Action<double> _onSeekRatio;
    private readonly Action<double> _onVolumeDelta;
    private readonly Action _onExpand;
    private readonly Action _onHideToTray;
    private readonly Action<double, double> _onPositionSaved;
    private readonly DispatcherTimer _volBadgeTimer;
    private readonly DispatcherTimer _idleFadeTimer;
    private const double IdleOpacity = 0.28;
    private bool _autoFadeEnabled = true;

    public MiniPlayerWindow(
        Action onPlayPause,
        Action onPrev,
        Action onNext,
        Action onLike,
        Action<double> onSeekRatio,
        Action<double> onVolumeDelta,
        Action onExpand,
        Action onHideToTray,
        Action<double, double> onPositionSaved)
    {
        InitializeComponent();
        _onPlayPause = onPlayPause;
        _onPrev = onPrev;
        _onNext = onNext;
        _onLike = onLike;
        _onSeekRatio = onSeekRatio;
        _onVolumeDelta = onVolumeDelta;
        _onExpand = onExpand;
        _onHideToTray = onHideToTray;
        _onPositionSaved = onPositionSaved;

        _volBadgeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1100) };
        _volBadgeTimer.Tick += (_, _) =>
        {
            _volBadgeTimer.Stop();
            TxtVolBadge.Visibility = Visibility.Collapsed;
        };

        // Smooth auto-fade to translucent after 4 seconds without hover
        _idleFadeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _idleFadeTimer.Tick += (_, _) =>
        {
            _idleFadeTimer.Stop();
            if (_autoFadeEnabled && !IsMouseOver) AnimateOpacity(IdleOpacity, 600);
        };

        MouseEnter += (_, _) =>
        {
            _idleFadeTimer.Stop();
            AnimateOpacity(1.0, 150);
        };

        MouseLeave += (_, _) =>
        {
            _idleFadeTimer.Stop();
            if (_autoFadeEnabled) _idleFadeTimer.Start();
        };

        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                AnimateOpacity(1.0, 120);
                _idleFadeTimer.Stop();
                if (_autoFadeEnabled && !IsMouseOver) _idleFadeTimer.Start();
            }
            else
            {
                _idleFadeTimer.Stop();
            }
        };

        // Hide mini-player from Alt+Tab switcher (WS_EX_TOOLWINDOW)
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
            exStyle = (exStyle | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW;
            SetWindowLong(hwnd, GWL_EXSTYLE, exStyle);
        };
    }

    public void SetAutoFade(bool enabled)
    {
        _autoFadeEnabled = enabled;
        _idleFadeTimer.Stop();
        if (!enabled)
        {
            AnimateOpacity(1.0, 180);
        }
        else if (IsVisible && !IsMouseOver)
        {
            _idleFadeTimer.Start();
        }
    }

    private void AnimateOpacity(double target, int durationMs)
    {
        var anim = new DoubleAnimation
        {
            To = target,
            Duration = TimeSpan.FromMilliseconds(durationMs),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        CardBorder.BeginAnimation(OpacityProperty, anim);
    }

    public void PositionWindow(double? savedLeft, double? savedTop)
    {
        var wa = SystemParameters.WorkArea;
        if (savedLeft.HasValue && savedTop.HasValue &&
            savedLeft.Value >= wa.Left - 50 && savedLeft.Value <= wa.Right - 80 &&
            savedTop.Value >= wa.Top - 20 && savedTop.Value <= wa.Bottom - 60)
        {
            Left = savedLeft.Value;
            Top = savedTop.Value;
        }
        else
        {
            Left = wa.Right - Width - 16;
            Top = wa.Bottom - Height - 16;
        }
    }

    public void UpdateTrack(string title, string artist, ImageSource? cover, bool liked, bool isPlaying)
    {
        TxtTitle.Text = title;
        TxtArtist.Text = artist;
        CoverImg.Source = cover;
        BgCover.Source = cover;
        UpdateLike(liked);
        UpdatePlayState(isPlaying);
    }

    public void UpdateLike(bool liked)
    {
        var accent = (System.Windows.Media.Brush)FindResource("AccentBrush");
        var muted = (System.Windows.Media.Brush)FindResource("MutedBrush");
        BtnLike.Foreground = liked ? accent : muted;
        PathLike.Fill = liked ? accent : System.Windows.Media.Brushes.Transparent;
    }

    public void UpdatePlayState(bool isPlaying)
    {
        PathPlay.Visibility = isPlaying ? Visibility.Collapsed : Visibility.Visible;
        PathPause.Visibility = isPlaying ? Visibility.Visible : Visibility.Collapsed;
    }

    public void UpdateProgress(double currentSec, double totalSec)
    {
        TxtTime.Text = $"{TrackRowItem.FormatTime(currentSec)} / {TrackRowItem.FormatTime(totalSec)}";
        if (totalSec > 0 && ProgressTrack.ActualWidth > 0)
        {
            double ratio = Math.Clamp(currentSec / totalSec, 0, 1);
            ProgressFill.Width = ProgressTrack.ActualWidth * ratio;
        }
        else
        {
            ProgressFill.Width = 0;
        }
    }

    public void ShowVolumeBadge(float volume)
    {
        TxtVolBadge.Text = $"{(int)Math.Round(volume * 100)}%";
        TxtVolBadge.Visibility = Visibility.Visible;
        _volBadgeTimer.Stop();
        _volBadgeTimer.Start();
    }

    private void CardBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            _onExpand();
            e.Handled = true;
            return;
        }
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try
            {
                DragMove();
                _onPositionSaved(Left, Top);
            }
            catch { }
        }
    }

    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        _onVolumeDelta(e.Delta > 0 ? 0.05 : -0.05);
        e.Handled = true;
    }

    private void ProgressTrack_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ProgressTrack.ActualWidth <= 0) return;
        double ratio = Math.Clamp(e.GetPosition(ProgressTrack).X / ProgressTrack.ActualWidth, 0, 1);
        _onSeekRatio(ratio);
        e.Handled = true;
    }

    private void BtnPlay_Click(object sender, RoutedEventArgs e) => _onPlayPause();
    private void BtnPrev_Click(object sender, RoutedEventArgs e) => _onPrev();
    private void BtnNext_Click(object sender, RoutedEventArgs e) => _onNext();
    private void BtnLike_Click(object sender, RoutedEventArgs e) => _onLike();
    private void BtnExpand_Click(object sender, RoutedEventArgs e) => _onExpand();
    private void BtnHide_Click(object sender, RoutedEventArgs e) => _onHideToTray();
}
