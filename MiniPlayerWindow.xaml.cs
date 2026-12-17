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

    private static readonly Geometry GeoVolHigh = Geometry.Parse("M3,9 H7 L12,4.5 V19.5 L7,15 H3 Z M16,8.5 C17.5,10 17.5,14 16,15.5 M18.8,6 C21.5,9 21.5,15 18.8,18");
    private static readonly Geometry GeoVolLow = Geometry.Parse("M3,9 H7 L12,4.5 V19.5 L7,15 H3 Z M16,8.5 C17.5,10 17.5,14 16,15.5");
    private static readonly Geometry GeoVolMute = Geometry.Parse("M3,9 H7 L12,4.5 V19.5 L7,15 H3 Z M16,9 L21,15 M21,9 L16,15");

    private readonly Action _onPlayPause;
    private readonly Action _onPrev;
    private readonly Action _onNext;
    private readonly Action _onRepeatOneToggle;
    private readonly Action _onLike;
    private readonly Action<double> _onSeekRatio;
    private readonly Action<double> _onVolumeDelta;
    private readonly Action<double> _onVolumeSet;
    private readonly Action _onMuteToggle;
    private readonly Action _onExpand;
    private readonly Action _onHideToTray;
    private readonly Action<double, double> _onPositionSaved;
    private readonly DispatcherTimer _volBadgeTimer;
    private readonly DispatcherTimer _idleFadeTimer;
    private readonly DispatcherTimer _volHoverCloseTimer;
    private const double IdleOpacity = 0.28;
    private bool _autoFadeEnabled = true;
    private bool _suppressVolSlider;

    public MiniPlayerWindow(
        Action onPlayPause,
        Action onPrev,
        Action onNext,
        Action onRepeatOneToggle,
        Action onLike,
        Action<double> onSeekRatio,
        Action<double> onVolumeDelta,
        Action<double> onVolumeSet,
        Action onMuteToggle,
        Action onExpand,
        Action onHideToTray,
        Action<double, double> onPositionSaved)
    {
        InitializeComponent();
        _onPlayPause = onPlayPause;
        _onPrev = onPrev;
        _onNext = onNext;
        _onRepeatOneToggle = onRepeatOneToggle;
        _onLike = onLike;
        _onSeekRatio = onSeekRatio;
        _onVolumeDelta = onVolumeDelta;
        _onVolumeSet = onVolumeSet;
        _onMuteToggle = onMuteToggle;
        _onExpand = onExpand;
        _onHideToTray = onHideToTray;
        _onPositionSaved = onPositionSaved;

        _volBadgeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1100) };
        _volBadgeTimer.Tick += (_, _) =>
        {
            _volBadgeTimer.Stop();
            TxtVolBadge.Visibility = Visibility.Collapsed;
        };

        _volHoverCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        _volHoverCloseTimer.Tick += (_, _) =>
        {
            _volHoverCloseTimer.Stop();
            if (!BtnMiniVolume.IsMouseOver && !VolumePopupBorder.IsMouseOver && Mouse.Captured != MiniVolumeSlider)
            {
                VolumePopup.IsOpen = false;
            }
        };

        // Smooth auto-fade to translucent after 4 seconds without hover
        _idleFadeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _idleFadeTimer.Tick += (_, _) =>
        {
            _idleFadeTimer.Stop();
            if (_autoFadeEnabled && !IsMouseOver && !VolumePopup.IsOpen) AnimateOpacity(IdleOpacity, 600);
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
                _volHoverCloseTimer.Stop();
                VolumePopup.IsOpen = false;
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

    private void CardInnerGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        CardInnerGrid.Clip = new RectangleGeometry(new Rect(0, 0, e.NewSize.Width, e.NewSize.Height), 13, 13);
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

    public void UpdateRepeatOne(bool repeatOne)
    {
        var accent = (System.Windows.Media.Brush)FindResource("AccentBrush");
        var muted = (System.Windows.Media.Brush)FindResource("MutedBrush");
        BtnMiniRepeat.Foreground = repeatOne ? accent : muted;
        BadgeMiniRepeatOne.Visibility = repeatOne ? Visibility.Visible : Visibility.Collapsed;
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

    public void UpdateVolume(float volume, bool muted)
    {
        _suppressVolSlider = true;
        MiniVolumeSlider.Value = Math.Clamp(volume, 0f, 1f);
        _suppressVolSlider = false;

        bool isMuted = muted || volume <= 0.001f;
        var geo = isMuted ? GeoVolMute : volume < 0.45f ? GeoVolLow : GeoVolHigh;
        PathMiniVol.Data = geo;

        var accent = (System.Windows.Media.Brush)FindResource("AccentBrush");
        var mutedBrush = (System.Windows.Media.Brush)FindResource("MutedBrush");
        BtnMiniVolume.Foreground = isMuted ? accent : mutedBrush;
        TxtPopupVolPct.Text = isMuted ? "0%" : $"{(int)Math.Round(volume * 100)}%";
    }

    public void ShowVolumeBadge(float volume)
    {
        TxtVolBadge.Text = $"{(int)Math.Round(volume * 100)}%";
        TxtVolBadge.Visibility = Visibility.Visible;
        _volBadgeTimer.Stop();
        _volBadgeTimer.Start();
    }

    private void BtnMiniVolume_Click(object sender, RoutedEventArgs e)
    {
        _onMuteToggle();
    }

    private void BtnMiniVolume_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _volHoverCloseTimer.Stop();
        _idleFadeTimer.Stop();
        AnimateOpacity(1.0, 120);
        VolumePopup.IsOpen = true;
    }

    private void VolPopup_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _volHoverCloseTimer.Stop();
        _idleFadeTimer.Stop();
        AnimateOpacity(1.0, 120);
    }

    private void VolHover_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (Mouse.Captured == MiniVolumeSlider) return;
        _volHoverCloseTimer.Stop();
        _volHoverCloseTimer.Start();
    }

    private void VolumePopup_Closed(object? sender, EventArgs e)
    {
        if (_autoFadeEnabled && IsVisible && !IsMouseOver)
        {
            _idleFadeTimer.Stop();
            _idleFadeTimer.Start();
        }
    }

    private static void SetSliderFromMouse(System.Windows.Controls.Slider slider, System.Windows.Input.MouseEventArgs e)
    {
        double trackWidth = slider.ActualWidth - 13.0;
        if (trackWidth <= 1.0) return;
        double ratio = Math.Clamp((e.GetPosition(slider).X - 6.5) / trackWidth, 0.0, 1.0);
        slider.Value = Math.Clamp(slider.Minimum + ratio * (slider.Maximum - slider.Minimum), slider.Minimum, slider.Maximum);
    }

    private void MiniVolSlider_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _volHoverCloseTimer.Stop();
        SetSliderFromMouse(MiniVolumeSlider, e);
        Mouse.Capture(MiniVolumeSlider);
        e.Handled = true;
    }

    private void MiniVolSlider_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (Mouse.Captured == MiniVolumeSlider && e.LeftButton == MouseButtonState.Pressed)
        {
            SetSliderFromMouse(MiniVolumeSlider, e);
            e.Handled = true;
        }
    }

    private void MiniVolSlider_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (Mouse.Captured == MiniVolumeSlider)
        {
            SetSliderFromMouse(MiniVolumeSlider, e);
            Mouse.Capture(null);
            if (!BtnMiniVolume.IsMouseOver && !VolumePopupBorder.IsMouseOver)
            {
                _volHoverCloseTimer.Stop();
                _volHoverCloseTimer.Start();
            }
            e.Handled = true;
        }
    }

    private void MiniVolSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressVolSlider || _onVolumeSet == null) return;
        _onVolumeSet(MiniVolumeSlider.Value);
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
    private void BtnRepeat_Click(object sender, RoutedEventArgs e) => _onRepeatOneToggle();
    private void BtnLike_Click(object sender, RoutedEventArgs e) => _onLike();
    private void BtnExpand_Click(object sender, RoutedEventArgs e) => _onExpand();
    private void BtnHide_Click(object sender, RoutedEventArgs e) => _onHideToTray();
}
