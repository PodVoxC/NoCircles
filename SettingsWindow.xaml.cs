using System.Windows;
using OsuMusicPlayer.Services;

namespace OsuMusicPlayer;

public partial class SettingsWindow : Window
{
    private readonly AppSettingsService _settingsSvc;
    private readonly Action<bool> _onListCoversChanged;
    private readonly Action<bool> _onUnicodeChanged;
    private readonly Action _onPickFolder;
    private readonly Action _onCheckUpdate;
    private bool _suppress;

    public SettingsWindow(
        AppSettingsService settingsSvc,
        string currentOsuDir,
        string versionText,
        Action<bool> onListCoversChanged,
        Action<bool> onUnicodeChanged,
        Action onPickFolder,
        Action onCheckUpdate)
    {
        InitializeComponent();
        App.EnableDarkTitleBar(this);

        _settingsSvc = settingsSvc;
        _onListCoversChanged = onListCoversChanged;
        _onUnicodeChanged = onUnicodeChanged;
        _onPickFolder = onPickFolder;
        _onCheckUpdate = onCheckUpdate;

        _suppress = true;
        ChkListCovers.IsChecked = _settingsSvc.Settings.ShowListCovers;
        ChkUnicode.IsChecked = _settingsSvc.Settings.UseUnicode;
        _suppress = false;

        TxtOsuDir.Text = currentOsuDir;
        TxtVersion.Text = $"NoCircles {versionText}";
    }

    private void ChkListCovers_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppress) return;
        bool val = ChkListCovers.IsChecked == true;
        _settingsSvc.Settings.ShowListCovers = val;
        _settingsSvc.Save();
        _onListCoversChanged(val);
    }

    private void ChkUnicode_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppress) return;
        bool val = ChkUnicode.IsChecked == true;
        _settingsSvc.Settings.UseUnicode = val;
        _settingsSvc.Save();
        _onUnicodeChanged(val);
    }

    private void BtnPickFolder_Click(object sender, RoutedEventArgs e)
    {
        _onPickFolder();
        TxtOsuDir.Text = _settingsSvc.Settings.OsuDir ?? TxtOsuDir.Text;
    }

    private void BtnCheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        _onCheckUpdate();
        Close();
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
}
