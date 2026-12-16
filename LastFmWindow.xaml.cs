using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using OsuMusicPlayer.Services;

namespace OsuMusicPlayer;

public partial class LastFmWindow : Window
{
    private readonly LastFmService _lastFm;
    private bool _suppressChecks;
    private CancellationTokenSource? _oauthCts;

    public LastFmWindow(LastFmService lastFm)
    {
        InitializeComponent();
        App.EnableDarkTitleBar(this);
        _lastFm = lastFm;
        Loaded += async (_, _) =>
        {
            await _lastFm.RefreshProfileInfoAsync();
            RefreshUI();
        };
        Closed += (_, _) => _oauthCts?.Cancel();
    }

    private void ShowError(string? msg)
    {
        if (string.IsNullOrWhiteSpace(msg))
        {
            ErrorBanner.Visibility = Visibility.Collapsed;
            return;
        }
        TxtError.Text = msg;
        ErrorBanner.Visibility = Visibility.Visible;
    }

    private void RefreshUI()
    {
        var st = _lastFm.GetStatus();
        if (st.Connected)
        {
            LoginPanel.Visibility = Visibility.Collapsed;
            ConnectedPanel.Visibility = Visibility.Visible;
            TxtSubtitle.Text = "Подключено · сессия сохранена в data\\lastfm.json";
            RunUser.Text = st.Username;
            TxtTotalPlays.Text = st.TotalPlaycount?.ToString("N0") ?? "—";
            TxtSessionPlays.Text = st.SessionScrobbles.ToString();
            TxtPending.Text = st.PendingCount.ToString();

            _suppressChecks = true;
            ChkEnabled.IsChecked = st.Enabled;
            ChkSyncLikes.IsChecked = st.SyncLikes;
            ChkCleanTitles.IsChecked = st.CleanTitles;
            _suppressChecks = false;

            BtnFlush.Visibility = st.PendingCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            BtnFlush.Content = $"Отправить оффлайн-очередь ({st.PendingCount})";
        }
        else
        {
            ConnectedPanel.Visibility = Visibility.Collapsed;
            LoginPanel.Visibility = Visibility.Visible;
            TxtSubtitle.Text = "Войдите один раз — сессия сохранится навсегда";
            if (string.IsNullOrWhiteSpace(TxtApiKey.Text) && !string.IsNullOrWhiteSpace(st.ApiKey))
                TxtApiKey.Text = st.ApiKey;
            LblSecret.Text = st.HasApiKeys ? "Shared Secret (уже сохранён, можно оставить пустым)" : "Shared Secret";
            SelectTab(browser: true);
        }
    }

    private void SelectTab(bool browser)
    {
        BrowserAuthPanel.Visibility = browser ? Visibility.Visible : Visibility.Collapsed;
        PasswordAuthPanel.Visibility = browser ? Visibility.Collapsed : Visibility.Visible;
        var activeBg = new SolidColorBrush(System.Windows.Media.Color.FromArgb(60, 213, 16, 7));
        var normalBg = new SolidColorBrush(System.Windows.Media.Color.FromArgb(20, 255, 255, 255));
        TabBrowser.Background = browser ? activeBg : normalBg;
        TabPassword.Background = browser ? normalBg : activeBg;
    }

    private void TabBrowser_Click(object sender, RoutedEventArgs e) => SelectTab(true);
    private void TabPassword_Click(object sender, RoutedEventArgs e) => SelectTab(false);

