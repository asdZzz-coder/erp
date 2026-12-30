using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Erp.Core;
using Erp.Data;
using Erp.Services;
using Erp.Web;
using Microsoft.Win32;

namespace Erp;

/// <summary>主機視窗：啟動伺服器、顯示連線網址、重設管理員密碼、備份與還原。日常作業都在使用者的 APP（ErpClient）裡做。</summary>
public partial class MainWindow : Window
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunName = "ErpSystem";
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly UpdateService _update = new();
    private readonly Db _db = new(Path.Combine(AppSettings.DataDirectory, "erp.db"));
    private readonly Backup _backup;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(10) };
    private Server? _server;
    private Discovery? _discovery;
    private DateTime _nextBackupCheck;
    private bool _busy, _closing;

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    public MainWindow()
    {
        InitializeComponent();
        _backup = new Backup(_db, Path.Combine(AppSettings.DataDirectory, "backup"), () => _settings.ExtraBackupDir);
        Title = $"ERP 主機（{_update.CurrentVersion}）";
        VersionText.Text = "版本：" + _update.CurrentVersion;
        PortBox.Text = _settings.Port.ToString();
        ExtraBox.Text = _settings.ExtraBackupDir;
        InitAutoStart();
        Loaded += async (_, _) => await StartAsync();
        _timer.Tick += async (_, _) => await TickAsync();
    }

    // ---------- 啟動與狀態 ----------

    private async Task StartAsync()
    {
        try
        {
            await Task.Run(() =>
            {
                // 新版要改資料表時，先留一份升級前的資料
                if (File.Exists(_db.Path) && _db.Read(t => t.Long("PRAGMA user_version")) is > 0 and var v && v < Schema.Latest) _backup.Now("before-upgrade");
                _db.Init();
                _db.Write(t => { Accounts.EnsureAdmin(t); });
            });
            // ERP_LOOPBACK=1：只給本機連（開發測試用，不會觸發防火牆詢問）
            var loopback = Environment.GetEnvironmentVariable("ERP_LOOPBACK") == "1";
            var s = new Server(_db, Path.Combine(AppSettings.DataDirectory, "error.log"));
            try { await s.StartAsync(_settings.Port, loopback); }
            catch { await s.DisposeAsync(); throw; }
            _server = s;
            SetThreadExecutionState(0x80000000 | 0x00000001); // 執行中不要自動睡眠
            StatusText.Text = "運作中";
            // 自動尋找用的連接埠被占用時，主機照常運作，使用者改用網址連線
            try { _discovery = Discovery.Start(Discovery.HostId(_db), s.Port, loopback); }
            catch (SocketException) { StatusText.Text = "運作中（APP 無法自動找到這台主機，請讓使用者輸入下面的網址）"; }
        }
        catch (Exception e)
        {
            StatusText.Text = "沒有啟動：" + (e is IOException && e.InnerException is not null ? $"連接埠 {_settings.Port} 已經被其他程式使用，請在下面改成別的號碼（例如 5081）後按「套用」。" : e.Message);
        }
        OpenButton.IsEnabled = _server is not null;
        ShowUrls();
        ShowBackup();
        _timer.Start();
        await TickAsync();
    }

    private async Task StopAsync()
    {
        _timer.Stop();
        _discovery?.Dispose();
        _discovery = null;
        if (_server is { } s) { _server = null; await s.DisposeAsync(); }
        SetThreadExecutionState(0x80000000);
    }

    private async Task TickAsync()
    {
        if (_server is null || _busy) return;
        var names = _server.Online;
        ShowDefault();
        OnlineText.Text = names.Count > 0 ? "最近 5 分鐘使用中：" + string.Join("、", names) : "目前沒有人在使用";
        if (DateTime.Now < _nextBackupCheck) return;
        _nextBackupCheck = DateTime.Now.AddMinutes(10);
        try { await Task.Run(_backup.DailyIfDue); ShowBackup(); }
        catch (Exception e) { BackupText.Text = "⚠ 今天的備份沒有成功：" + e.Message; }
        ShowUrls(); // 主機的網路位址可能會變
    }

    private void ShowUrls()
    {
        if (_server is null) { UrlList.ItemsSource = null; return; }
        var ips = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            // 有預設閘道的才是真正接到公司網路的，排在前面；虛擬網卡通常沒有
            .Select(n => n.GetIPProperties()).OrderByDescending(p => p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
            .SelectMany(p => p.UnicastAddresses).Select(a => a.Address)
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && Server.IsLan(a) && !a.ToString().StartsWith("169.254."));
        var urls = ips.Select(a => $"http://{a}:{_server.Port}").Distinct().ToList();
        if (urls.Count == 0) urls.Add($"http://localhost:{_server.Port}");
        if (UrlList.ItemsSource is not List<string> old || !old.SequenceEqual(urls)) UrlList.ItemsSource = urls;
    }

    /// <summary>還在用預設密碼時一直提醒，換掉後就消失。</summary>
    private void ShowDefault()
    {
        var on = _db.Read(t => t.Long("SELECT count(*) FROM users WHERE pw_default=1 AND active=1")) > 0;
        DefaultText.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (on) DefaultText.Text = $"⚠ 管理員還在用預設密碼（帳號 {Accounts.DefaultAdmin}，密碼 {Accounts.DefaultPassword}）。請登入後按左下角的「修改密碼」更換。";
    }

    private void ShowBackup() =>
        BackupText.Text = (_backup.Last is { } t ? $"最近一次：{t:yyyy/MM/dd HH:mm}。" : "還沒有備份。") + "每天自動備份，保留 30 天，加上最近一年每月一份。"
            + (_backup.LastError is { } e ? "\n⚠ " + e : _settings.ExtraBackupDir.Length == 0 ? "\n⚠ 還沒有設定第二個備份位置，目前只備份在這台電腦上。" : "");

    /// <summary>執行一個動作，過程中不能再按其他按鈕，出錯時顯示原因。</summary>
    private async Task Do(Func<Task> f)
    {
        if (_busy) return;
        _busy = true;
        IsEnabled = false;
        try { await f(); }
        catch (Exception e) { MessageBox.Show(this, e.Message, "ERP 主機", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally { _busy = false; IsEnabled = true; }
    }

    // ---------- 管理員 ----------

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        SetupPanel.Visibility = Visibility.Visible;
        AdminName.Focus();
    }

    private void AdminCancel_Click(object sender, RoutedEventArgs e) => HideSetup();

    private void HideSetup()
    {
        AdminPassword.Clear();
        AdminAgain.Clear();
        SetupPanel.Visibility = Visibility.Collapsed;
    }

    private async void AdminSave_Click(object sender, RoutedEventArgs e) => await Do(async () =>
    {
        if (AdminPassword.Password != AdminAgain.Password) throw new Oops("兩次打的密碼不一樣。");
        string n = AdminName.Text, p = AdminPassword.Password;
        await Task.Run(() => _db.Write(t => Accounts.ResetAdmin(t, n, p)));
        HideSetup();
        ShowDefault();
        MessageBox.Show(this, "管理員密碼已重設，請用新密碼登入。", "ERP 主機");
    });

    // ---------- 連線 ----------

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText((string)((FrameworkElement)sender).Tag); } catch (COMException) { /* 剪貼簿被別的程式占用，再按一次即可 */ }
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (_server is not null) Shell($"http://localhost:{_server.Port}");
    }

    private static void Shell(string target) => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });

    private async void Port_Click(object sender, RoutedEventArgs e) => await Do(async () =>
    {
        if (!int.TryParse(PortBox.Text.Trim(), out var p) || p is < 1024 or > 65535) throw new Oops("連接埠要是 1024 到 65535 的數字。");
        await StopAsync();
        _settings.Port = p;
        _settings.Save();
        await StartAsync();
    });

    // ---------- 備份 ----------

    private async void Backup_Click(object sender, RoutedEventArgs e) => await Do(async () =>
    {
        await Task.Run(() => _backup.Now());
        ShowBackup();
    });

    private void OpenBackup_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(_backup.Folder);
        Shell(_backup.Folder);
    }

    private async void PickExtra_Click(object sender, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog { Title = "選第二個備份位置" };
        if (d.ShowDialog(this) == true) await SetExtra(d.FolderName);
    }

    private async void ClearExtra_Click(object sender, RoutedEventArgs e) => await SetExtra("");

    private Task SetExtra(string dir) => Do(async () =>
    {
        _settings.ExtraBackupDir = dir;
        _settings.Save();
        ExtraBox.Text = dir;
        if (dir.Length > 0) await Task.Run(() => _backup.Now());
        ShowBackup();
    });

    private async void Restore_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(_backup.Folder);
        var d = new OpenFileDialog { Title = "選要還原的備份", Filter = "ERP 備份 (*.db)|*.db", InitialDirectory = _backup.Folder };
        if (d.ShowDialog(this) != true) return;
        await Do(async () =>
        {
            await Task.Run(() => Backup.Validate(d.FileName));
            if (MessageBox.Show(this, $"要把資料換回這份備份嗎？\n\n{Path.GetFileName(d.FileName)}（{File.GetLastWriteTime(d.FileName):yyyy/MM/dd HH:mm}）\n\n之後新增的單據都會不見，所有人要重新登入。\n目前的資料會先另存一份（before-restore 開頭），選錯時可以再還原回來。",
                    "從備份還原", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            await StopAsync();
            try { await Task.Run(() => _backup.Restore(d.FileName)); }
            finally { await StartAsync(); }
            MessageBox.Show(this, "已還原。", "ERP 主機");
        });
    }

    // ---------- 自動開啟、更新、關閉 ----------

    private void InitAutoStart()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        var on = k?.GetValue(RunName) is string;
        AutoStartBox.IsChecked = on;
        // 程式資料夾可能被搬動過，每次開啟都更新成目前的位置
        if (on && _update.IsRelease) k!.SetValue(RunName, $"\"{Environment.ProcessPath}\"");
    }

    private void AutoStart_Click(object sender, RoutedEventArgs e)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        if (AutoStartBox.IsChecked == true) k.SetValue(RunName, $"\"{Environment.ProcessPath}\"");
        else k.DeleteValue(RunName, throwOnMissingValue: false);
    }

    private async void Update_Click(object sender, RoutedEventArgs e) => await Do(async () =>
    {
        var v = await _update.CheckAsync();
        if (v is null)
        {
            MessageBox.Show(this, _update.IsRelease ? "已經是最新版。" : "這是開發版，不檢查更新。", "檢查更新");
            return;
        }
        if (MessageBox.Show(this, $"有新版 v{v}，要開啟下載頁嗎？\n\n下載主機用的 ErpHost.zip 後，先關閉這個程式，再把解壓縮的檔案覆蓋到原本的資料夾，重新開啟就完成更新。資料不會受影響。",
                "檢查更新", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes) Shell(UpdateService.DownloadPage);
    });

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_closing || _server is null) return;
        e.Cancel = true;
        if (_busy) return;
        if (MessageBox.Show(this, "關閉後，其他電腦就會連不上 ERP。確定要關閉嗎？\n\n只是不想看到視窗的話，按最小化就好。", "ERP 主機", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _closing = true;
        IsEnabled = false;
        await StopAsync();
        Close();
    }
}
