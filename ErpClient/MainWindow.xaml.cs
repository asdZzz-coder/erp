using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace Erp.Client;

/// <summary>使用者的視窗：自動連到主機，直接顯示登入畫面。帳號、權限都由主機檢查，這裡不存任何帳號密碼。</summary>
public partial class MainWindow : Window
{
    private readonly DispatcherTimer _retry = new() { Interval = TimeSpan.FromSeconds(8) };
    private HostInfo? _host;
    private bool _busy, _webReady, _closing;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += async (_, _) => await ConnectAsync();
        // 主機比較晚開機時，等它開好就自動連上；使用者正在輸入網址時不打擾
        _retry.Tick += async (_, _) => { if (AddressBox.Text.Length == 0) await ConnectAsync(quiet: true); };
    }

    public void BringUp()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    // ---------- 找主機 ----------

    private async Task ConnectAsync(bool quiet = false)
    {
        if (_busy) return;
        _busy = true;
        _retry.Stop();
        try
        {
            if (!quiet) { StatusText.Text = "連線中…"; FailPanel.Visibility = Visibility.Collapsed; }
            var saved = HostFinder.Saved();
            // 上次的網址還是同一台主機就直接連；不是的話（主機換了 IP）再找
            if (saved is not null && await HostFinder.ProbeAsync(saved.Url) is { } same && same.Id == saved.Id) { await OpenAsync(same); return; }
            var found = await Task.Run(() => HostFinder.SearchAsync());
            if (HostFinder.Pick(saved, found) is { } pick && await HostFinder.ProbeAsync(pick.Url) is not null) { await OpenAsync(pick); return; }
            ShowFail(found.Count == 0 ? "找不到 ERP 主機" : saved is null ? "找到多台主機，請選一台" : "找不到平常用的主機",
                found.Count == 0 ? "請確認主機已經開機、主機程式有開著，而且這台電腦接在公司的網路上。連得上時會自動進入登入畫面。"
                : "不確定要選哪一台時，請先問管理員。", found);
        }
        catch (Exception e) { ShowFail("連線失敗", e.Message, []); }
        finally { _busy = false; }
    }

    private void ShowFail(string title, string hint, IReadOnlyList<HostInfo> found)
    {
        Web.Visibility = Visibility.Hidden;
        ConnectPanel.Visibility = Visibility.Visible;
        StatusText.Text = title;
        HintText.Text = hint;
        FoundList.ItemsSource = found;
        FailPanel.Visibility = Visibility.Visible;
        _retry.Start();
    }

    private async void Retry_Click(object sender, RoutedEventArgs e) => await ConnectAsync();

    private async void Found_Click(object sender, RoutedEventArgs e) => await ManualAsync(((HostInfo)((FrameworkElement)sender).Tag).Url);

    private async void Manual_Click(object sender, RoutedEventArgs e) => await ManualAsync(AddressBox.Text);

    private async void Address_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) await ManualAsync(AddressBox.Text); }

    private async Task ManualAsync(string address)
    {
        if (_busy) return;
        _busy = true;
        _retry.Stop();
        try
        {
            if (HostFinder.ParseAddress(address) is not { } url) { ShowFail("網址不對", "請輸入像 192.168.1.10 這樣的網址。", []); return; }
            StatusText.Text = "連線中…";
            if (await HostFinder.ProbeAsync(url) is not { } h) { ShowFail("連不上這台主機", $"{url} 沒有回應。請確認網址，以及主機程式有開著。", []); return; }
            AddressBox.Clear();
            await OpenAsync(h);
        }
        catch (Exception e) { ShowFail("連線失敗", e.Message, []); }
        finally { _busy = false; }
    }

    // ---------- 顯示主機的畫面 ----------

    private async Task OpenAsync(HostInfo h)
    {
        HostFinder.Save(h);
        _host = h;
        try { await InitWebAsync(); }
        catch (WebView2RuntimeNotFoundException)
        {
            // 很舊的 Windows 可能沒有這個元件，改用瀏覽器一樣能用
            Process.Start(new ProcessStartInfo(h.Url) { UseShellExecute = true });
            ShowFail("已經用瀏覽器開啟", "這台電腦缺少「Microsoft Edge WebView2」元件，所以改用瀏覽器。安裝這個元件後，就可以直接在 APP 裡使用。", []);
            _retry.Stop();
            return;
        }
        Web.CoreWebView2.Navigate(h.Url + "/");
    }

    private async Task InitWebAsync()
    {
        if (_webReady) return;
        // WebView2 要在看得到的狀態下才會初始化；Hidden 仍會建立，Collapsed 不會
        await Web.EnsureCoreWebView2Async(await CoreWebView2Environment.CreateAsync(null, Path.Combine(HostFinder.DataDirectory, "web"), new CoreWebView2EnvironmentOptions { Language = "zh-TW" }));
        var w = Web.CoreWebView2;
        w.Settings.AreDevToolsEnabled = false;
        w.Settings.IsStatusBarEnabled = false;
        w.Settings.IsPasswordAutosaveEnabled = false;
        w.Settings.IsGeneralAutofillEnabled = false;
        w.CookieManager.DeleteAllCookies(); // 每次打開 APP 都從登入畫面開始
        w.NewWindowRequested += (_, e) => e.Handled = true;
        // 只能留在主機的畫面，不會被帶到別的網站
        w.NavigationStarting += (_, e) => { if (_host is null || !e.Uri.StartsWith(_host.Url + "/", StringComparison.OrdinalIgnoreCase)) e.Cancel = true; };
        w.NavigationCompleted += async (_, e) =>
        {
            if (e.IsSuccess) { ConnectPanel.Visibility = Visibility.Collapsed; Web.Visibility = Visibility.Visible; Web.Focus(); }
            else if (e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled) await ConnectAsync();
        };
        w.ProcessFailed += (_, e) => { if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited) w.Reload(); };
        _webReady = true;
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_closing || !_webReady || Web.Visibility != Visibility.Visible) return;
        e.Cancel = true;
        // 還有沒存的單據時先問一下
        var dirty = "false";
        try { dirty = await Web.CoreWebView2.ExecuteScriptAsync("typeof dirty !== 'undefined' && !!dirty").WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (Exception x) when (x is TimeoutException or InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        if (dirty == "true" && MessageBox.Show(this, "還沒儲存的內容會不見，確定要關閉嗎？", "ERP 系統", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _closing = true;
        Close();
    }
}
