using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Erp.Core;
using Erp.Data;
using Erp.Web;

namespace Erp.Tests;

/// <summary>真的開伺服器、用 HTTP 連線測試。</summary>
public class ServerTests : Fixture, IAsyncLifetime
{
    private Server _server = null!;

    public async Task InitializeAsync()
    {
        _server = new Server(Db, Path.Combine(Dir, "error.log"));
        await _server.StartAsync(0, loopbackOnly: true);
        Db.Write(t =>
        {
            Accounts.Save(t, Admin, new UserIn(null, "boss", "老闆", "boss-pass-1", true, false, false));
            Accounts.Save(t, Admin, new UserIn(null, "wh", "倉管", "wh-pass-123", false, false, true));
        });
    }

    public async Task DisposeAsync() => await _server.DisposeAsync();

    private HttpClient Client(bool header = true)
    {
        var c = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = new Uri($"http://127.0.0.1:{_server.Port}") };
        if (header) c.DefaultRequestHeaders.Add("X-Erp", "1");
        return c;
    }

    private async Task<HttpClient> Login(string user, string pw)
    {
        var c = Client();
        (await c.PostAsJsonAsync("/api/login", new { username = user, password = pw })).EnsureSuccessStatusCode();
        return c;
    }

    [Fact]
    public async Task 沒登入不能用_畫面檔案可以讀()
    {
        using var c = Client();
        foreach (var f in new[] { "/", "/app.js", "/pages.js", "/style.css", "/favicon.ico" }) Assert.Equal(HttpStatusCode.OK, (await c.GetAsync(f)).StatusCode);
        foreach (var p in new[] { "/api/me", "/api/items", "/api/home", "/api/users", "/api/export/items", "/api/docs" }) Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync(p)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostAsJsonAsync("/api/items", new { partNo = "X", name = "X" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync("/api/nothing")).StatusCode);
    }

    [Fact]
    public async Task 登入_登出_打錯太多次會暫停()
    {
        using var c = await Login("BOSS", "boss-pass-1");
        Assert.True((await c.GetFromJsonAsync<JsonElement>("/api/me")).GetProperty("admin").GetBoolean());
        Assert.Contains("老闆", _server.Online);
        await c.PostAsJsonAsync("/api/logout", new { });
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/me")).StatusCode);
        for (int i = 0; i < 5; i++) Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostAsJsonAsync("/api/login", new { username = "boss", password = "錯" })).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await c.PostAsJsonAsync("/api/login", new { username = "boss", password = "boss-pass-1" })).StatusCode);
    }

    [Fact]
    public async Task 倉管看不到金額_也不能管理帳號()
    {
        var a = NewItem("A");
        var po = Buy(a, 2, 77.77m);
        using var wh = await Login("wh", "wh-pass-123");
        using var boss = await Login("boss", "boss-pass-1");
        foreach (var p in new[] { "/api/home", "/api/items", $"/api/items/{a}", "/api/pos", $"/api/pos/{po}", "/api/docs", "/api/docs/1" })
        {
            Assert.DoesNotContain("_m\"", await wh.GetStringAsync(p));
            if (p != "/api/docs") Assert.Contains("_m\"", await boss.GetStringAsync(p));
        }
        foreach (var p in new[] { "/api/users", "/api/audit", "/api/reqlines" }) Assert.Equal(HttpStatusCode.Forbidden, (await wh.GetAsync(p)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await wh.PostAsync("/api/import", new ByteArrayContent([1, 2, 3]))).StatusCode);
    }

    [Fact]
    public async Task 錯誤訊息_與跨站請求()
    {
        using var c = await Login("boss", "boss-pass-1");
        var r = await c.PostAsJsonAsync("/api/items", new { partNo = "", name = "X" });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains("料號", (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        foreach (var bad in new[] { "{", "", "null", """{"partNo":"X","name":"X","safety":"abc"}""" })
            Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsync("/api/items", new StringContent(bad, null, "application/json"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await c.PostAsJsonAsync("/api/items", new { partNo = "X", name = "X", supplierId = 999 })).StatusCode);
        c.DefaultRequestHeaders.Remove("X-Erp");
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/items", new { partNo = "Y", name = "Y" })).StatusCode);
        Assert.Empty(Db.Read(t => Master.Items(t, null, null, false, true, false)));
        Assert.False(File.Exists(Path.Combine(Dir, "error.log")));
    }

    [Fact]
    public async Task 只有管理員能建立帳號和改權限()
    {
        Db.Write(t => Accounts.Save(t, Admin, new UserIn(null, "buy", "採購", "buy-pass-123", false, true, false)));
        Db.Write(t => Accounts.Save(t, Admin, new UserIn(null, "staff2", "一般", "staff-pass-1", false, false, false)));
        long Count() => Db.Read(t => t.Long("SELECT count(*) FROM users"));
        var before = Count();
        foreach (var (name, pw) in new[] { ("wh", "wh-pass-123"), ("buy", "buy-pass-123"), ("staff2", "staff-pass-1") })
        {
            using var c = await Login(name, pw);
            var id = Db.Read(t => t.Long("SELECT id FROM users WHERE username=$1", name));
            Assert.Equal(HttpStatusCode.Forbidden, (await c.PostAsJsonAsync("/api/users", new { username = "new-" + name, display = "新", password = "new-pass-123", active = true })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await c.PostAsJsonAsync("/api/users", new { id, username = name, display = name, admin = true, active = true })).StatusCode);
            Assert.Equal(0, Db.Read(t => t.Long("SELECT is_admin FROM users WHERE id=$1", id)));
        }
        Assert.Equal(before, Count());
        using var boss = await Login("boss", "boss-pass-1");
        Assert.Equal(HttpStatusCode.OK, (await boss.PostAsJsonAsync("/api/users", new { username = "newbie", display = "新人", password = "new-pass-123", stock = true, active = true })).StatusCode);
        Assert.Equal(1, Db.Read(t => t.Long("SELECT is_stock FROM users WHERE username='newbie'")));
    }

    [Fact]
    public async Task 主機視窗只能重設現有管理員的密碼()
    {
        Assert.Throws<Oops>(() => Db.Write(t => { Accounts.SetupAdmin(t, "stranger", "外人", "stranger-1"); return 0; }));
        Assert.Throws<Oops>(() => Db.Write(t => { Accounts.SetupAdmin(t, "wh", "倉管", "stranger-1"); return 0; }));
        Assert.Equal(0, Db.Read(t => t.Long("SELECT count(*) FROM users WHERE username='stranger' OR (username='wh' AND is_admin=1)")));
        using (await Login("wh", "wh-pass-123")) { } // 密碼沒有被改掉
        Db.Write(t => { Accounts.SetupAdmin(t, "boss", null, "boss-new-22"); return 0; });
        using (await Login("boss", "boss-new-22")) { }
        Db.Write(t => { t.Exec("UPDATE users SET is_admin=0"); return 0; });
        Db.Write(t => { Accounts.SetupAdmin(t, "first", "第一位", "first-pass-1"); return 0; }); // 沒有管理員時才能建立
        using (await Login("first", "first-pass-1")) { }
    }

    [Fact]
    public async Task 重設密碼或停用會登出()
    {
        using var wh = await Login("wh", "wh-pass-123");
        var id = Db.Read(t => t.Long("SELECT id FROM users WHERE username='wh'"));
        Db.Write(t => Accounts.Save(t, Admin, new UserIn(id, "wh", "倉管", null, false, false, true, false)));
        Assert.Equal(HttpStatusCode.Unauthorized, (await wh.GetAsync("/api/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await wh.PostAsJsonAsync("/api/login", new { username = "wh", password = "wh-pass-123" })).StatusCode);
    }

    [Theory]
    [InlineData("127.0.0.1", true)] [InlineData("192.168.1.20", true)] [InlineData("10.1.2.3", true)] [InlineData("172.16.0.1", true)] [InlineData("172.31.9.9", true)]
    [InlineData("::ffff:192.168.0.5", true)] [InlineData("fe80::1", true)] [InlineData("::1", true)]
    [InlineData("8.8.8.8", false)] [InlineData("172.32.0.1", false)] [InlineData("192.169.0.1", false)] [InlineData("2001:4860:4860::8888", false)] [InlineData("::ffff:8.8.8.8", false)]
    public void 只接受區域網路(string ip, bool ok) => Assert.Equal(ok, Server.IsLan(IPAddress.Parse(ip)));
}
