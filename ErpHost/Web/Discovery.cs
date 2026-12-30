using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Erp.Data;

namespace Erp.Web;

/// <summary>
/// 讓使用者的 APP 自動找到主機：APP 在區域網路廣播詢問，主機回答自己的連接埠，使用者就不用輸入網址。
/// 只回答主機識別碼、電腦名稱和連接埠，不含公司或帳號資料。
/// </summary>
public sealed class Discovery : IDisposable
{
    public const int UdpPort = 5080;
    public const string Question = "ERP-DISCOVER-1";
    private readonly UdpClient _udp;

    private Discovery(UdpClient udp) => _udp = udp;

    public static Discovery Start(string hostId, int httpPort, bool loopbackOnly = false, int udpPort = UdpPort)
    {
        var d = new Discovery(new UdpClient(new IPEndPoint(loopbackOnly ? IPAddress.Loopback : IPAddress.Any, udpPort)));
        var answer = JsonSerializer.SerializeToUtf8Bytes(new { id = hostId, name = Environment.MachineName, port = httpPort });
        _ = d.LoopAsync(answer);
        return d;
    }

    /// <summary>主機的識別碼，存在資料庫裡；換電腦或還原備份後還是同一台主機。</summary>
    public static string HostId(Db db) => db.Read(t => t.Setting("host_id")) ?? db.Write(t =>
    {
        var id = Guid.NewGuid().ToString("N");
        t.Setting("host_id", id);
        return id;
    });

    private async Task LoopAsync(byte[] answer)
    {
        while (true)
        {
            try
            {
                var r = await _udp.ReceiveAsync();
                if (Server.IsLan(r.RemoteEndPoint.Address) && Encoding.ASCII.GetString(r.Buffer) == Question) await _udp.SendAsync(answer, r.RemoteEndPoint);
            }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { if (_udp.Client is null) return; await Task.Delay(100); } // 對方已經關閉，繼續等下一個
        }
    }

    public void Dispose() => _udp.Dispose();
}
