using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using OsuMusicPlayer.Models;
using OsuMusicPlayer.Services;

namespace OsuMusicPlayer;

public partial class MainWindow : Window
{
    private const int WM_HOTKEY = 0x0312;
    private const int HK_PLAYPAUSE = 9001;
    private const int HK_NEXT = 9002;
    private const int HK_PREV = 9003;
    private const uint VK_MEDIA_NEXT_TRACK = 0xB0;
    private const uint VK_MEDIA_PREV_TRACK = 0xB1;
    private const uint VK_MEDIA_PLAY_PAUSE = 0xB3;

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly string _dataDir;
    private readonly AppSettingsService _settingsSvc;
    private readonly OsuLibraryService _library;
    private readonly CoverThumbnailCache _thumbCache;
    private readonly UserDataService _userData;
    private readonly AudioPlayerService _audio;
    private readonly UpdateService _updater;
    private readonly DiscordRpcService _discordRpc;
    private UpdateInfo? _pendingUpdate;
    private bool _isUpdating;

    private readonly DispatcherTimer _uiTimer;
    private readonly DispatcherTimer _searchDebounce;
    private readonly DispatcherTimer _toastTimer;
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private MiniPlayerWindow? _miniPlayer;
    private int _savePosTickCounter;
    private bool _restoredLastSession;
    private bool _reallyExiting;

    // Library & view state
    private List<TrackDto> _allTracks = new();
    private Dictionary<string, TrackDto> _trackByKey = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<int, double> _randomSeed = new();
    private HashSet<string> _favSet = new(StringComparer.OrdinalIgnoreCase);

    private string _viewType = "all"; // all | favorites | recent | collection | playlist
    private string _viewId = "";
    private string _viewTitle = "Все треки";
    private List<TrackDto> _filteredTracks = new();
    private List<TrackRowItem> _displayedRows = new();

    // Playback state
    private TrackDto? _currentTrack;
    private List<TrackDto> _playContext = new();
    private List<TrackDto> _playOrder = new();
    private int _playOrderIndex = -1;
    private readonly List<TrackDto> _playHistory = new();
    private int _historyPos = -1;
    private readonly ObservableCollection<TrackRowItem> _manualQueue = new();
    private readonly List<(TrackRowItem Row, int OrderIndex)> _upNextEntries = new();
    private readonly Random _rng = new();
    private bool _isSeeking;
    private bool _suppressNavSelect;
    private bool _suppressSortSelect;
    private bool _suppressSearchSave;
    private bool _suppressSpeedSlider;
    private bool _suppressSettingsSync;
    private bool _suppressDeactivateMini;
    private bool _queueVisible;
    private string _prevNonOneRepeatMode = "all";

