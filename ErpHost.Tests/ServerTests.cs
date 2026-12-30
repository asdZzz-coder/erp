using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Erp.Client;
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
            Accounts.Save(t, Admin, new UserIn(null, "boss", "老闆", "boss-pw1", true, false, false));
            Accounts.Save(t, Admin, new UserIn(null, "wh", "倉管", "wh-pw123", false, false, true));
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
        foreach (var f in new[] { "/", "/app.js", "/pages.js", "/sales.js", "/make.js", "/money.js", "/style.css", "/favicon.ico" }) Assert.Equal(HttpStatusCode.OK, (await c.GetAsync(f)).StatusCode);
        foreach (var p in new[] { "/api/me", "/api/items", "/api/home", "/api/users", "/api/export/items", "/api/docs" }) Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync(p)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostAsJsonAsync("/api/items", new { partNo = "X", name = "X" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync("/api/nothing")).StatusCode);
    }

    [Fact]
    public async Task 登入_登出_打錯太多次會暫停()
    {
        using var c = await Login("BOSS", "boss-pw1");
        Assert.True((await c.GetFromJsonAsync<JsonElement>("/api/me")).GetProperty("admin").GetBoolean());
        Assert.Contains("老闆", _server.Online);
        await c.PostAsJsonAsync("/api/logout", new { });
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/me")).StatusCode);
        for (int i = 0; i < 5; i++) Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostAsJsonAsync("/api/login", new { username = "boss", password = "錯" })).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await c.PostAsJsonAsync("/api/login", new { username = "boss", password = "boss-pw1" })).StatusCode);
    }

    [Fact]
    public async Task 倉管看不到金額_也不能管理帳號()
    {
        var a = NewItem("A");
        var po = Buy(a, 2, 77.77m);
        using var wh = await Login("wh", "wh-pw123");
        using var boss = await Login("boss", "boss-pw1");
        foreach (var p in new[] { "/api/home", "/api/items", $"/api/items/{a}", "/api/pos", $"/api/pos/{po}", "/api/docs", "/api/docs/1" })
        {
            Assert.DoesNotContain("_m\"", await wh.GetStringAsync(p));
            if (p != "/api/docs") Assert.Contains("_m\"", await boss.GetStringAsync(p));
        }
        foreach (var p in new[] { "/api/users", "/api/audit", "/api/reqlines" }) Assert.Equal(HttpStatusCode.Forbidden, (await wh.GetAsync(p)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await wh.PostAsync("/api/import", new ByteArrayContent([1, 2, 3]))).StatusCode);
    }

    [Fact]
    public async Task 成本和售價依權限分開隱藏()
    {
        Db.Write(t =>
        {
            foreach (var (n, sale, prod, acct) in new[] { ("sale", true, false, false), ("prod", false, true, false), ("fin", false, false, true), ("none", false, false, false) })
                Accounts.Save(t, Admin, new UserIn(null, n, n, "pw12345", false, false, false, true, sale, prod, acct));
        });
        long m = NewItem("M"), p = NewItem("P");
        var bom = NewBom(m, "1", true, (p, 2));
        var po = Buy(p, 5, 10);
        var so = NewSo(true, (m, 1, 9999));
        var wo = Db.Write(t => Production.FromOrder(t, Seller, Rows(So(so))[0].L("id"), new MakeIn("W1", 1, null, false)));
        Doc("issue", p, 2, wo: wo); Doc("finish", m, 1, wo: wo);
        var ship = SaleDoc("ship", so, m, 1);
        var quote = Db.Write(t => Sales.SaveQuote(t, Seller, new QuoteIn(null, null, null, null, Cust, null, "", 5, "", "", SL((m, 1, 5)))));
        var ar = Db.Write(t => Finance.SaveDeposit(t, Acct, new DepositIn(null, "ar", so, null, null, "", 100, "")));
        var ap = Db.Write(t => Finance.SaveDeposit(t, Acct, new DepositIn(null, "ap", po, null, null, "", 10, "")));

        string[] open = ["/api/home", "/api/items", $"/api/items/{m}", "/api/sos", $"/api/sos/{so}", $"/api/workorders/{wo}", "/api/workorders", $"/api/boms/{bom}", "/api/boms", $"/api/docs/{ship}", $"/api/pos/{po}", "/api/shortage", "/api/prodset", "/api/customers"];
        string[] sales = ["/api/quotes", $"/api/quotes/{quote}", "/api/bills?side=ar", $"/api/bills/{ar}", "/api/billable?side=ar", $"/api/billable?side=ar&party={Cust}", "/api/balances?side=ar", "/api/payments?side=ar", "/api/export/bills?side=ar"];
        string[] costs = ["/api/bills?side=ap", $"/api/bills/{ap}", "/api/billable?side=ap", $"/api/billable?side=ap&party={Sup}", "/api/balances?side=ap", "/api/payments?side=ap", "/api/export/bills?side=ap"];
        foreach (var (user, price, cost) in new[] { ("sale", true, false), ("prod", false, false), ("none", false, false), ("fin", true, true) })
        {
            using var c = await Login(user, "pw12345");
            foreach (var x in open)
            {
                var s = await c.GetStringAsync(x);
                if (!price) Assert.DoesNotContain("_p\"", s);
                if (!cost) Assert.DoesNotContain("_m\"", s);
            }
            foreach (var x in sales) Assert.True((await c.GetAsync(x)).StatusCode == (price ? HttpStatusCode.OK : HttpStatusCode.Forbidden), user + x);
            foreach (var x in costs) Assert.True((await c.GetAsync(x)).StatusCode == (cost ? HttpStatusCode.OK : HttpStatusCode.Forbidden), user + x);
            Assert.Equal(price && cost ? HttpStatusCode.OK : HttpStatusCode.Forbidden, (await c.GetAsync("/api/profit")).StatusCode);
            if (user == "fin") continue;
            foreach (var x in new[] { "/api/bills", "/api/deposits", "/api/payments", $"/api/bills/{ar}/void", $"/api/workorders/{wo}/costs", "/api/prodset" })
                Assert.True((await c.PostAsJsonAsync(x, new { side = "ar", action = "x" })).StatusCode == HttpStatusCode.Forbidden, user + x);
        }
        using var none = await Login("none", "pw12345");
        foreach (var x in new[] { "/api/customers", "/api/quotes", "/api/sos", $"/api/sos/{so}/action", "/api/boms", $"/api/boms/{bom}/use", $"/api/workorders/{wo}/steps", $"/api/workorders/{wo}/materials", "/api/docs" })
            Assert.True((await none.PostAsJsonAsync(x, new { kind = "ship" })).StatusCode == HttpStatusCode.Forbidden, x);
        Assert.False(File.Exists(Path.Combine(Dir, "error.log")));
    }

    [Fact]
    public async Task 錯誤訊息_與跨站請求()
    {
        using var c = await Login("boss", "boss-pw1");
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
        Db.Write(t => Accounts.Save(t, Admin, new UserIn(null, "buy", "採購", "buy-pw12", false, true, false)));
        Db.Write(t => Accounts.Save(t, Admin, new UserIn(null, "staff2", "一般", "staff-pw", false, false, false)));
        long Count() => Db.Read(t => t.Long("SELECT count(*) FROM users"));
        var before = Count();
        foreach (var (name, pw) in new[] { ("wh", "wh-pw123"), ("buy", "buy-pw12"), ("staff2", "staff-pw") })
        {
            using var c = await Login(name, pw);
            var id = Db.Read(t => t.Long("SELECT id FROM users WHERE username=$1", name));
            Assert.Equal(HttpStatusCode.Forbidden, (await c.PostAsJsonAsync("/api/users", new { username = "new-" + name, display = "新", password = "new-pw12", active = true })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await c.PostAsJsonAsync("/api/users", new { id, username = name, display = name, admin = true, active = true })).StatusCode);
            Assert.Equal(0, Db.Read(t => t.Long("SELECT is_admin FROM users WHERE id=$1", id)));
        }
        Assert.Equal(before, Count());
        using var boss = await Login("boss", "boss-pw1");
        Assert.Equal(HttpStatusCode.OK, (await boss.PostAsJsonAsync("/api/users", new { username = "newbie", display = "新人", password = "new-pw12", stock = true, active = true })).StatusCode);
        Assert.Equal(1, Db.Read(t => t.Long("SELECT is_stock FROM users WHERE username='newbie'")));
    }

    [Fact]
    public async Task 主機視窗只能重設現有管理員的密碼()
    {
        Assert.Throws<Oops>(() => Db.Write(t => { Accounts.ResetAdmin(t, "stranger", "stranger"); return 0; }));
        Assert.Throws<Oops>(() => Db.Write(t => { Accounts.ResetAdmin(t, "wh", "stranger"); return 0; }));
        Assert.Equal(0, Db.Read(t => t.Long("SELECT count(*) FROM users WHERE username='stranger' OR (username='wh' AND is_admin=1)")));
        using (await Login("wh", "wh-pw123")) { } // 密碼沒有被改掉
        Db.Write(t => { Accounts.ResetAdmin(t, "boss", "boss-new"); return 0; });
        using (await Login("boss", "boss-new")) { }
    }

    [Fact]
    public async Task 預設管理員_只在沒有管理員時建立_換密碼後不再提醒()
    {
        Assert.False(Db.Write(Accounts.EnsureAdmin)); // 已經有管理員：不會多開一個預設密碼的帳號
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client().PostAsJsonAsync("/api/login", new { username = "admin", password = "1234" })).StatusCode);
        Db.Write(t => { t.Exec("UPDATE users SET is_admin=0"); return 0; });
        Assert.True(Db.Write(Accounts.EnsureAdmin));
        Assert.False(Db.Write(Accounts.EnsureAdmin));
        using var c = await Login("admin", "1234");
        async Task<JsonElement> Me() => await c.GetFromJsonAsync<JsonElement>("/api/me");
        Assert.True((await Me()).GetProperty("admin").GetBoolean());
        Assert.True((await Me()).GetProperty("defaultPassword").GetBoolean());
        (await c.PostAsJsonAsync("/api/password", new { old = "1234", password = "my-own-1" })).EnsureSuccessStatusCode();
        Assert.False((await Me()).GetProperty("defaultPassword").GetBoolean());
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client().PostAsJsonAsync("/api/login", new { username = "admin", password = "1234" })).StatusCode);
    }

    [Fact]
    public async Task 每個人都能改自己的密碼_但要先打對目前的()
    {
        using var c = await Login("wh", "wh-pw123");
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/password", new { old = "錯", password = "wh-new-1" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/password", new { old = "wh-pw123", password = "短" })).StatusCode);
        (await c.PostAsJsonAsync("/api/password", new { old = "wh-pw123", password = "wh-new-1" })).EnsureSuccessStatusCode();
        using (await Login("wh", "wh-new-1")) { }
    }

    [Theory]
    [InlineData("123", false)] [InlineData("1234", true)] [InlineData("12345678", true)] [InlineData("123456789", false)] [InlineData("", false)] [InlineData(null, false)]
    public void 密碼要4到8碼(string? pw, bool ok)
    {
        void Add() => Db.Write(t => { Accounts.Save(t, Admin, new UserIn(null, "p", "測", pw, false, false, false)); });
        if (ok) Add(); else Assert.Contains("4 到 8 碼", Assert.Throws<Oops>(Add).Message);
        void Reset() => Db.Write(t => { Accounts.ResetAdmin(t, "boss", pw); });
        if (ok) Reset(); else Assert.Throws<Oops>(Reset);
        // 管理員又設回 1234 要提醒；一般帳號不用
        Assert.Equal(pw == "1234" ? 1 : 0, Db.Read(t => t.Long("SELECT count(*) FROM users WHERE pw_default=1")));
    }

    [Fact]
    public async Task 以前設的長密碼仍可登入_新密碼不能和舊的一樣()
    {
        Db.Write(t => { t.Exec("UPDATE users SET pw_hash=$1 WHERE username='wh'", Accounts.Hash("a-long-old-password")); });
        using var c = await Login("wh", "a-long-old-password");
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/password", new { old = "a-long-old-password", password = "a-long-old-password" })).StatusCode);
        (await c.PostAsJsonAsync("/api/password", new { old = "a-long-old-password", password = "5678" })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/password", new { old = "5678", password = "5678" })).StatusCode);
    }

    [Fact]
    public async Task APP會自動找到主機()
    {
        var id = Discovery.HostId(Db);
        Assert.Equal(id, Discovery.HostId(Db));
        int udp;
        using (var s = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0))) udp = ((IPEndPoint)s.Client.LocalEndPoint!).Port;
        using (Discovery.Start(id, _server.Port, loopbackOnly: true, udpPort: udp))
        {
            var h = Assert.Single(await HostFinder.SearchAsync(udp, 400));
            Assert.Equal((id, $"http://127.0.0.1:{_server.Port}"), (h.Id, h.Url));
            Assert.Equal(h, await HostFinder.ProbeAsync(h.Url));
        }
        Assert.Empty(await HostFinder.SearchAsync(udp, 200));
        Assert.Null(await HostFinder.ProbeAsync("http://127.0.0.1:1"));
    }

    [Fact]
    public void APP不會自動連到別台主機()
    {
        HostInfo a = new("a", "A", "http://10.0.0.1:5080"), moved = a with { Url = "http://10.0.0.9:5080" }, b = new("b", "B", "http://10.0.0.2:5080");
        Assert.Equal(a, HostFinder.Pick(null, [a]));
        Assert.Null(HostFinder.Pick(null, [a, b]));
        Assert.Equal(moved, HostFinder.Pick(a, [b, moved]));
        Assert.Null(HostFinder.Pick(a, [b]));
    }

    [Theory]
    [InlineData("192.168.1.10", "http://192.168.1.10:5080")] [InlineData(" http://192.168.1.10:5081/ ", "http://192.168.1.10:5081")] [InlineData("ERP-PC:80", "http://erp-pc:80")]
    [InlineData("", null)] [InlineData("https://192.168.1.10", null)] [InlineData("a b", null)] [InlineData("file:///c:/x", null)]
    public void 主機網址(string text, string? url) => Assert.Equal(url, HostFinder.ParseAddress(text));

    [Fact]
    public async Task 重設密碼或停用會登出()
    {
        using var wh = await Login("wh", "wh-pw123");
        var id = Db.Read(t => t.Long("SELECT id FROM users WHERE username='wh'"));
        Db.Write(t => Accounts.Save(t, Admin, new UserIn(id, "wh", "倉管", null, false, false, true, false)));
        Assert.Equal(HttpStatusCode.Unauthorized, (await wh.GetAsync("/api/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await wh.PostAsJsonAsync("/api/login", new { username = "wh", password = "wh-pw123" })).StatusCode);
    }

    [Theory]
    [InlineData("127.0.0.1", true)] [InlineData("192.168.1.20", true)] [InlineData("10.1.2.3", true)] [InlineData("172.16.0.1", true)] [InlineData("172.31.9.9", true)]
    [InlineData("::ffff:192.168.0.5", true)] [InlineData("fe80::1", true)] [InlineData("::1", true)]
    [InlineData("8.8.8.8", false)] [InlineData("172.32.0.1", false)] [InlineData("192.169.0.1", false)] [InlineData("2001:4860:4860::8888", false)] [InlineData("::ffff:8.8.8.8", false)]
    public void 只接受區域網路(string ip, bool ok) => Assert.Equal(ok, Server.IsLan(IPAddress.Parse(ip)));
}
