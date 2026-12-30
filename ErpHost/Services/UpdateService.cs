using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace Erp.Services;

/// <summary>檢查 GitHub Releases 有沒有新版。只提醒並開啟下載頁，由使用者自己下載、覆蓋。</summary>
public class UpdateService
{
    public const string DownloadPage = "https://github.com/asdZzz-coder/erp/releases/latest";
    private const string LatestUrl = "https://api.github.com/repos/asdZzz-coder/erp/releases/latest";

    /// <summary>正式打包的版本（Release 組態）；從原始碼執行的是開發版，不檢查更新。</summary>
#if DEBUG
    public bool IsRelease => false;
#else
    public bool IsRelease => true;
#endif

    public Version Version { get; } = ThreeParts(Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0));

    public string CurrentVersion => IsRelease ? "v" + Version : "開發版";

    /// <summary>有新版時回傳版本；已是最新、還沒發佈過、或開發版時回傳 null。</summary>
    public async Task<Version?> CheckAsync()
    {
        if (!IsRelease) return null;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ErpSystem-Updater");
        using var resp = await http.GetAsync(LatestUrl);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return Newer(doc.RootElement.GetProperty("tag_name").GetString(), Version);
    }

    /// <summary>標籤（例如 v0.2.0）比目前版本新時回傳該版本，否則 null。</summary>
    internal static Version? Newer(string? tag, Version current) =>
        Version.TryParse((tag ?? "").TrimStart('v', 'V'), out var v) && ThreeParts(v) > current ? ThreeParts(v) : null;

    private static Version ThreeParts(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));
}