    private void BtnCreateKey_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("https://www.last.fm/api/account/create") { UseShellExecute = true }); }
        catch { }
    }

    private void BtnOpenProfile_Click(object sender, RoutedEventArgs e)
    {
        var url = _lastFm.GetStatus().ProfileUrl;
        if (!string.IsNullOrWhiteSpace(url))
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch { }
        }
    }

    private void OptionChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressChecks) return;
        _lastFm.UpdateSettings(ChkEnabled.IsChecked == true, ChkSyncLikes.IsChecked == true, ChkCleanTitles.IsChecked == true);
    }

    private async void BtnFlush_Click(object sender, RoutedEventArgs e)
    {
        BtnFlush.IsEnabled = false;
        int sent = await _lastFm.FlushPendingScrobblesAsync();
        BtnFlush.IsEnabled = true;
        ShowError(sent == 0 ? "Не удалось отправить очередь — проверьте подключение к интернету." : null);
        RefreshUI();
    }

    private void BtnLogout_Click(object sender, RoutedEventArgs e)
    {
        _lastFm.Logout();
        ShowError(null);
        RefreshUI();
    }

    private async void BtnWebAuth_Click(object sender, RoutedEventArgs e)
    {
        ShowError(null);
        _oauthCts?.Cancel();
        _oauthCts = new CancellationTokenSource();
        var ct = _oauthCts.Token;

        int port = FindFreePort();
        string cbUrl = $"http://127.0.0.1:{port}/callback";
        var start = _lastFm.StartWebAuth(TxtApiKey.Text, TxtApiSecret.Password, cbUrl);
        if (!start.Ok || string.IsNullOrWhiteSpace(start.AuthUrl))
        {
            ShowError(start.Error);
            return;
        }

        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        try
        {
            listener.Start();
        }
        catch (Exception ex)
        {
            ShowError($"Не удалось открыть локальный порт для входа: {ex.Message}");
            return;
        }

        BtnWebAuth.IsEnabled = false;
        TxtWebWait.Visibility = Visibility.Visible;

        try
        {
            Process.Start(new ProcessStartInfo(start.AuthUrl) { UseShellExecute = true });
        }
        catch { }

        try
        {
            using var reg = ct.Register(() => { try { listener.Stop(); } catch { } });
            var ctx = await listener.GetContextAsync();
            string? token = ctx.Request.QueryString["token"];

            LastFmResult res = string.IsNullOrWhiteSpace(token)
                ? new LastFmResult { Ok = false, Error = "Last.fm не вернул токен авторизации." }
                : await _lastFm.CompleteWebAuthAsync(token);

            string html = RenderCallbackHtml(res.Ok, res.Ok
                ? $"Успешный вход как <b>{WebUtility.HtmlEncode(res.Username)}</b>! Можете закрыть вкладку."
                : $"Ошибка входа: {WebUtility.HtmlEncode(res.Error ?? "")}");
            byte[] buf = Encoding.UTF8.GetBytes(html);
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.ContentLength64 = buf.Length;
            await ctx.Response.OutputStream.WriteAsync(buf, ct);
            ctx.Response.Close();

            if (!res.Ok) ShowError(res.Error);
            else await _lastFm.RefreshProfileInfoAsync();
            RefreshUI();
        }
        catch when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
        finally
        {
            BtnWebAuth.IsEnabled = true;
            TxtWebWait.Visibility = Visibility.Collapsed;
        }
    }

    private void TxtPassword_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter) BtnPassLogin_Click(sender, e);
    }

    private async void BtnPassLogin_Click(object sender, RoutedEventArgs e)
    {
        ShowError(null);
        BtnPassLogin.IsEnabled = false;
        var res = await _lastFm.LoginWithPasswordAsync(TxtApiKey.Text, TxtApiSecret.Password, TxtUsername.Text, TxtPassword.Password);
        BtnPassLogin.IsEnabled = true;
        if (!res.Ok)
        {
            ShowError(res.Error);
            return;
        }
        TxtPassword.Clear();
        await _lastFm.RefreshProfileInfoAsync();
        RefreshUI();
    }

    private static int FindFreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static string RenderCallbackHtml(bool ok, string msg)
    {
        string color = ok ? "#ff66aa" : "#ff5566";
        string icon = ok ? "✓" : "✕";
        return $"<!DOCTYPE html><html lang=\"ru\"><head><meta charset=\"utf-8\"/><title>Last.fm</title><style>body{{margin:0;min-height:100vh;display:flex;align-items:center;justify-content:center;background:#0b0d13;color:#f2f4fa;font-family:'Segoe UI',sans-serif}}.c{{background:#141824;border:1px solid #262c42;border-radius:16px;padding:30px 36px;text-align:center;max-width:420px}}.b{{width:52px;height:52px;border-radius:50%;background:{color};color:#fff;font-size:26px;font-weight:700;display:inline-flex;align-items:center;justify-content:center;margin-bottom:14px}}p{{color:#9aa3bd;font-size:14px;line-height:1.5}}</style></head><body><div class=\"c\"><div class=\"b\">{icon}</div><h2>Last.fm</h2><p>{msg}</p></div></body></html>";
    }
}
