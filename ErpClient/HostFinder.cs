using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Erp.Client;

/// <summary>找到的一台主機。</summary>
public record HostInfo(string Id, string Name, string Url);

/// <summary>在公司網路裡找 ERP 主機，並記住上次連的是哪一台。</summary>
public static class HostFinder
{
    private const int UdpPort = 5080, DefaultHttpPort = 5080;
    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(3) }) { Timeout = TimeSpan.FromSeconds(4) };

    // ERP_CLIENT_DIR 可指定其他資料夾（測試用）；平常存在 %LocalAppData%\ErpClient
    public static readonly string DataDirectory = Environment.GetEnvironmentVariable("ERP_CLIENT_DIR")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ErpClient");

    private static string FilePath => Path.Combine(DataDirectory, "host.json");

    public static HostInfo? Saved()
    {
        try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<HostInfo>(File.ReadAllText(FilePath)) is { Id: not null, Url: not null } h ? h : null : null; }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    public static void Save(HostInfo h)
    {
        try
        {
            Directory.CreateDirectory(DataDirectory);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(h));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* 記不住也沒關係，下次再找一次 */ }
    }

    /// <summary>
    /// 決定要自動連哪一台：上次連過的那台優先（就算它換了 IP）；第一次使用時，只找到一台才自動連。
    /// 找到的是別台時不自動連，讓使用者自己選，避免有人誤開另一台主機時大家連錯。
    /// </summary>
    public static HostInfo? Pick(HostInfo? saved, IReadOnlyList<HostInfo> found) =>
        saved is not null ? found.FirstOrDefault(h => h.Id == saved.Id) : found.Count == 1 ? found[0] : null;

    /// <summary>確認這個網址真的是 ERP 主機。連不上或不是時回傳 null。</summary>
    public static async Task<HostInfo?> ProbeAsync(string url)
    {
        try
        {
            using var doc = JsonDocument.Parse(await Http.GetStringAsync(url + "/api/hello"));
            return new(doc.RootElement.GetProperty("id").GetString()!, doc.RootElement.GetProperty("name").GetString()!, url);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
    }

    /// <summary>把使用者輸入的「192.168.1.10」「主機名稱:5081」或完整網址整理成網址；不對時回傳 null。</summary>
    public static string? ParseAddress(string? text)
    {
        var s = (text ?? "").Trim();
        if (s.Length == 0) return null;
        var full = s.Contains("://") ? s : "http://" + s;
        if (!Uri.TryCreate(full, UriKind.Absolute, out var u) || u.Scheme != "http" || u.Host.Length == 0) return null;
        // 沒寫連接埠就用預設的 5080
        var hasPort = full["http://".Length..].Split('/')[0].EndsWith(":" + u.Port);
        return $"http://{u.Host}:{(hasPort ? u.Port : DefaultHttpPort)}";
    }

    /// <summary>在區域網路廣播詢問，收集回答的主機；同一台只留一個，這台電腦自己的優先。</summary>
    public static async Task<List<HostInfo>> SearchAsync(int udpPort = UdpPort, int waitMs = 1200)
    {
        var found = new Dictionary<string, HostInfo>();
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0)) { EnableBroadcast = true };
        var ask = Encoding.ASCII.GetBytes("ERP-DISCOVER-1");
        var targets = Broadcasts().Prepend(IPAddress.Loopback).Append(IPAddress.Broadcast).Distinct().ToList();
        var until = DateTime.UtcNow.AddMilliseconds(waitMs);
        for (var round = 0; DateTime.UtcNow < until; round++)
        {
            if (round < 2) foreach (var t in targets) try { await udp.SendAsync(ask, new IPEndPoint(t, udpPort)); } catch (SocketException) { }
            // 分兩輪問，避免封包剛好掉了
            var roundEnd = round == 0 ? DateTime.UtcNow.AddMilliseconds(waitMs / 2.0) : until;
            while (roundEnd - DateTime.UtcNow is { Ticks: > 0 } left)
            {
                using var cts = new CancellationTokenSource(left);
                try
                {
                    var r = await udp.ReceiveAsync(cts.Token);
                    if (Parse(r) is { } h && (!found.ContainsKey(h.Id) || IPAddress.IsLoopback(r.RemoteEndPoint.Address))) found[h.Id] = h;
                }
                catch (OperationCanceledException) { }
                catch (SocketException) { } // 某個位址沒有主機
            }
        }
        return [.. found.Values.OrderBy(h => h.Name)];
    }

    private static HostInfo? Parse(UdpReceiveResult r)
    {
        try
        {
            using var doc = JsonDocument.Parse(r.Buffer);
            var e = doc.RootElement;
            var port = e.GetProperty("port").GetInt32();
            var (id, name) = (e.GetProperty("id").GetString(), e.GetProperty("name").GetString());
            return port is < 1 or > 65535 || string.IsNullOrEmpty(id) ? null : new(id, name ?? "", $"http://{r.RemoteEndPoint.Address}:{port}");
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { return null; }
    }

    /// <summary>每張網路卡所在網段的廣播位址。</summary>
    private static IEnumerable<IPAddress> Broadcasts() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && a.IPv4Mask.GetAddressBytes().Any(b => b != 0))
            .Select(a => new IPAddress(a.Address.GetAddressBytes().Zip(a.IPv4Mask.GetAddressBytes(), (ip, m) => (byte)(ip | ~m)).ToArray()));
}
