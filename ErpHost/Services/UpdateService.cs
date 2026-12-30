using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace Erp.Services;

/// <summary>檢查 GitHub Releases 有沒有新版。下載與更新由「APP 啟動器」負責，本程式只提醒。</summary>
public class UpdateService
{
    private const string LatestUrl = "https://api.github.com/repos/asdZzz-coder/erp/releases/latest";

    /// <summary>用安裝檔安裝的版本。目前只透過啟動器發佈，沒有安裝檔。</summary>
    public bool IsInstalled => false;

    /// <summary>是否由「APP 啟動器」下載執行：啟動器會在版本資料夾放 .launcher.json。</summary>
    public bool IsLauncherManaged { get; } = FindLauncherMarker(AppContext.BaseDirectory);

    public bool IsRelease => IsInstalled || IsLauncherManaged;

    public Version Version
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);
            return new Version(v.Major, v.Minor, Math.Max(v.Build, 0));
        }
    }

    public string CurrentVersion => IsRelease ? "v" + Version : "開發版";

    internal static bool FindLauncherMarker(string dir)
    {
        for (var d = new DirectoryInfo(dir); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, ".launcher.json"))) return true;
        return false;
    }

    /// <summary>有新版時回傳版本；已是最新、或開發版時回傳 null。</summary>
    public async Task<Version?> CheckAsync()
    {
        if (!IsRelease) return null;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ErpSystem-Updater");
        using var resp = await http.GetAsync(LatestUrl);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return null; // 還沒有發佈過
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "";
        return Version.TryParse(tag.TrimStart('v', 'V'), out var latest) && latest > Version ? latest : null;
    }
}