    public MainWindow()
    {
        InitializeComponent();
        App.EnableDarkTitleBar(this);

        string appDir = AppContext.BaseDirectory;
        _dataDir = AppSettingsService.ResolveWritableDataDir(appDir);

        _settingsSvc = new AppSettingsService(_dataDir);
        Loc.SetLanguage(_settingsSvc.Settings.Language);
        _viewTitle = Loc.T("nav_all");
        string osuDir = AppSettingsService.DetectOsuDir(appDir, _settingsSvc.Settings.OsuDir);
        _library = new OsuLibraryService(osuDir, loadImmediately: false);
        _thumbCache = new CoverThumbnailCache(_library);
        _userData = new UserDataService(_dataDir);
        _audio = new AudioPlayerService();
        _updater = new UpdateService();
        _discordRpc = new DiscordRpcService(_settingsSvc.Settings.DiscordRpcEnabled);

        _audio.TrackEnded += () => Dispatcher.BeginInvoke(() => PlayNext(fromEnded: true));
        _audio.PlaybackError += err => Dispatcher.BeginInvoke(() =>
        {
            ShowToast(Loc.F("toast_play_err", err));
            PlayNext(fromEnded: true);
        });

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _uiTimer.Tick += UiTimer_Tick;
        _uiTimer.Start();

        _searchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _searchDebounce.Tick += (_, _) =>
        {
            _searchDebounce.Stop();
            RebuildFilteredList();
        };

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1800) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            var fadeOut = new System.Windows.Media.Animation.DoubleAnimation
            {
                To = 0,
                Duration = TimeSpan.FromMilliseconds(220)
            };
            fadeOut.Completed += (_, _) =>
            {
                if (!_toastTimer.IsEnabled) ToastBorder.Visibility = Visibility.Collapsed;
            };
            ToastBorder.BeginAnimation(OpacityProperty, fadeOut);
        };

        QueueListBox.ItemsSource = _manualQueue;

        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
        SourceInitialized += MainWindow_SourceInitialized;
        Deactivated += MainWindow_Deactivated;
        Activated += MainWindow_Activated;

        if (App.StartMinimized)
        {
            ShowInTaskbar = false;
            WindowState = WindowState.Minimized;
        }
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        var source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        source?.AddHook(WndProc);
        var hwnd = new WindowInteropHelper(this).Handle;
        RegisterHotKey(hwnd, HK_PLAYPAUSE, 0, VK_MEDIA_PLAY_PAUSE);
        RegisterHotKey(hwnd, HK_NEXT, 0, VK_MEDIA_NEXT_TRACK);
        RegisterHotKey(hwnd, HK_PREV, 0, VK_MEDIA_PREV_TRACK);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (id == HK_PLAYPAUSE) { TogglePlayPause(); handled = true; }
            else if (id == HK_NEXT) { PlayNext(false); handled = true; }
            else if (id == HK_PREV) { PlayPrev(); handled = true; }
        }
        return IntPtr.Zero;
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        SetupTrayIcon();

        if (App.StartMinimized)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                Hide();
                ShowInTaskbar = true;
            });
        }

        // Restore saved settings
        var s = _settingsSvc.Settings;
        _audio.Volume = s.Volume;
        VolumeSlider.Value = s.Volume;
        _suppressSpeedSlider = true;
        SpeedSlider.Value = Math.Clamp(s.Speed, 0.5, 2.0);
        ChkPreservePitch.IsChecked = s.PreservePitch;
        _suppressSpeedSlider = false;
        _audio.SetSpeedAndPitch(s.Speed, s.PreservePitch);

        _suppressSortSelect = true;
        foreach (ComboBoxItem item in CmbSort.Items)
        {
            if (item.Tag?.ToString() == s.SortMode) { CmbSort.SelectedItem = item; break; }
        }
        if (CmbSort.SelectedItem == null) CmbSort.SelectedIndex = 0;
        _suppressSortSelect = false;

        UpdateToggleButtons();
        ApplySidebarVisibility();
        UpdateVolumeUI();
        UpdateSpeedUI();
        ApplyLanguage();

        // Restore saved search query before library loads (so it filters immediately once ready)
        if (!string.IsNullOrEmpty(s.LastSearchQuery))
        {
            _suppressSearchSave = true;
            TxtSearch.Text = s.LastSearchQuery;
            TxtSearchHint.Visibility = Visibility.Collapsed;
            BtnClearSearch.Visibility = Visibility.Visible;
            _suppressSearchSave = false;
        }

        // Show window IMMEDIATELY, then scan library asynchronously on a background thread!
        TxtLibStats.Text = Loc.T("scanning_lib");
        TxtViewCount.Text = Loc.T("loading_tracks");
        EmptyStatePanel.Visibility = Visibility.Visible;
        TxtEmptyMsg.Text = Loc.T("scan_wait");
        BtnEmptyPickFolder.Visibility = Visibility.Collapsed;

        _ = Task.Run(() => _library.Reload()).ContinueWith(t =>
        {
            Dispatcher.Invoke(() =>
            {
                if (t.IsCompletedSuccessfully)
                {
                    ApplySnapshot(t.Result);
                }
                else
                {
                    TxtLibStats.Text = Loc.T("scan_err");
                    TxtEmptyMsg.Text = Loc.T("scan_err_msg");
                    BtnEmptyPickFolder.Visibility = Visibility.Visible;
                }
            });
        });

        _ = CheckForUpdatesAsync(silent: true);
    }

    private async Task CheckForUpdatesAsync(bool silent)
    {
        var info = await _updater.CheckForUpdateAsync();
        Dispatcher.Invoke(() =>
        {
            if (info != null)
            {
                _pendingUpdate = info;
                BtnUpdate.Content = Loc.F("upd_btn", info.TagName);
                BtnUpdate.Visibility = Visibility.Visible;
                ShowToast(Loc.F("upd_avail", info.TagName));
            }
            else if (!silent)
            {
                ShowToast(Loc.F("upd_latest", _updater.CurrentVersionString));
            }
        });
    }

    private async void BtnUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate == null || _isUpdating) return;

        string notes = string.IsNullOrWhiteSpace(_pendingUpdate.ReleaseNotes)
            ? ""
            : Loc.F("upd_whatsnew", _pendingUpdate.ReleaseNotes);
        string mbUnit = Loc.IsEn ? "MB" : "МБ";
        string sizeMb = _pendingUpdate.SizeBytes > 0 ? $" (~{_pendingUpdate.SizeBytes / 1048576.0:0.0} {mbUnit})" : "";

        var answer = System.Windows.MessageBox.Show(
            Loc.F("upd_confirm", _updater.CurrentVersionString, _pendingUpdate.TagName, sizeMb, notes),
            Loc.T("upd_title"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Information);

        if (answer != MessageBoxResult.Yes) return;

        _isUpdating = true;
        BtnUpdate.IsEnabled = false;
        BtnUpdate.Content = "⬇ 0%...";

        var progress = new Progress<double>(p =>
        {
            BtnUpdate.Content = $"⬇ {(int)(p * 100)}%...";
        });

        var (ok, err) = await _updater.DownloadAndLaunchUpdaterAsync(_pendingUpdate, progress);
        if (!ok)
        {
            _isUpdating = false;
            BtnUpdate.IsEnabled = true;
            BtnUpdate.Content = Loc.F("upd_btn", _pendingUpdate.TagName);
            System.Windows.MessageBox.Show(Loc.F("upd_fail", err ?? ""), "NoCircles", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        ExitApp();
    }

    private void SetupTrayIcon()
    {
        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Icon = CreateTrayIcon(),
            Text = $"NoCircles {_updater.CurrentVersionString}",
            Visible = true
        };

        RebuildTrayMenu();
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(RestoreFromTray);
        _trayIcon.MouseClick += (_, me) =>
        {
            if (me.Button == System.Windows.Forms.MouseButtons.Left)
                Dispatcher.Invoke(RestoreFromTray);
        };
    }

    private void RebuildTrayMenu()
    {
        if (_trayIcon == null) return;
        var oldMenu = _trayIcon.ContextMenuStrip;
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add(Loc.T("tray_open"), null, (_, _) => Dispatcher.Invoke(RestoreFromTray));
        menu.Items.Add(Loc.T("tray_mini"), null, (_, _) => Dispatcher.Invoke(OpenMiniPlayer));
        menu.Items.Add(Loc.T("tray_playpause"), null, (_, _) => Dispatcher.Invoke(TogglePlayPause));
        menu.Items.Add(Loc.T("tray_next"), null, (_, _) => Dispatcher.Invoke(() => PlayNext(false)));
        menu.Items.Add(Loc.T("tray_updates"), null, (_, _) => Dispatcher.Invoke(() => { RestoreFromTray(); _ = CheckForUpdatesAsync(silent: false); }));
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add(Loc.T("tray_exit"), null, (_, _) => Dispatcher.Invoke(ExitApp));
        _trayIcon.ContextMenuStrip = menu;
        oldMenu?.Dispose();
    }

    private void MainWindow_Activated(object? sender, EventArgs e)
    {
        // Hide floating mini-player automatically when user returns to the main window
        if (_miniPlayer is { IsVisible: true })
        {
            _miniPlayer.Hide();
        }
    }

    private void MainWindow_Deactivated(object? sender, EventArgs e)
    {
        if (_reallyExiting || _suppressDeactivateMini) return;
        if (!_settingsSvc.Settings.MiniOnDeactivate) return;
        if (!IsVisible) return;
        if (OwnedWindows.Count > 0) return;

        // Defer slightly so if focus moved to an internal popup or modal dialog we don't flash mini-player
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (_reallyExiting || _suppressDeactivateMini || IsActive || !IsVisible) return;
            if (OwnedWindows.Count > 0) return;
            if (SpeedPopup.IsOpen) return;
            ShowMiniPlayerOverlay(hideMainWindow: false);
        });
    }

    private void RestoreFromTray()
    {
        _miniPlayer?.Hide();
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void BtnMiniPlayer_Click(object sender, RoutedEventArgs e) => OpenMiniPlayer();

    private void OpenMiniPlayer() => ShowMiniPlayerOverlay(hideMainWindow: true);

    private void ShowMiniPlayerOverlay(bool hideMainWindow)
    {
        if (_miniPlayer == null)
        {
            _miniPlayer = new MiniPlayerWindow(
                onPlayPause: TogglePlayPause,
                onPrev: PlayPrev,
                onNext: () => PlayNext(false),
                onRepeatOneToggle: ToggleRepeatOne,
                onLike: () => { if (_currentTrack != null) ToggleFavorite(_currentTrack); },
                onSeekRatio: ratio =>
                {
                    if (_audio.HasTrack && _audio.TotalTime.TotalSeconds > 0)
                    {
                        double sec = ratio * _audio.TotalTime.TotalSeconds;
                        _audio.Seek(TimeSpan.FromSeconds(sec));
                        SaveLastPlaybackPosition(forceSave: true);
                        UpdateDiscordPresence();
                    }
                },
                onVolumeDelta: delta =>
                {
                    VolumeSlider.Value = Math.Clamp(VolumeSlider.Value + delta, 0.0, 1.0);
                    _miniPlayer?.ShowVolumeBadge(_audio.Volume);
                },
                onVolumeSet: val =>
                {
                    VolumeSlider.Value = Math.Clamp(val, 0.0, 1.0);
                },
                onMuteToggle: () => BtnMute_Click(this, new RoutedEventArgs()),
                onExpand: RestoreFromTray,
                onHideToTray: () => _miniPlayer?.Hide(),
                onPositionSaved: (l, t) =>
                {
                    _settingsSvc.Settings.MiniLeft = l;
                    _settingsSvc.Settings.MiniTop = t;
                    _settingsSvc.Save();
                });
            _miniPlayer.PositionWindow(_settingsSvc.Settings.MiniLeft, _settingsSvc.Settings.MiniTop);
        }

        _miniPlayer.SetAutoFade(_settingsSvc.Settings.MiniPlayerAutoFade);
        SyncMiniPlayerFull();
        if (hideMainWindow) Hide();
        if (!_miniPlayer.IsVisible)
        {
            _miniPlayer.Show();
        }
    }

    private void SyncMiniPlayerFull()
    {
        if (_miniPlayer == null) return;
        bool uni = _settingsSvc.Settings.UseUnicode;
        string title = _currentTrack != null ? DisplayTitle(_currentTrack, uni) : Loc.T("nothing_playing");
        string artist = _currentTrack != null ? DisplayArtist(_currentTrack, uni) : "NoCircles";
        bool liked = _currentTrack != null && _favSet.Contains(_currentTrack.Key);
        _miniPlayer.UpdateTrack(title, artist, BarCoverImage.Source, liked, _audio.IsPlaying);
        _miniPlayer.UpdateRepeatOne(_settingsSvc.Settings.RepeatMode == "one");
        _miniPlayer.UpdateVolume(_audio.Volume, _audio.Muted);
        if (_audio.HasTrack)
            _miniPlayer.UpdateProgress(_audio.CurrentTime.TotalSeconds, _audio.TotalTime.TotalSeconds);
    }

    private void SaveLastPlaybackPosition(bool forceSave)
    {
        _settingsSvc.Settings.LastSearchQuery = TxtSearch.Text ?? "";
        _settingsSvc.Settings.LastViewType = _viewType;
        _settingsSvc.Settings.LastViewId = _viewId;
        if (_currentTrack != null)
        {
            _settingsSvc.Settings.LastTrackKey = _currentTrack.Key;
            _settingsSvc.Settings.LastPositionSec = _audio.HasTrack ? Math.Round(_audio.CurrentTime.TotalSeconds, 1) : 0;
        }
        if (forceSave) _settingsSvc.Save();
    }

    private void SaveSessionQueue()
    {
        const int MaxSavedPlayOrder = 2000;
        var state = new SessionQueueState
        {
            ManualQueueKeys = _manualQueue.Select(r => r.Track.Key).ToList()
        };

        int total = _playOrder.Count;
        if (total > 0)
        {
            if (total <= MaxSavedPlayOrder)
            {
                state.PlayOrderKeys = new List<string>(total);
                for (int i = 0; i < total; i++) state.PlayOrderKeys.Add(_playOrder[i].Key);
                state.PlayOrderIndex = _playOrderIndex;
            }
            else
            {
                int cur = _playOrderIndex >= 0 && _playOrderIndex < total ? _playOrderIndex : 0;
                int before = Math.Min(100, cur);
                int start = cur - before;
                state.PlayOrderKeys = new List<string>(MaxSavedPlayOrder);
                for (int i = 0; i < MaxSavedPlayOrder; i++)
                {
                    int idx = (start + i) % total;
                    state.PlayOrderKeys.Add(_playOrder[idx].Key);
                }
                state.PlayOrderIndex = _playOrderIndex >= 0 ? before : -1;
            }
        }

        _settingsSvc.SaveQueueState(state);
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        SaveLastPlaybackPosition(forceSave: true);
        SaveSessionQueue();
        if (!_reallyExiting)
        {
            e.Cancel = true;
            OpenMiniPlayer();
            return;
        }
        CleanupResources();
    }

    private void ExitApp()
    {
        SaveLastPlaybackPosition(forceSave: true);
        SaveSessionQueue();
        _reallyExiting = true;
        CleanupResources();
        System.Windows.Application.Current.Shutdown();
    }

    private void CleanupResources()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                UnregisterHotKey(hwnd, HK_PLAYPAUSE);
                UnregisterHotKey(hwnd, HK_NEXT);
                UnregisterHotKey(hwnd, HK_PREV);
            }
        }
        catch { }

        _uiTimer.Stop();
        try { _miniPlayer?.Close(); } catch { }
        _miniPlayer = null;
        _discordRpc.Dispose();
        _audio.Dispose();
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
    }

    // --- Library & Navigation ---
    private void ApplySnapshot(LibrarySnapshot snap)
    {
        _allTracks = snap.Tracks;
        _trackByKey = new Dictionary<string, TrackDto>(_allTracks.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var t in _allTracks)
            _trackByKey[t.Key] = t;

        TxtLibStats.Text = Loc.TracksCount(_allTracks.Count);
        SyncFavSet();
        if (!_restoredLastSession) RestoreSavedViewSelection(snap);
        RebuildSidebar();
        RebuildFilteredList();
        TryRestoreLastSessionTrack();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Aggressive, true, true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Aggressive, true, true);
    }

    private void RestoreSavedViewSelection(LibrarySnapshot snap)
    {
        var s = _settingsSvc.Settings;
        string vt = s.LastViewType ?? "all";
        string vid = s.LastViewId ?? "";

        if (vt == "favorites")
        {
            _viewType = "favorites";
            _viewId = "";
            _viewTitle = Loc.T("nav_favorites");
        }
        else if (vt == "recent")
        {
            _viewType = "recent";
            _viewId = "";
            _viewTitle = Loc.T("nav_recent");
        }
        else if (vt == "playlist")
        {
            var pl = _userData.GetState().Playlists.FirstOrDefault(p => p.Id == vid);
            if (pl != null)
            {
                _viewType = "playlist";
                _viewId = pl.Id;
                _viewTitle = pl.Name;
                return;
            }
            _viewType = "all";
            _viewId = "";
            _viewTitle = Loc.T("nav_all");
        }
        else if (vt == "collection" && int.TryParse(vid, out int cid))
        {
            var col = snap.Collections.FirstOrDefault(c => c.Id == cid);
            if (col != null)
            {
                _viewType = "collection";
                _viewId = vid;
                _viewTitle = col.Name;
                return;
            }
            _viewType = "all";
            _viewId = "";
            _viewTitle = Loc.T("nav_all");
        }
        else
        {
            _viewType = "all";
            _viewId = "";
            _viewTitle = Loc.T("nav_all");
        }
    }

    private void TryRestoreLastSessionTrack()
    {
        if (_restoredLastSession || _currentTrack != null) return;
        _restoredLastSession = true;

        var s = _settingsSvc.Settings;
        bool uni = s.UseUnicode;

        // 1. Restore saved queue (manual +Q items and playOrder, e.g. from search or shuffle)
        var qState = _settingsSvc.LoadQueueState();
        _manualQueue.Clear();
        if (qState.ManualQueueKeys is { Count: > 0 })
        {
            int num = 1;
            foreach (var key in qState.ManualQueueKeys)
            {
                if (_trackByKey.TryGetValue(key, out var t))
                    _manualQueue.Add(new TrackRowItem(t, num++, uni, _favSet.Contains(t.Key), false));
            }
        }

        int restoredIdx = -1;
        var restoredOrder = new List<TrackDto>();
        if (qState.PlayOrderKeys is { Count: > 0 })
        {
            for (int i = 0; i < qState.PlayOrderKeys.Count; i++)
            {
                if (_trackByKey.TryGetValue(qState.PlayOrderKeys[i], out var t))
                {
                    if (i == qState.PlayOrderIndex) restoredIdx = restoredOrder.Count;
                    restoredOrder.Add(t);
                }
            }
        }

        if (restoredOrder.Count > 0)
        {
            _playOrder = restoredOrder;
            _playOrderIndex = restoredIdx;
            _playContext = new List<TrackDto>(_playOrder);
        }

        // 2. Restore last track & exact playback position (paused)
        if (!string.IsNullOrWhiteSpace(s.LastTrackKey) && _trackByKey.TryGetValue(s.LastTrackKey, out var track))
        {
            var startPos = TimeSpan.FromSeconds(Math.Max(0, s.LastPositionSec));
            if (_audio.LoadPaused(_library.GetAudioPath(track), startPos))
            {
                _currentTrack = track;
                if (_playOrder.Count == 0)
                {
                    _playContext = new List<TrackDto>(_filteredTracks);
                    RebuildPlayOrder(track, saveQueue: false);
                }
                else if (_playOrderIndex < 0 || _playOrderIndex >= _playOrder.Count || _playOrder[_playOrderIndex].Id != track.Id)
                {
                    int found = _playOrder.FindIndex(t => t.Id == track.Id);
                    if (found >= 0) _playOrderIndex = found;
                }

                UpdateNowPlayingUI();
                UpdatePlayingRowHighlights();

                double curSec = _audio.CurrentTime.TotalSeconds;
                double totSec = _audio.TotalTime.TotalSeconds;
                TxtTimeCurrent.Text = TrackRowItem.FormatTime(curSec);
                TxtTimeTotal.Text = TrackRowItem.FormatTime(totSec);
                if (totSec > 0) SeekSlider.Value = Math.Clamp((curSec / totSec) * 1000.0, 0, 1000);
                SyncMiniPlayerFull();
            }
        }

        RefreshUpNextQueue();
    }

    private void SyncFavSet()
    {
        var ud = _userData.GetState();
        _favSet = new HashSet<string>(ud.Favorites, StringComparer.OrdinalIgnoreCase);
    }

    private void RebuildSidebar()
    {
        var ud = _userData.GetState();
        var snap = _library.GetSnapshot();

        _suppressNavSelect = true;

        var mainItems = new List<SidebarNavItem>
        {
            new() { Type = "all", Id = "", Icon = "♫", Title = Loc.T("nav_all"), Count = _allTracks.Count },
            new() { Type = "favorites", Id = "", Icon = "♥", Title = Loc.T("nav_favorites"), Count = ud.Favorites.Count },
            new() { Type = "recent", Id = "", Icon = "◷", Title = Loc.T("nav_recent"), Count = ud.Recent.Count }
        };
        NavMainList.ItemsSource = mainItems;

        var plItems = ud.Playlists.Select(p => new SidebarNavItem
        {
            Type = "playlist",
            Id = p.Id,
            Icon = "▤",
            Title = p.Name,
            Count = p.TrackKeys.Count
        }).ToList();
        NavPlaylistList.ItemsSource = plItems;

        var colItems = snap.Collections.Select(c => new SidebarNavItem
        {
            Type = "collection",
            Id = c.Id.ToString(),
            Icon = "◎",
            Title = c.Name,
            Count = c.TrackCount
        }).ToList();
        NavCollectionList.ItemsSource = colItems;

        // Re-select active item
        NavMainList.SelectedItem = mainItems.FirstOrDefault(x => x.Type == _viewType);
        NavPlaylistList.SelectedItem = _viewType == "playlist" ? plItems.FirstOrDefault(x => x.Id == _viewId) : null;
        NavCollectionList.SelectedItem = _viewType == "collection" ? colItems.FirstOrDefault(x => x.Id == _viewId) : null;

        _suppressNavSelect = false;
    }

    // --- Custom Titlebar & Sidebar Toggle ---
    private void BtnWinMinimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void BtnWinMaximize_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void BtnWinClose_Click(object sender, RoutedEventArgs e) => Close();

    private static readonly Geometry GeoWinMax = Geometry.Parse("M0.5,0.5 H9.5 V9.5 H0.5 Z");
    private static readonly Geometry GeoWinRestore = Geometry.Parse("M2.5,0.5 H9.5 V7.5 M0.5,2.5 H7.5 V9.5 H0.5 Z");
    private static readonly Geometry GeoVolHigh = Geometry.Parse("M3,9 H7 L12,4.5 V19.5 L7,15 H3 Z M16,8.5 C17.5,10 17.5,14 16,15.5 M18.8,6 C21.5,9 21.5,15 18.8,18");
    private static readonly Geometry GeoVolLow = Geometry.Parse("M3,9 H7 L12,4.5 V19.5 L7,15 H3 Z M16,8.5 C17.5,10 17.5,14 16,15.5");
    private static readonly Geometry GeoVolMute = Geometry.Parse("M3,9 H7 L12,4.5 V19.5 L7,15 H3 Z M16,9 L21,15 M21,9 L16,15");

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        bool max = WindowState == WindowState.Maximized;
        RootBorder.Margin = max ? new Thickness(7) : new Thickness(0);
        RootBorder.BorderThickness = max ? new Thickness(0) : new Thickness(1);
        PathWinMaximize.Data = max ? GeoWinRestore : GeoWinMax;
        BtnWinMaximize.ToolTip = max ? "Восстановить" : "Развернуть";
    }

    private void BtnToggleSidebar_Click(object sender, RoutedEventArgs e)
    {
        _settingsSvc.Settings.SidebarVisible = !_settingsSvc.Settings.SidebarVisible;
        _settingsSvc.Save();
        ApplySidebarVisibility();
    }

    private void ApplySidebarVisibility()
    {
        bool vis = _settingsSvc.Settings.SidebarVisible;
        SidebarCol.Width = vis ? new GridLength(264) : new GridLength(0);
        SidebarPanel.Visibility = vis ? Visibility.Visible : Visibility.Collapsed;
        BtnToggleSidebar.Foreground = vis
            ? (System.Windows.Media.Brush)FindResource("AccentBrush")
            : (System.Windows.Media.Brush)FindResource("MutedBrush");
    }

    private void SidebarList_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        SidebarScroll.ScrollToVerticalOffset(SidebarScroll.VerticalOffset - e.Delta * 0.5);
        e.Handled = true;
    }

    private void NavList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressNavSelect) return;
        if (sender is not System.Windows.Controls.ListBox lb || lb.SelectedItem is not SidebarNavItem item) return;

        _suppressNavSelect = true;
        if (lb != NavMainList) NavMainList.SelectedItem = null;
        if (lb != NavPlaylistList) NavPlaylistList.SelectedItem = null;
        if (lb != NavCollectionList) NavCollectionList.SelectedItem = null;
        _suppressNavSelect = false;

        _viewType = item.Type;
        _viewId = item.Id;
        _viewTitle = item.Title;
        TxtViewTitle.Text = _viewTitle;
        _settingsSvc.Settings.LastViewType = _viewType;
        _settingsSvc.Settings.LastViewId = _viewId;
        _settingsSvc.Save();
        RebuildFilteredList();
    }

    private List<TrackDto> GetBaseTracksForView()
    {
        var ud = _userData.GetState();
        if (_viewType == "all") return _allTracks;
        if (_viewType == "favorites")
            return ud.Favorites.Select(k => _trackByKey.TryGetValue(k, out var t) ? t : null).Where(t => t != null).Cast<TrackDto>().ToList();
        if (_viewType == "recent")
            return ud.Recent.Select(k => _trackByKey.TryGetValue(k, out var t) ? t : null).Where(t => t != null).Cast<TrackDto>().ToList();
        if (_viewType == "collection" && int.TryParse(_viewId, out int cid))
            return _allTracks.Where(t => t.Collections != null && Array.IndexOf(t.Collections, cid) >= 0).ToList();
        if (_viewType == "playlist")
        {
            var pl = ud.Playlists.FirstOrDefault(p => p.Id == _viewId);
            if (pl == null) return new List<TrackDto>();
            return pl.TrackKeys.Select(k => _trackByKey.TryGetValue(k, out var t) ? t : null).Where(t => t != null).Cast<TrackDto>().ToList();
        }
        return _allTracks;
    }

    private void RebuildFilteredList()
    {
        var baseList = GetBaseTracksForView();
        string q = (TxtSearch.Text ?? "").Trim().ToLowerInvariant();

        if (string.IsNullOrEmpty(q))
        {
            _filteredTracks = new List<TrackDto>(baseList);
        }
        else if (q.StartsWith("artist:", StringComparison.OrdinalIgnoreCase))
        {
            string aq = q[7..].Trim();
            if (string.IsNullOrEmpty(aq))
            {
                _filteredTracks = new List<TrackDto>(baseList);
            }
            else
            {
                _filteredTracks = baseList.Where(t =>
                    t.Artist.Equals(aq, StringComparison.OrdinalIgnoreCase) ||
                    t.ArtistUnicode.Equals(aq, StringComparison.OrdinalIgnoreCase) ||
                    (aq.Length >= 3 && (t.Artist.Contains(aq, StringComparison.OrdinalIgnoreCase) ||
                                        t.ArtistUnicode.Contains(aq, StringComparison.OrdinalIgnoreCase)))).ToList();
            }
        }
        else
        {
            var terms = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var termBytes = terms.Select(t => Encoding.UTF8.GetBytes(t)).ToArray();
            _filteredTracks = baseList.Where(t =>
            {
                for (int i = 0; i < terms.Length; i++)
                {
                    string term = terms[i];
                    if (!t.Title.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                        !t.Artist.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                        !t.TitleUnicode.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                        !t.ArtistUnicode.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                        !t.Source.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                        !t.Creator.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                        !t.MatchesTag(termBytes[i]))
                        return false;
                }
                return true;
            }).ToList();
        }

        string sortMode = _settingsSvc.Settings.SortMode;
        bool useUni = _settingsSvc.Settings.UseUnicode;
        if (!(_viewType == "recent" && sortMode == "added"))
        {
            if (sortMode == "added")
                _filteredTracks.Sort((a, b) => b.AddedTicks.CompareTo(a.AddedTicks));
            else if (sortMode == "title")
                _filteredTracks.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(DisplayTitle(a, useUni), DisplayTitle(b, useUni)));
            else if (sortMode == "artist")
                _filteredTracks.Sort((a, b) =>
                {
                    int c = StringComparer.OrdinalIgnoreCase.Compare(DisplayArtist(a, useUni), DisplayArtist(b, useUni));
                    return c != 0 ? c : StringComparer.OrdinalIgnoreCase.Compare(DisplayTitle(a, useUni), DisplayTitle(b, useUni));
                });
            else if (sortMode == "duration")
                _filteredTracks.Sort((a, b) => b.DurationMs.CompareTo(a.DurationMs));
            else if (sortMode == "bpm")
                _filteredTracks.Sort((a, b) => b.Bpm.CompareTo(a.Bpm));
            else if (sortMode == "random")
            {
                if (_randomSeed.Count < _allTracks.Count) RegenerateRandomSeed();
                _filteredTracks.Sort((a, b) =>
                    (_randomSeed.TryGetValue(a.Id, out var ra) ? ra : 0).CompareTo(_randomSeed.TryGetValue(b.Id, out var rb) ? rb : 0));
            }
        }

        _displayedRows = new List<TrackRowItem>(_filteredTracks.Count);
        int curId = _currentTrack?.Id ?? -1;
        bool showCovers = _settingsSvc.Settings.ShowListCovers;
        for (int i = 0; i < _filteredTracks.Count; i++)
        {
            var t = _filteredTracks[i];
            _displayedRows.Add(new TrackRowItem(t, i + 1, useUni, _favSet.Contains(t.Key), t.Id == curId, showCovers, _thumbCache));
        }

        TrackListView.ItemsSource = _displayedRows;
        string rawSearch = TxtSearch.Text ?? "";
        if (!_suppressSearchSave && _restoredLastSession && _settingsSvc.Settings.LastSearchQuery != rawSearch)
        {
            _settingsSvc.Settings.LastSearchQuery = rawSearch;
            _settingsSvc.Save();
        }
        if (q.StartsWith("artist:", StringComparison.OrdinalIgnoreCase) && rawSearch.Trim().Length > 7)
            TxtViewTitle.Text = rawSearch.Trim()[7..].Trim();
        else
            TxtViewTitle.Text = _viewTitle;
        TxtViewCount.Text = Loc.TracksCount(_filteredTracks.Count);

        bool empty = _filteredTracks.Count == 0;
        EmptyStatePanel.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        if (empty && _allTracks.Count == 0)
        {
            TxtEmptyMsg.Text = Loc.T("empty_no_osu");
            BtnEmptyPickFolder.Visibility = Visibility.Visible;
        }
        else
        {
            TxtEmptyMsg.Text = Loc.T("empty_not_found");
            BtnEmptyPickFolder.Visibility = Visibility.Collapsed;
        }
    }

    private void RegenerateRandomSeed()
    {
        _randomSeed.Clear();
        foreach (var t in _allTracks) _randomSeed[t.Id] = _rng.NextDouble();
    }

    private static string DisplayTitle(TrackDto t, bool uni) =>
        (uni && !string.IsNullOrWhiteSpace(t.TitleUnicode)) ? t.TitleUnicode : t.Title;

    private static string DisplayArtist(TrackDto t, bool uni) =>
        (uni && !string.IsNullOrWhiteSpace(t.ArtistUnicode)) ? t.ArtistUnicode : t.Artist;

        // --- Queue & Play Order Generation ---
    private void RebuildPlayOrder(TrackDto? anchorTrack, bool saveQueue = true)
    {
        var source = _playContext.Count > 0 ? _playContext : _filteredTracks;
        _playOrder = new List<TrackDto>(source);

        if (_playOrder.Count == 0)
        {
            _playOrderIndex = -1;
            RefreshUpNextQueue();
            if (saveQueue) SaveSessionQueue();
            return;
        }

        if (_settingsSvc.Settings.Shuffle)
        {
            // Fisher-Yates shuffle
            for (int i = _playOrder.Count - 1; i > 0; i--)
            {
                int j = _rng.Next(i + 1);
                (_playOrder[i], _playOrder[j]) = (_playOrder[j], _playOrder[i]);
            }

            if (anchorTrack != null)
            {
                int idx = _playOrder.FindIndex(t => t.Id == anchorTrack.Id);
                if (idx > 0)
                {
                    (_playOrder[0], _playOrder[idx]) = (_playOrder[idx], _playOrder[0]);
                }
                _playOrderIndex = idx >= 0 ? 0 : -1;
            }
            else
            {
                _playOrderIndex = -1;
            }
        }
        else
        {
            _playOrderIndex = anchorTrack != null ? _playOrder.FindIndex(t => t.Id == anchorTrack.Id) : -1;
        }

        RefreshUpNextQueue();
        if (saveQueue) SaveSessionQueue();
    }

    private void RefreshUpNextQueue()
    {
        ManualQueueSection.Visibility = _manualQueue.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        bool shuf = _settingsSvc.Settings.Shuffle;
        TxtUpNextHeader.Text = shuf ? Loc.T("queue_next_shuffle") : Loc.T("queue_next_list");

        _upNextEntries.Clear();
        var items = new List<TrackRowItem>(50);
        if (_playOrder.Count > 0)
        {
            bool uni = _settingsSvc.Settings.UseUnicode;
            bool wrap = _settingsSvc.Settings.RepeatMode == "all";
            int maxShow = Math.Min(50, _playOrder.Count - (_playOrderIndex >= 0 ? 1 : 0));
            int curPos = _playOrderIndex;

            for (int step = 1; step <= maxShow; step++)
            {
                int idx = curPos + step;
                if (idx >= _playOrder.Count)
                {
                    if (!wrap) break;
                    idx %= _playOrder.Count;
                    if (idx == curPos) break;
                }
                var tr = _playOrder[idx];
                var row = new TrackRowItem(tr, step, uni, _favSet.Contains(tr.Key), false);
                items.Add(row);
                _upNextEntries.Add((row, idx));
            }
        }
        UpNextListBox.ItemsSource = items;
    }

    // --- Playback ---
    private void PlayTrack(TrackDto track, bool recordHistory = true)
    {
        if (recordHistory)
        {
            if (_historyPos >= 0 && _historyPos < _playHistory.Count - 1)
                _playHistory.RemoveRange(_historyPos + 1, _playHistory.Count - _historyPos - 1);
            if (_playHistory.Count == 0 || _playHistory[^1].Id != track.Id)
            {
                _playHistory.Add(track);
                if (_playHistory.Count > 500) _playHistory.RemoveAt(0);
            }
            _historyPos = _playHistory.Count - 1;
        }

        _currentTrack = track;

        if (!_audio.LoadAndPlay(_library.GetAudioPath(track)))
            return;

        UpdateNowPlayingUI();
        UpdatePlayingRowHighlights();
        RefreshUpNextQueue();
        SaveLastPlaybackPosition(forceSave: true);
        SaveSessionQueue();
        UpdateDiscordPresence();

        _userData.RecordRecent(track.Key);
        RebuildSidebar();
    }

    private void UpdatePlayingRowHighlights()
    {
        int curId = _currentTrack?.Id ?? -1;
        foreach (var row in _displayedRows)
            row.IsPlaying = row.Track.Id == curId;
    }

    private void UpdateNowPlayingUI()
    {
        if (_currentTrack == null) return;
        bool uni = _settingsSvc.Settings.UseUnicode;
        string title = DisplayTitle(_currentTrack, uni);
        string artist = DisplayArtist(_currentTrack, uni);

        Title = $"{title} — {artist} | NoCircles";
        TxtTitleBarTrack.Text = $"·  {title} — {artist}";
        TxtBarTitle.Text = title;
        TxtBarArtist.Text = artist;
        TxtNpTitle.Text = title;
        TxtNpArtist.Text = artist;

        var extras = new List<string>();
        if (!string.IsNullOrWhiteSpace(_currentTrack.Source)) extras.Add($"{Loc.T("source_lbl")}: {_currentTrack.Source}");
        if (!string.IsNullOrWhiteSpace(_currentTrack.Creator)) extras.Add($"{Loc.T("mapper_lbl")}: {_currentTrack.Creator}");
        if (_currentTrack.Bpm > 0) extras.Add($"{_currentTrack.Bpm} BPM");
        TxtNpExtra.Text = string.Join(" · ", extras);
        BtnNpOsuLink.Visibility = _currentTrack.SetId > 0 ? Visibility.Visible : Visibility.Collapsed;

        UpdateBarLikeUI();
        UpdatePlayPauseIcon();
        SyncMiniPlayerFull();

        // Load cover asynchronously without blocking UI
        int trackId = _currentTrack.Id;
        Task.Run(() => _library.GetCoverPath(trackId)).ContinueWith(t =>
        {
            Dispatcher.Invoke(() =>
            {
                if (_currentTrack?.Id != trackId) return;
                LoadCoverBitmap(t.Result);
            });
        });
    }

    private void LoadCoverBitmap(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            BarCoverImage.Source = null;
            NpCoverImage.Source = null;
            AmbientBgImage.Source = null;
            NpBgImage.Source = null;
            return;
        }
        try
        {
            var small = LoadFrozenBitmap(path, 120);
            var large = LoadFrozenBitmap(path, 640);
            BarCoverImage.Source = small;
            NpCoverImage.Source = large;
            AmbientBgImage.Source = small;
            NpBgImage.Source = large;
            SyncMiniPlayerFull();
        }
        catch
        {
            BarCoverImage.Source = null;
            NpCoverImage.Source = null;
            SyncMiniPlayerFull();
        }
    }

    private static BitmapImage LoadFrozenBitmap(string path, int decodeWidth)
    {
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.DecodePixelWidth = decodeWidth;
        bmp.UriSource = new Uri(path, UriKind.Absolute);
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private void UpdateDiscordPresence()
    {
        if (_currentTrack == null || !_audio.HasTrack)
        {
            _discordRpc.Clear();
            return;
        }
        bool uni = _settingsSvc.Settings.UseUnicode;
        _discordRpc.UpdateTrack(
            title: DisplayTitle(_currentTrack, uni),
            artist: DisplayArtist(_currentTrack, uni),
            source: _currentTrack.Source,
            setId: _currentTrack.SetId,
            isPlaying: _audio.IsPlaying,
            currentSec: _audio.CurrentTime.TotalSeconds,
            totalSec: _audio.TotalTime.TotalSeconds,
            speed: _audio.Speed,
            preservePitch: _audio.PreservePitch,
            openOsuLabel: Loc.T("rpc_open_osu"));
    }

    private void UpdatePlayPauseIcon()
    {
        bool playing = _audio.IsPlaying;
        PathPlay.Visibility = playing ? Visibility.Collapsed : Visibility.Visible;
        PathPause.Visibility = playing ? Visibility.Visible : Visibility.Collapsed;
        _miniPlayer?.UpdatePlayState(playing);
    }

    private void UiTimer_Tick(object? sender, EventArgs e)
    {
        UpdatePlayPauseIcon();
        if (!_audio.HasTrack) return;

        var cur = _audio.CurrentTime;
        var tot = _audio.TotalTime;
        double durSec = tot.TotalSeconds;

        if (!_isSeeking)
        {
            TxtTimeCurrent.Text = TrackRowItem.FormatTime(cur.TotalSeconds);
            TxtTimeTotal.Text = TrackRowItem.FormatTime(durSec);
            if (durSec > 0)
                SeekSlider.Value = Math.Clamp((cur.TotalSeconds / durSec) * 1000.0, 0, 1000);
        }

        if (_miniPlayer is { IsVisible: true })
            _miniPlayer.UpdateProgress(cur.TotalSeconds, durSec);

        // Persist playback position every ~5 seconds while playing
        if (_audio.IsPlaying && ++_savePosTickCounter >= 20)
        {
            _savePosTickCounter = 0;
            SaveLastPlaybackPosition(forceSave: true);
        }
    }

    private void PlayNext(bool fromEnded)
    {
        var s = _settingsSvc.Settings;
        if (fromEnded && s.RepeatMode == "one" && _currentTrack != null)
        {
            PlayTrack(_currentTrack, recordHistory: false);
            return;
        }

        if (_manualQueue.Count > 0)
        {
            var nextRow = _manualQueue[0];
            _manualQueue.RemoveAt(0);
            PlayTrack(nextRow.Track);
            return;
        }

        // If user stepped back in history, walk forward through history first
        if (_historyPos >= 0 && _historyPos < _playHistory.Count - 1)
        {
            _historyPos++;
            var nextHist = _playHistory[_historyPos];
            int oi = _playOrder.FindIndex(t => t.Id == nextHist.Id);
            if (oi >= 0) _playOrderIndex = oi;
            PlayTrack(nextHist, recordHistory: false);
            return;
        }

        if (_playOrder.Count == 0)
        {
            _playContext = new List<TrackDto>(_filteredTracks);
            RebuildPlayOrder(_currentTrack);
        }
        if (_playOrder.Count == 0) return;

        int nextIdx = _playOrderIndex + 1;
        if (nextIdx >= _playOrder.Count)
        {
            if (s.RepeatMode == "all" || !fromEnded)
            {
                if (s.Shuffle) RebuildPlayOrder(null);
                nextIdx = 0;
            }
            else
            {
                return;
            }
        }
        _playOrderIndex = nextIdx;
        PlayTrack(_playOrder[_playOrderIndex]);
    }

    private void PlayPrev()
    {
        if (_audio.HasTrack && _audio.CurrentTime.TotalSeconds > 3.0)
        {
            _audio.Seek(TimeSpan.Zero);
            UpdateDiscordPresence();
            return;
        }

        // Walk back through exact playback history (works in Shuffle and normal modes!)
        if (_historyPos > 0)
        {
            _historyPos--;
            var prevHist = _playHistory[_historyPos];
            int oi = _playOrder.FindIndex(t => t.Id == prevHist.Id);
            if (oi >= 0) _playOrderIndex = oi;
            PlayTrack(prevHist, recordHistory: false);
            return;
        }

        if (_playOrder.Count == 0) return;
        _playOrderIndex = (_playOrderIndex - 1 + _playOrder.Count) % _playOrder.Count;
        PlayTrack(_playOrder[_playOrderIndex]);
    }

    private void TogglePlayPause()
    {
        if (!_audio.HasTrack)
        {
            if (_filteredTracks.Count > 0)
            {
                _playContext = new List<TrackDto>(_filteredTracks);
                RebuildPlayOrder(null);
                _playOrderIndex = 0;
                PlayTrack(_playOrder[0]);
            }
            return;
        }

        if (_audio.IsPlaying)
        {
            _audio.Pause();
            SaveLastPlaybackPosition(forceSave: true);
        }
        else _audio.Play();
        UpdatePlayPauseIcon();
        UpdateDiscordPresence();
    }

    // --- UI Event Handlers ---
    private void TrackListView_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (TrackListView.SelectedItem is not TrackRowItem row) return;
        _playContext = new List<TrackDto>(_filteredTracks);
        RebuildPlayOrder(row.Track);
        PlayTrack(row.Track);
    }

    private void TrackListView_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter && TrackListView.SelectedItem is TrackRowItem row)
        {
            _playContext = new List<TrackDto>(_filteredTracks);
            RebuildPlayOrder(row.Track);
            PlayTrack(row.Track);
            e.Handled = true;
        }
    }

    private void BtnPlay_Click(object sender, RoutedEventArgs e) => TogglePlayPause();
    private void BtnNext_Click(object sender, RoutedEventArgs e) => PlayNext(false);
    private void BtnPrev_Click(object sender, RoutedEventArgs e) => PlayPrev();

    private void BtnShuffle_Click(object sender, RoutedEventArgs e)
    {
        _settingsSvc.Settings.Shuffle = !_settingsSvc.Settings.Shuffle;
        _settingsSvc.Save();
        UpdateToggleButtons();
        if (_playContext.Count == 0) _playContext = new List<TrackDto>(_filteredTracks);
        RebuildPlayOrder(_currentTrack);
        ShowToast(_settingsSvc.Settings.Shuffle
            ? Loc.F("toast_shuffle_on", Loc.TracksCount(_playOrder.Count))
            : Loc.T("toast_shuffle_off"));
    }

    private void BtnShufflePlay_Click(object sender, RoutedEventArgs e)
    {
        if (_filteredTracks.Count == 0) return;
        _settingsSvc.Settings.Shuffle = true;
        _settingsSvc.Save();
        UpdateToggleButtons();
        _playContext = new List<TrackDto>(_filteredTracks);
        RebuildPlayOrder(null);
        _playOrderIndex = 0;
        PlayTrack(_playOrder[0]);
        ShowToast(Loc.F("toast_shuffle_on", Loc.TracksCount(_playOrder.Count)));
    }

    private void BtnReshuffleQueue_Click(object sender, RoutedEventArgs e)
    {
        _settingsSvc.Settings.Shuffle = true;
        _settingsSvc.Save();
        UpdateToggleButtons();
        if (_playContext.Count == 0) _playContext = new List<TrackDto>(_filteredTracks);
        RebuildPlayOrder(_currentTrack);
        ShowToast(Loc.T("toast_reshuffled"));
    }

    private void ToggleRepeatOne()
    {
        if (_settingsSvc.Settings.RepeatMode == "one")
        {
            _settingsSvc.Settings.RepeatMode = _prevNonOneRepeatMode;
        }
        else
        {
            _prevNonOneRepeatMode = _settingsSvc.Settings.RepeatMode;
            _settingsSvc.Settings.RepeatMode = "one";
        }
        _settingsSvc.Save();
        UpdateToggleButtons();
        RefreshUpNextQueue();
    }

    private void BtnRepeat_Click(object sender, RoutedEventArgs e)
    {
        _settingsSvc.Settings.RepeatMode = _settingsSvc.Settings.RepeatMode switch
        {
            "all" => "one",
            "one" => "off",
            _ => "all"
        };
        if (_settingsSvc.Settings.RepeatMode != "one")
            _prevNonOneRepeatMode = _settingsSvc.Settings.RepeatMode;
        _settingsSvc.Save();
        UpdateToggleButtons();
        RefreshUpNextQueue();
    }

    private void UpdateToggleButtons()
    {
        var s = _settingsSvc.Settings;
        var accent = (System.Windows.Media.Brush)FindResource("AccentBrush");
        var muted = (System.Windows.Media.Brush)FindResource("MutedBrush");

        BtnShuffle.Foreground = s.Shuffle ? accent : muted;
        BtnRepeat.Foreground = s.RepeatMode != "off" ? accent : muted;
        BadgeRepeatOne.Visibility = s.RepeatMode == "one" ? Visibility.Visible : Visibility.Collapsed;
        BtnRepeat.ToolTip = s.RepeatMode == "one" ? "Повтор одного трека" : s.RepeatMode == "all" ? "Повтор списка" : "Повтор выключен";
        BtnUnicode.Foreground = s.UseUnicode ? accent : muted;
        _miniPlayer?.UpdateRepeatOne(s.RepeatMode == "one");
    }

    private static void SetSliderFromMouse(Slider slider, System.Windows.Input.MouseEventArgs e)
    {
        double trackWidth = slider.ActualWidth - 13.0;
        if (trackWidth <= 1.0) return;
        double x = e.GetPosition(slider).X - 6.5;
        double ratio = Math.Clamp(x / trackWidth, 0.0, 1.0);
        double val = slider.Minimum + ratio * (slider.Maximum - slider.Minimum);
        if (slider.IsSnapToTickEnabled && slider.TickFrequency > 0)
            val = Math.Round(val / slider.TickFrequency) * slider.TickFrequency;
        slider.Value = Math.Clamp(val, slider.Minimum, slider.Maximum);
    }

    private void DragSlider_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Slider slider) return;
        SetSliderFromMouse(slider, e);
        Mouse.Capture(slider);
        e.Handled = true;
    }

    private void DragSlider_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is Slider slider && Mouse.Captured == slider && e.LeftButton == MouseButtonState.Pressed)
        {
            SetSliderFromMouse(slider, e);
            e.Handled = true;
        }
    }

    private void DragSlider_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is Slider slider && Mouse.Captured == slider)
        {
            SetSliderFromMouse(slider, e);
            Mouse.Capture(null);
            e.Handled = true;
        }
    }

    private void VolumeSlider_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        double step = e.Delta > 0 ? 0.05 : -0.05;
        VolumeSlider.Value = Math.Clamp(VolumeSlider.Value + step, 0.0, 1.0);
        e.Handled = true;
    }

    private void SeekSlider_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _isSeeking = true;
        SetSliderFromMouse(SeekSlider, e);
        Mouse.Capture(SeekSlider);
        e.Handled = true;
    }

    private void SeekSlider_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (Mouse.Captured == SeekSlider && e.LeftButton == MouseButtonState.Pressed)
        {
            SetSliderFromMouse(SeekSlider, e);
            e.Handled = true;
        }
    }

    private void SeekSlider_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (Mouse.Captured == SeekSlider)
        {
            SetSliderFromMouse(SeekSlider, e);
            Mouse.Capture(null);
        }
        if (_audio.HasTrack && _audio.TotalTime.TotalSeconds > 0)
        {
            double targetSec = (SeekSlider.Value / 1000.0) * _audio.TotalTime.TotalSeconds;
            _audio.Seek(TimeSpan.FromSeconds(targetSec));
            SaveLastPlaybackPosition(forceSave: true);
            UpdateDiscordPresence();
        }
        _isSeeking = false;
        e.Handled = true;
    }

    private void SeekSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isSeeking && _audio.HasTrack)
            TxtTimeCurrent.Text = TrackRowItem.FormatTime((SeekSlider.Value / 1000.0) * _audio.TotalTime.TotalSeconds);
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_audio == null) return;
        _audio.Muted = false;
        _audio.Volume = (float)VolumeSlider.Value;
        _settingsSvc.Settings.Volume = _audio.Volume;
        _settingsSvc.Save();
        UpdateVolumeUI();
    }

    private void BtnMute_Click(object sender, RoutedEventArgs e)
    {
        _audio.Muted = !_audio.Muted;
        UpdateVolumeUI();
    }

    private void UpdateVolumeUI()
    {
        bool muted = _audio.Muted || _audio.Volume <= 0.001f;
        PathVolume.Data = muted ? GeoVolMute : _audio.Volume < 0.45f ? GeoVolLow : GeoVolHigh;
        BtnMute.Foreground = muted
            ? (System.Windows.Media.Brush)FindResource("AccentBrush")
            : (System.Windows.Media.Brush)FindResource("MutedBrush");
        _miniPlayer?.UpdateVolume(_audio.Volume, _audio.Muted);
    }

    // --- Speed / Nightcore ---
    private DateTime _speedPopupClosedAt = DateTime.MinValue;

    private void SpeedPopup_Closed(object? sender, EventArgs e)
    {
        _speedPopupClosedAt = DateTime.UtcNow;
    }

    private void BtnSpeed_Click(object sender, RoutedEventArgs e)
    {
        if (SpeedPopup.IsOpen)
        {
            SpeedPopup.IsOpen = false;
            return;
        }
        // Prevent immediate reopen when click on BtnSpeed just dismissed the popup on MouseDown
        if ((DateTime.UtcNow - _speedPopupClosedAt).TotalMilliseconds < 250)
            return;

        SpeedPopup.IsOpen = true;
    }

    private void SpeedPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button b || b.Tag is not string tag) return;
        var parts = tag.Split('|');
        double sp = double.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture);
        bool pitch = parts[1] == "1";

        _suppressSpeedSlider = true;
        SpeedSlider.Value = sp;
        ChkPreservePitch.IsChecked = pitch;
        _suppressSpeedSlider = false;
        ApplySpeedFromControls();
    }

    private void SpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressSpeedSlider || _audio == null) return;
        ApplySpeedFromControls();
    }

    private void ChkPreservePitch_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressSpeedSlider || _audio == null) return;
        ApplySpeedFromControls();
    }

    private void ApplySpeedFromControls()
    {
        double sp = Math.Round(SpeedSlider.Value, 2);
        bool pitch = ChkPreservePitch.IsChecked == true;
        _audio.SetSpeedAndPitch(sp, pitch);
        _settingsSvc.Settings.Speed = sp;
        _settingsSvc.Settings.PreservePitch = pitch;
        _settingsSvc.Save();
        UpdateSpeedUI();
        UpdateDiscordPresence();
    }

    private void UpdateSpeedUI()
    {
        double sp = _audio.Speed;
        bool pitch = _audio.PreservePitch;
        TxtSpeedVal.Text = $"{sp:0.00}x";
        string label = $"{sp:0.##}x" + (!pitch && Math.Abs(sp - 1.0) > 0.01 ? " NC" : "");
        BtnSpeed.Content = label;
        bool modified = Math.Abs(sp - 1.0) > 0.01 || !pitch;
        BtnSpeed.Background = modified
            ? (System.Windows.Media.Brush)FindResource("AccentBrush")
            : new SolidColorBrush(System.Windows.Media.Color.FromArgb(20, 255, 255, 255));
    }

    // --- Favorites, Playlists, Queue, Folder ---
    private void ToggleFavorite(TrackDto track)
    {
        bool added = _userData.ToggleFavorite(track.Key);
        SyncFavSet();
        UpdateBarLikeUI();

        foreach (var row in _displayedRows)
            if (row.Track.Key.Equals(track.Key, StringComparison.OrdinalIgnoreCase))
                row.IsLiked = added;

        if (_viewType == "favorites") RebuildFilteredList();
        RebuildSidebar();

        ShowToast(added ? Loc.T("toast_fav_add") : Loc.T("toast_fav_rem"));
    }

    private void UpdateBarLikeUI()
    {
        var accent = (System.Windows.Media.Brush)FindResource("AccentBrush");
        var muted = (System.Windows.Media.Brush)FindResource("MutedBrush");
        bool liked = _currentTrack != null && _favSet.Contains(_currentTrack.Key);
        BtnBarLike.Foreground = liked ? accent : muted;
        PathBarLike.Fill = liked ? accent : System.Windows.Media.Brushes.Transparent;
        _miniPlayer?.UpdateLike(liked);
    }

    private void BtnBarLike_Click(object sender, RoutedEventArgs e)
    {
        if (_currentTrack != null) ToggleFavorite(_currentTrack);
    }

    private void RowLike_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is TrackRowItem row)
            ToggleFavorite(row.Track);
    }

    private void RowQueue_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is TrackRowItem row)
        {
            _manualQueue.Add(row);
            RefreshUpNextQueue();
            SaveSessionQueue();
            ShowToast(Loc.F("toast_queued", row.DisplayTitle));
        }
    }

    private void RowFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is TrackRowItem row)
            OpenTrackFolder(row.Track);
    }

    private void SearchByArtist(string? artist)
    {
        if (string.IsNullOrWhiteSpace(artist)) return;
        string trimmed = artist.Trim();

        // Close full-art overlay if open
        if (NowPlayingOverlay.Visibility == Visibility.Visible)
            NowPlayingOverlay.Visibility = Visibility.Collapsed;

        // Switch to "All tracks" so every track by this artist across the library is shown
        if (_viewType != "all")
        {
            _viewType = "all";
            _viewId = "";
            _viewTitle = Loc.T("nav_all");
            TxtViewTitle.Text = _viewTitle;
            RebuildSidebar();
        }

        _searchDebounce.Stop();
        TxtSearch.Text = $"artist:{trimmed}";
        RebuildFilteredList();
        if (_displayedRows.Count > 0) TrackListView.ScrollIntoView(_displayedRows[0]);
    }

    private void BarArtist_Click(object sender, MouseButtonEventArgs e)
    {
        if (_currentTrack == null) return;
        string artist = DisplayArtist(_currentTrack, _settingsSvc.Settings.UseUnicode);
        SearchByArtist(artist);
        e.Handled = true;
    }

    private void RowArtist_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is TrackRowItem row)
        {
            SearchByArtist(row.DisplayArtist);
            e.Handled = true;
        }
    }

    private void BtnBarFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_currentTrack != null) OpenTrackFolder(_currentTrack);
    }

    private void BtnBarPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (_currentTrack == null) return;
        string title = DisplayTitle(_currentTrack, _settingsSvc.Settings.UseUnicode);
        OpenPlaylistPickerMenu(_currentTrack, title, sender as FrameworkElement);
    }

    private void TrackListView_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        var dep = e.OriginalSource as DependencyObject;
        while (dep != null && dep is not System.Windows.Controls.ListViewItem)
            dep = VisualTreeHelper.GetParent(dep);
        if (dep is not System.Windows.Controls.ListViewItem lvi || lvi.DataContext is not TrackRowItem row)
            return;

        lvi.IsSelected = true;
        var track = row.Track;
        var menu = new System.Windows.Controls.ContextMenu();

        var miPlay = new System.Windows.Controls.MenuItem { Header = Loc.T("ctx_play") };
        miPlay.Click += (_, _) =>
        {
            _playContext = new List<TrackDto>(_filteredTracks);
            RebuildPlayOrder(track);
            PlayTrack(track);
        };
        menu.Items.Add(miPlay);

        var miQueue = new System.Windows.Controls.MenuItem { Header = Loc.T("ctx_queue") };
        miQueue.Click += (_, _) =>
        {
            _manualQueue.Add(row);
            RefreshUpNextQueue();
            SaveSessionQueue();
            ShowToast(Loc.F("toast_queued", row.DisplayTitle));
        };
        menu.Items.Add(miQueue);

        bool liked = _favSet.Contains(track.Key);
        var miLike = new System.Windows.Controls.MenuItem { Header = liked ? Loc.T("ctx_like_rem") : Loc.T("ctx_like_add") };
        miLike.Click += (_, _) => ToggleFavorite(track);
        menu.Items.Add(miLike);

        menu.Items.Add(new Separator());

        var playlists = _userData.GetState().Playlists;
        if (playlists.Count > 0)
        {
            foreach (var pl in playlists)
            {
                bool inPl = pl.TrackKeys.Any(k => k.Equals(track.Key, StringComparison.OrdinalIgnoreCase));
                var plRef = pl;
                var miPl = new System.Windows.Controls.MenuItem
                {
                    Header = inPl ? Loc.F("ctx_in_pl", pl.Name) : Loc.F("ctx_add_pl", pl.Name)
                };
                miPl.Click += (_, _) =>
                {
                    if (inPl)
                    {
                        _userData.RemoveFromPlaylist(plRef.Id, track.Key);
                        if (_viewType == "playlist" && _viewId == plRef.Id) RebuildFilteredList();
                        ShowToast(Loc.F("toast_pl_removed", plRef.Name));
                    }
                    else
                    {
                        _userData.AddToPlaylist(plRef.Id, track.Key);
                        ShowToast(Loc.F("toast_pl_added", plRef.Name));
                    }
                    RebuildSidebar();
                };
                menu.Items.Add(miPl);
            }
        }

        var miNewPl = new System.Windows.Controls.MenuItem { Header = Loc.T("ctx_new_pl") };
        miNewPl.Click += (_, _) =>
        {
            string? name = PromptText(Loc.T("dlg_new_pl"), Loc.T("dlg_new_pl_prompt"));
            if (string.IsNullOrWhiteSpace(name)) return;
            var created = _userData.CreatePlaylist(name);
            _userData.AddToPlaylist(created.Id, track.Key);
            RebuildSidebar();
            ShowToast(Loc.F("toast_pl_added", created.Name));
        };
        menu.Items.Add(miNewPl);

        menu.Items.Add(new Separator());
        var miArtist = new System.Windows.Controls.MenuItem { Header = Loc.F("ctx_artist_tracks", row.DisplayArtist) };
        miArtist.Click += (_, _) => SearchByArtist(row.DisplayArtist);
        menu.Items.Add(miArtist);

        var miFolder = new System.Windows.Controls.MenuItem { Header = Loc.T("ctx_open_folder") };
        miFolder.Click += (_, _) => OpenTrackFolder(track);
        menu.Items.Add(miFolder);

        menu.IsOpen = true;
        e.Handled = true;
    }

    private void OpenTrackFolder(TrackDto track)
    {
        string path = _library.GetAudioPath(track);
        if (!File.Exists(path)) return;
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); }
        catch { }
    }

    private void BtnNewPlaylist_Click(object sender, RoutedEventArgs e)
    {
        string? name = PromptText(Loc.T("dlg_new_pl"), Loc.T("dlg_new_pl_prompt"));
        if (string.IsNullOrWhiteSpace(name)) return;
        var pl = _userData.CreatePlaylist(name);
        RebuildSidebar();
        ShowToast(Loc.F("toast_pl_created", pl.Name));
    }

    private void BtnDeletePlaylist_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement fe || fe.Tag is not string id) return;
        if (System.Windows.MessageBox.Show(Loc.T("dlg_del_pl"), "NoCircles", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        _userData.DeletePlaylist(id);
        if (_viewType == "playlist" && _viewId == id)
        {
            _viewType = "all";
            _viewId = "";
            _viewTitle = Loc.T("nav_all");
            TxtViewTitle.Text = _viewTitle;
        }
        RebuildSidebar();
        RebuildFilteredList();
    }

    private void RowPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not TrackRowItem row) return;
        OpenPlaylistPickerMenu(row.Track, row.DisplayTitle, fe);
    }

    private void OpenPlaylistPickerMenu(TrackDto track, string displayTitle, FrameworkElement? anchor)
    {
        var playlists = _userData.GetState().Playlists;
        if (playlists.Count == 0)
        {
            string? name = PromptText(Loc.T("dlg_new_pl"), Loc.F("dlg_create_pl_first", displayTitle));
            if (string.IsNullOrWhiteSpace(name)) return;
            var created = _userData.CreatePlaylist(name);
            _userData.AddToPlaylist(created.Id, track.Key);
            RebuildSidebar();
            ShowToast(Loc.F("toast_pl_added", created.Name));
            return;
        }

        var menu = new System.Windows.Controls.ContextMenu();
        if (anchor != null)
        {
            menu.PlacementTarget = anchor;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        }

        foreach (var pl in playlists)
        {
            bool inPl = pl.TrackKeys.Any(k => k.Equals(track.Key, StringComparison.OrdinalIgnoreCase));
            var mi = new System.Windows.Controls.MenuItem
            {
                Header = inPl ? Loc.F("ctx_pl_item_in", pl.Name, pl.TrackKeys.Count) : $"+  {pl.Name} ({pl.TrackKeys.Count})"
            };
            var plRef = pl;
            mi.Click += (_, _) =>
            {
                if (inPl)
                {
                    _userData.RemoveFromPlaylist(plRef.Id, track.Key);
                    if (_viewType == "playlist" && _viewId == plRef.Id) RebuildFilteredList();
                    ShowToast(Loc.F("toast_pl_removed", plRef.Name));
                }
                else
                {
                    _userData.AddToPlaylist(plRef.Id, track.Key);
                    ShowToast(Loc.F("toast_pl_added", plRef.Name));
                }
                RebuildSidebar();
            };
            menu.Items.Add(mi);
        }
        menu.Items.Add(new Separator());
        var createMi = new System.Windows.Controls.MenuItem { Header = Loc.T("ctx_new_pl") };
        createMi.Click += (_, _) =>
        {
            string? name = PromptText(Loc.T("dlg_new_pl"), Loc.T("dlg_new_pl_prompt"));
            if (string.IsNullOrWhiteSpace(name)) return;
            var created = _userData.CreatePlaylist(name);
            _userData.AddToPlaylist(created.Id, track.Key);
            RebuildSidebar();
            ShowToast(Loc.F("toast_pl_added", created.Name));
        };
        menu.Items.Add(createMi);
        menu.IsOpen = true;
    }

    private void BtnToggleQueue_Click(object sender, RoutedEventArgs e)
    {
        _queueVisible = !_queueVisible;
        QueueCol.Width = _queueVisible ? new GridLength(300) : new GridLength(0);
        if (_queueVisible)
        {
            if (_playOrder.Count == 0 && _filteredTracks.Count > 0)
            {
                _playContext = new List<TrackDto>(_filteredTracks);
                RebuildPlayOrder(_currentTrack);
            }
            else
            {
                RefreshUpNextQueue();
            }
        }
    }

    private void BtnClearQueue_Click(object sender, RoutedEventArgs e)
    {
        _manualQueue.Clear();
        RefreshUpNextQueue();
        SaveSessionQueue();
    }

    private void QueueRemove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is TrackRowItem row)
        {
            _manualQueue.Remove(row);
            RefreshUpNextQueue();
            SaveSessionQueue();
        }
    }

    private void QueueListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (QueueListBox.SelectedItem is not TrackRowItem row) return;
        _manualQueue.Remove(row);
        PlayTrack(row.Track);
    }

    private void UpNextListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (UpNextListBox.SelectedItem is not TrackRowItem row) return;
        var found = _upNextEntries.FirstOrDefault(x => ReferenceEquals(x.Row, row));
        if (found.Row == null) return;
        _playOrderIndex = found.OrderIndex;
        PlayTrack(found.Row.Track);
    }

    private void QueueScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        QueueScroll.ScrollToVerticalOffset(QueueScroll.VerticalOffset - e.Delta * 0.5);
        e.Handled = true;
    }

    private void BarCover_Click(object sender, MouseButtonEventArgs e) => ToggleNowPlayingOverlay();
    private void BtnToggleNp_Click(object sender, RoutedEventArgs e) => ToggleNowPlayingOverlay();
    private void BtnCloseNp_Click(object sender, RoutedEventArgs e) => NowPlayingOverlay.Visibility = Visibility.Collapsed;

    private void ToggleNowPlayingOverlay()
    {
        NowPlayingOverlay.Visibility = NowPlayingOverlay.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void BtnNpOsuLink_Click(object sender, RoutedEventArgs e)
    {
        if (_currentTrack != null && _currentTrack.SetId > 0)
        {
            try { Process.Start(new ProcessStartInfo($"https://osu.ppy.sh/s/{_currentTrack.SetId}") { UseShellExecute = true }); }
            catch { }
        }
    }

    // --- Search, Sort, Unicode, Rescan, Folder Picker, Last.fm ---
    private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        bool hasText = !string.IsNullOrEmpty(TxtSearch.Text);
        TxtSearchHint.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
        BtnClearSearch.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
        if (_suppressSearchSave) return;
        _searchDebounce.Stop();
        _searchDebounce.Start();
    }

    private void BtnClearSearch_Click(object sender, RoutedEventArgs e) => TxtSearch.Clear();

    private void CmbSort_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _suppressSortSelect) return;
        if (CmbSort.SelectedItem is not ComboBoxItem item || item.Tag is not string mode) return;
        _settingsSvc.Settings.SortMode = mode;
        _settingsSvc.Save();
        if (mode == "random") RegenerateRandomSeed();
        RebuildFilteredList();
    }

    private void BtnUnicode_Click(object sender, RoutedEventArgs e)
    {
        _settingsSvc.Settings.UseUnicode = !_settingsSvc.Settings.UseUnicode;
        _settingsSvc.Save();
        UpdateToggleButtons();
        UpdateNowPlayingUI();
        RebuildFilteredList();
        RefreshUpNextQueue();
        UpdateDiscordPresence();
    }

    private void BtnSettings_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsOverlay.Visibility == Visibility.Visible)
        {
            CloseSettingsOverlay();
            return;
        }
        OpenSettingsOverlay();
    }

    private void OpenSettingsOverlay()
    {
        _suppressSettingsSync = true;
        string curLang = string.Equals(_settingsSvc.Settings.Language, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "ru";
        foreach (ComboBoxItem item in CmbSetLanguage.Items)
        {
            if (item.Tag?.ToString() == curLang) { CmbSetLanguage.SelectedItem = item; break; }
        }
        ChkSetListCovers.IsChecked = _settingsSvc.Settings.ShowListCovers;
        ChkSetUnicode.IsChecked = _settingsSvc.Settings.UseUnicode;
        ChkSetMiniFade.IsChecked = _settingsSvc.Settings.MiniPlayerAutoFade;
        ChkSetMiniOnDeactivate.IsChecked = _settingsSvc.Settings.MiniOnDeactivate;
        ChkSetAutoStart.IsChecked = AppSettingsService.IsAutoStartEnabled();
        ChkSetDiscordRpc.IsChecked = _settingsSvc.Settings.DiscordRpcEnabled;
        TxtSettingsOsuDir.Text = _library.OsuDir;
        TxtSettingsVersion.Text = $"NoCircles {_updater.CurrentVersionString}";
        TxtSettingsSub.Text = Loc.F("settings_sub", _updater.CurrentVersionString);
        _suppressSettingsSync = false;

        SettingsOverlay.Opacity = 0;
        SettingsOverlay.Visibility = Visibility.Visible;
        SettingsOverlay.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = TimeSpan.FromMilliseconds(150),
            EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
        });
    }

    private void CmbSetLanguage_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSettingsSync || !IsLoaded) return;
        if (CmbSetLanguage.SelectedItem is not ComboBoxItem item || item.Tag is not string lang) return;
        if (string.Equals(_settingsSvc.Settings.Language, lang, StringComparison.OrdinalIgnoreCase)) return;

        _settingsSvc.Settings.Language = lang;
        _settingsSvc.Save();
        Loc.SetLanguage(lang);
        ApplyLanguage();
    }

    private void ApplyLanguage()
    {
        // Sidebar & Topbar
        LblSecLibrary.Text = Loc.T("sec_library");
        LblSecPlaylists.Text = Loc.T("sec_playlists");
        LblSecCollections.Text = Loc.T("sec_collections");
        TxtSearchHint.Text = Loc.T("search_hint");

        _suppressSortSelect = true;
        SortItemAdded.Content = Loc.T("sort_added");
        SortItemTitle.Content = Loc.T("sort_title");
        SortItemArtist.Content = Loc.T("sort_artist");
        SortItemDuration.Content = Loc.T("sort_duration");
        SortItemBpm.Content = Loc.T("sort_bpm");
        SortItemRandom.Content = Loc.T("sort_random");
        int sortIdx = CmbSort.SelectedIndex;
        CmbSort.SelectedIndex = -1;
        CmbSort.SelectedIndex = sortIdx >= 0 ? sortIdx : 0;
        _suppressSortSelect = false;

        BtnShufflePlay.Content = Loc.T("btn_shuffle");
        LblColTrack.Text = Loc.T("col_track");
        LblColSource.Text = Loc.T("col_source");
        LblColTime.Text = Loc.T("col_time");
        BtnEmptyPickFolder.Content = Loc.T("btn_pick_osu");

        // Cover overlay, Queue & Speed popup
        BtnNpOsuLink.Content = Loc.T("btn_osu_link");
        BtnNpFolder.Content = Loc.T("btn_track_folder");
        LblQueueTitle.Text = Loc.T("queue_title");
        BtnQueueClear.Content = Loc.T("queue_clear");
        LblQueueManual.Text = Loc.T("queue_manual");
        LblSpeedTitle.Text = Loc.T("speed_title");
        LblSpeedPitch.Text = Loc.T("speed_pitch");

        // Settings overlay
        LblSettingsTitle.Text = Loc.T("settings_title");
        TxtSettingsSub.Text = Loc.F("settings_sub", _updater.CurrentVersionString);
        LblSetSecUi.Text = Loc.T("set_sec_ui");
        LblSetLang.Text = Loc.T("set_lang");
        LblSetLangSub.Text = Loc.T("set_lang_sub");
        LblSetCovers.Text = Loc.T("set_covers");
        LblSetCoversSub.Text = Loc.T("set_covers_sub");
        LblSetUnicode.Text = Loc.T("set_unicode");
        LblSetUnicodeSub.Text = Loc.T("set_unicode_sub");
        LblSetMiniFade.Text = Loc.T("set_minifade");
        LblSetMiniFadeSub.Text = Loc.T("set_minifade_sub");
        LblSetMiniDeact.Text = Loc.T("set_minideact");
        LblSetMiniDeactSub.Text = Loc.T("set_minideact_sub");
        LblSetSecSys.Text = Loc.T("set_sec_sys");
        LblSetAutoStart.Text = Loc.T("set_autostart");
        LblSetAutoStartSub.Text = Loc.T("set_autostart_sub");
        LblSetDiscord.Text = Loc.T("set_discord");
        LblSetDiscordSub.Text = Loc.T("set_discord_sub");
        LblSetFolder.Text = Loc.T("set_folder");
        BtnSetPickFolder.Content = Loc.T("set_change");
        LblSetSecAbout.Text = Loc.T("set_sec_about");
        BtnSetCheckUpdates.Content = Loc.T("set_updates");

        // Dynamic built-in view title
        if (_viewType == "all") _viewTitle = Loc.T("nav_all");
        else if (_viewType == "favorites") _viewTitle = Loc.T("nav_favorites");
        else if (_viewType == "recent") _viewTitle = Loc.T("nav_recent");

        if (_pendingUpdate != null && !_isUpdating)
            BtnUpdate.Content = Loc.F("upd_btn", _pendingUpdate.TagName);

        if (_currentTrack == null)
        {
            TxtBarTitle.Text = Loc.T("nothing_playing");
            TxtBarArtist.Text = Loc.T("dblclick_hint");
            TxtNpTitle.Text = Loc.T("nothing_playing");
            TxtNpArtist.Text = Loc.T("select_track");
        }
        else
        {
            UpdateNowPlayingUI();
        }

        RebuildTrayMenu();
        if (_allTracks.Count > 0)
        {
            TxtLibStats.Text = Loc.TracksCount(_allTracks.Count);
            RebuildSidebar();
            RebuildFilteredList();
        }
        else
        {
            TxtViewTitle.Text = _viewTitle;
        }
        RefreshUpNextQueue();
        SyncMiniPlayerFull();
        UpdateDiscordPresence();
    }

    private void CloseSettingsOverlay()
    {
        SettingsOverlay.Visibility = Visibility.Collapsed;
    }

    private void BtnCloseSettings_Click(object sender, RoutedEventArgs e) => CloseSettingsOverlay();

    private void SettingsBackdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        CloseSettingsOverlay();
        e.Handled = true;
    }

    private void SettingsCard_MouseDown(object sender, MouseButtonEventArgs e)
    {
        // Prevent clicks inside the card from closing the overlay
        e.Handled = true;
    }

    private void SettingsToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressSettingsSync) return;

        bool newCovers = ChkSetListCovers.IsChecked == true;
        bool newUnicode = ChkSetUnicode.IsChecked == true;
        bool newMiniFade = ChkSetMiniFade.IsChecked == true;
        bool newMiniDeact = ChkSetMiniOnDeactivate.IsChecked == true;
        bool newDiscordRpc = ChkSetDiscordRpc.IsChecked == true;

        bool coversChanged = _settingsSvc.Settings.ShowListCovers != newCovers;
        bool uniChanged = _settingsSvc.Settings.UseUnicode != newUnicode;
        bool fadeChanged = _settingsSvc.Settings.MiniPlayerAutoFade != newMiniFade;
        bool rpcChanged = _settingsSvc.Settings.DiscordRpcEnabled != newDiscordRpc;

        _settingsSvc.Settings.ShowListCovers = newCovers;
        _settingsSvc.Settings.UseUnicode = newUnicode;
        _settingsSvc.Settings.MiniPlayerAutoFade = newMiniFade;
        _settingsSvc.Settings.MiniOnDeactivate = newMiniDeact;
        _settingsSvc.Settings.DiscordRpcEnabled = newDiscordRpc;
        _settingsSvc.Save();

        if (coversChanged)
        {
            if (!newCovers) _thumbCache.Clear();
            RebuildFilteredList();
        }
        if (uniChanged)
        {
            UpdateToggleButtons();
            UpdateNowPlayingUI();
            if (!coversChanged) RebuildFilteredList();
            RefreshUpNextQueue();
            UpdateDiscordPresence();
        }
        if (fadeChanged)
        {
            _miniPlayer?.SetAutoFade(newMiniFade);
        }
        if (rpcChanged)
        {
            _discordRpc.SetEnabled(newDiscordRpc);
            UpdateDiscordPresence();
        }
    }

    private void SettingsAutoStart_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressSettingsSync) return;
        bool val = ChkSetAutoStart.IsChecked == true;
        AppSettingsService.SetAutoStart(val);
        ShowToast(val ? Loc.T("toast_autostart_on") : Loc.T("toast_autostart_off"));
    }

    private void BtnSettingsPickFolder_Click(object sender, RoutedEventArgs e)
    {
        BtnPickFolder_Click(this, new RoutedEventArgs());
        TxtSettingsOsuDir.Text = _settingsSvc.Settings.OsuDir ?? _library.OsuDir;
    }

    private void BtnSettingsGitHub_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo($"https://github.com/{UpdateService.RepoOwner}/{UpdateService.RepoName}") { UseShellExecute = true }); }
        catch { }
    }

    private void BtnSettingsCheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        CloseSettingsOverlay();
        _ = CheckForUpdatesAsync(silent: false);
    }

    private async void BtnRescan_Click(object sender, RoutedEventArgs e)
    {
        TxtLibStats.Text = Loc.T("updating");
        _thumbCache.Clear();
        var snap = await Task.Run(() => _library.Reload());
        ApplySnapshot(snap);
        ShowToast(Loc.F("toast_rescan_done", Loc.TracksCount(snap.TotalTracks)));
    }

    private async void BtnPickFolder_Click(object sender, RoutedEventArgs e)
    {
        _suppressDeactivateMini = true;
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = Loc.T("dlg_pick_folder"),
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false
        };
        if (Directory.Exists(_library.OsuDir)) dlg.InitialDirectory = _library.OsuDir;

        var dlgRes = dlg.ShowDialog();
        _suppressDeactivateMini = false;
        if (dlgRes != System.Windows.Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dlg.SelectedPath))
            return;

        _settingsSvc.Settings.OsuDir = dlg.SelectedPath;
        _settingsSvc.Save();
        TxtLibStats.Text = Loc.T("scanning");
        var snap = await Task.Run(() => _library.Reload(dlg.SelectedPath));
        ApplySnapshot(snap);
        ShowToast(Loc.F("toast_loaded_from", Loc.TracksCount(snap.TotalTracks), snap.OsuDir));
    }

    // --- Keyboard Shortcuts ---
    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            TxtSearch.Focus();
            TxtSearch.SelectAll();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.B && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            BtnToggleSidebar_Click(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape)
        {
            if (SettingsOverlay.Visibility == Visibility.Visible)
            {
                CloseSettingsOverlay();
                e.Handled = true;
                return;
            }
            if (NowPlayingOverlay.Visibility == Visibility.Visible)
            {
                NowPlayingOverlay.Visibility = Visibility.Collapsed;
                e.Handled = true;
                return;
            }
            if (SpeedPopup.IsOpen) { SpeedPopup.IsOpen = false; e.Handled = true; return; }
        }

        if (Keyboard.FocusedElement is System.Windows.Controls.TextBox or System.Windows.Controls.PasswordBox)
            return;

        if (e.Key == Key.Space) { TogglePlayPause(); e.Handled = true; }
        else if (e.Key == Key.Right && (Keyboard.Modifiers & ModifierKeys.Control) != 0) { PlayNext(false); e.Handled = true; }
        else if (e.Key == Key.Left && (Keyboard.Modifiers & ModifierKeys.Control) != 0) { PlayPrev(); e.Handled = true; }
        else if (e.Key == Key.Right && _audio.HasTrack) { _audio.Seek(_audio.CurrentTime + TimeSpan.FromSeconds(5)); UpdateDiscordPresence(); e.Handled = true; }
        else if (e.Key == Key.Left && _audio.HasTrack) { _audio.Seek(_audio.CurrentTime - TimeSpan.FromSeconds(5)); UpdateDiscordPresence(); e.Handled = true; }
        else if (e.Key == Key.Up) { VolumeSlider.Value = Math.Min(1.0, VolumeSlider.Value + 0.05); e.Handled = true; }
        else if (e.Key == Key.Down) { VolumeSlider.Value = Math.Max(0.0, VolumeSlider.Value - 0.05); e.Handled = true; }
        else if (e.Key == Key.M) { BtnMute_Click(this, new RoutedEventArgs()); e.Handled = true; }
        else if (e.Key == Key.S) { BtnShuffle_Click(this, new RoutedEventArgs()); e.Handled = true; }
        else if (e.Key == Key.R) { BtnRepeat_Click(this, new RoutedEventArgs()); e.Handled = true; }
    }

    private void ShowToast(string msg)
    {
        TxtToast.Text = msg;
        ToastBorder.Visibility = Visibility.Visible;
        ToastBorder.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation
        {
            From = ToastBorder.Opacity < 0.1 ? 0 : ToastBorder.Opacity,
            To = 1,
            Duration = TimeSpan.FromMilliseconds(140)
        });
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private string? PromptText(string title, string label)
    {
        var w = new Window
        {
            Title = title,
            Width = 360,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Owner = this,
            Background = (System.Windows.Media.Brush)FindResource("SurfaceBrush"),
            Foreground = (System.Windows.Media.Brush)FindResource("TextBrush")
        };
        App.EnableDarkTitleBar(w);

        var sp = new StackPanel { Margin = new Thickness(18) };
        sp.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap, Foreground = (System.Windows.Media.Brush)FindResource("MutedBrush") });
        var tb = new System.Windows.Controls.TextBox { Style = (Style)FindResource("DarkTextBox"), Height = 34, Margin = new Thickness(0, 0, 0, 12) };
        sp.Children.Add(tb);
        var btn = new System.Windows.Controls.Button { Content = Loc.T("dlg_ok"), Style = (Style)FindResource("PrimaryBtn") };
        string? res = null;
        btn.Click += (_, _) => { res = tb.Text.Trim(); w.DialogResult = true; };
        tb.KeyDown += (_, ke) => { if (ke.Key == Key.Enter) { res = tb.Text.Trim(); w.DialogResult = true; } };
        sp.Children.Add(btn);
        w.Content = sp;
        w.Loaded += (_, _) => tb.Focus();
        return w.ShowDialog() == true ? res : null;
    }

    private static System.Drawing.Icon CreateTrayIcon()
    {
        try
        {
            var res = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/app.ico"));
            if (res?.Stream != null)
            {
                using (res.Stream)
                    return new System.Drawing.Icon(res.Stream, 32, 32);
            }
        }
        catch { }

        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(System.Drawing.Color.Transparent);
            using var pink = new SolidBrush(System.Drawing.Color.FromArgb(255, 102, 170));
            g.FillEllipse(pink, 2, 2, 28, 28);
        }
        return System.Drawing.Icon.FromHandle(bmp.GetHicon());
    }
}
