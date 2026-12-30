using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using Erp.Core;
using Erp.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Erp.Web;

public record LoginIn(string? Username, string? Password);
public record PasswordIn(string? Old, string? Password);
public record ActionIn(string? Action, string? Reason);
public record ProdSetIn(string? Steps, decimal? Rate);
public record CompanyIn(string? Name, string? TaxId, string? Phone, string? Address);

/// <summary>
/// 給公司內其他電腦用 APP 或瀏覽器連線的伺服器。只接受區域網路與本機的連線。
/// 每個請求都在伺服器端檢查登入與權限，畫面上藏起來的按鈕不算數。
/// </summary>
public sealed class Server(Db db, string logFile) : IAsyncDisposable
{
    private const string Cookie = "erp_session";
    private const int MaxBody = 20 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly LoginThrottle _throttle = new();
    private readonly ConcurrentDictionary<long, (string Name, DateTime At)> _active = new();
    private WebApplication? _app;

    public int Port { get; private set; }

    /// <summary>最近 5 分鐘有動作的使用者。</summary>
    public IReadOnlyList<string> Online => _active.Values.Where(x => x.At > DateTime.Now.AddMinutes(-5)).Select(x => x.Name).OrderBy(n => n).ToList();

    /// <summary>一次請求：登入的人、網址裡的 id、查詢參數。</summary>
    private sealed record Req(User User, HttpContext Http)
    {
        public long Id => long.TryParse(Http.Request.RouteValues["id"]?.ToString(), out var n) ? n : throw new Oops("網址不對。", 404);
        public string? this[string k] => Http.Request.Query[k].FirstOrDefault();
        public bool Flag(string k) => this[k] == "1";
    }

    private sealed record FileOut(string Name, byte[] Data);

    public async Task StartAsync(int port, bool loopbackOnly = false)
    {
        var b = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        b.Logging.ClearProviders();
        b.WebHost.ConfigureKestrel(k =>
        {
            k.Limits.MaxRequestBodySize = MaxBody;
            k.AddServerHeader = false;
            if (loopbackOnly) k.Listen(IPAddress.Loopback, port); else k.ListenAnyIP(port);
        });
        var app = b.Build();
        app.Use(Guard);
        Files(app);
        Routes(app);
        await app.StartAsync();
        _app = app;
        Port = new Uri(app.Urls.First().Replace("[::]", "localhost").Replace("0.0.0.0", "localhost")).Port;
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not { } app) return;
        _app = null;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await app.StopAsync(cts.Token); } catch (OperationCanceledException) { }
        await app.DisposeAsync();
    }

    // ---------- 共用 ----------

    /// <summary>區域網路位址：本機、10.x、172.16–31.x、192.168.x、169.254.x，以及 IPv6 的對應範圍。</summary>
    public static bool IsLan(IPAddress? ip)
    {
        if (ip is null) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily == AddressFamily.InterNetworkV6) return ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal;
        var x = ip.GetAddressBytes();
        return x[0] == 10 || (x[0] == 172 && x[1] is >= 16 and <= 31) || (x[0] == 192 && x[1] == 168) || (x[0] == 169 && x[1] == 254);
    }

    private static Task Guard(HttpContext c, RequestDelegate next)
    {
        if (!IsLan(c.Connection.RemoteIpAddress)) { c.Response.StatusCode = 403; return Task.CompletedTask; }
        var h = c.Response.Headers;
        h["Content-Security-Policy"] = "default-src 'self'; img-src 'self' data:; style-src 'self' 'unsafe-inline'; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";
        h["X-Content-Type-Options"] = "nosniff";
        h["Referrer-Policy"] = "same-origin";
        h.CacheControl = c.Request.Path.StartsWithSegments("/api") ? "no-store" : "no-cache";
        return next(c);
    }

    private static void Files(WebApplication app)
    {
        void Map(string url, string res, string type)
        {
            using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("www/" + res) ?? throw new InvalidOperationException("缺少 " + res);
            var ms = new MemoryStream();
            s.CopyTo(ms);
            var data = ms.ToArray();
            app.MapGet(url, (RequestDelegate)(c => { c.Response.ContentType = type; return c.Response.Body.WriteAsync(data).AsTask(); }));
        }
        Map("/", "index.html", "text/html; charset=utf-8");
        Map("/app.js", "app.js", "text/javascript; charset=utf-8");
        foreach (var js in new[] { "pages.js", "sales.js", "make.js", "money.js" }) Map("/" + js, js, "text/javascript; charset=utf-8");
        Map("/style.css", "style.css", "text/css; charset=utf-8");
        Map("/favicon.ico", "favicon.ico", "image/x-icon");
    }

    /// <summary>送出前依權限拿掉金額欄位：_m 結尾的是成本、_p 結尾的是售價。</summary>
    internal static object? Hide(object? o, bool cost, bool price)
    {
        if (cost && price) return o;
        return o switch
        {
            Row r => Strip(r),
            IEnumerable<Row> l => l.Select(Strip).ToList(),
            _ => o,
        };
        Row Strip(Row r)
        {
            var n = new Row();
            foreach (var (k, v) in r) if ((cost || !k.EndsWith("_m")) && (price || !k.EndsWith("_p"))) n[k] = Hide(v, cost, price);
            return n;
        }
    }

    private async Task Handle(HttpContext c, Func<HttpContext, Task<object?>> f)
    {
        object? result;
        int status = 200;
        try
        {
            // 別的網站的網頁不能帶這個標頭送過來（再加上 SameSite cookie，擋掉跨站冒用）
            if (c.Request.Method != "GET" && c.Request.Headers["X-Erp"] != "1") throw new Oops("請求不對。", 400);
            result = await f(c);
        }
        catch (Oops e) { (status, result) = (e.Status, new { error = e.Message }); }
        catch (SqliteException e) when (e.SqliteErrorCode is 5 or 6) { (status, result) = (503, new { error = "系統忙碌中，請再按一次。" }); }
        catch (SqliteException e) when (e.SqliteExtendedErrorCode == 787) { (status, result) = (409, new { error = "選的資料已經不存在，請重新整理後再試。" }); }
        catch (Microsoft.AspNetCore.Http.BadHttpRequestException e) { (status, result) = (e.StatusCode, new { error = e.StatusCode == 413 ? "檔案太大（最多 20 MB）。" : "請求不對。" }); }
        catch (Exception e) when (e is JsonException or InvalidOperationException { Source: "Microsoft.AspNetCore.Http.Extensions" }) { (status, result) = (400, new { error = "內容格式不對，請檢查數字與日期。" }); }
        catch (Exception e) when (!c.RequestAborted.IsCancellationRequested)
        {
            Log($"{c.Request.Method} {c.Request.Path}: {e}");
            (status, result) = (500, new { error = "主機發生錯誤，沒有存檔。詳細內容記在主機的 error.log。" });
        }
        c.Response.StatusCode = status;
        if (result is FileOut file)
        {
            c.Response.ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
            c.Response.Headers.ContentDisposition = $"attachment; filename*=UTF-8''{Uri.EscapeDataString(file.Name)}";
            await c.Response.Body.WriteAsync(file.Data);
            return;
        }
        await c.Response.WriteAsJsonAsync(result ?? new { ok = true }, Json);
    }

    private void Log(string text)
    {
        try { lock (_throttle) File.AppendAllText(logFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}\n\n"); } catch (IOException) { }
    }

    private User Need(HttpContext c)
    {
        var u = db.Read(t => Accounts.FromToken(t, c.Request.Cookies[Cookie])) ?? throw new Oops("請先登入。", 401);
        _active[u.Id] = (u.Display, DateTime.Now);
        return u;
    }

    private void Routes(WebApplication app)
    {
        void Map(string method, string path, Func<HttpContext, Task<object?>> f) => app.MapMethods("/api" + path, [method], (RequestDelegate)(c => Handle(c, f)));

        void Get(string path, Func<Tx, Req, object?> f) => Map("GET", path, c =>
        {
            var u = Need(c);
            var r = db.Read(t => f(t, new Req(u, c)));
            return Task.FromResult(Hide(r, u.CanSeeCost, u.CanSeePrice));
        });

        void Post<T>(string path, Func<Tx, Req, T, object?> f) => Map("POST", path, async c =>
        {
            var u = Need(c);
            var body = await Body<T>(c);
            return db.Write(t => f(t, new Req(u, c), body));
        });

        static object Id(long id) => new { id };

        // 使用者的 APP 用來確認這個網址真的是 ERP 主機，不用登入
        Map("GET", "/hello", _ => Task.FromResult<object?>(new { id = Discovery.HostId(db), name = Environment.MachineName }));

        // ----- 登入 -----
        Map("POST", "/login", async c =>
        {
            var x = await Body<LoginIn>(c);
            var key = $"{c.Connection.RemoteIpAddress}|{x.Username?.Trim()}";
            _throttle.Check(key);
            var r = Accounts.Login(db, x.Username, x.Password);
            _throttle.Result(key, r is not null);
            if (r is null) throw new Oops("帳號或密碼不對。", 401);
            c.Response.Cookies.Append(Cookie, r.Value.Token, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/" });
            return null;
        });
        Map("POST", "/logout", c =>
        {
            db.Write(t => Accounts.Logout(t, c.Request.Cookies[Cookie]));
            c.Response.Cookies.Delete(Cookie);
            return Task.FromResult<object?>(null);
        });
        Map("POST", "/password", async c =>
        {
            var u = Need(c);
            var x = await Body<PasswordIn>(c);
            Accounts.ChangePassword(db, u, x.Old, x.Password, c.Request.Cookies[Cookie]);
            return null;
        });
        Get("/me", (t, r) => new
        {
            id = r.User.Id, username = r.User.Username, display = r.User.Display, admin = r.User.Admin,
            buy = r.User.CanBuy, stock = r.User.CanStock, master = r.User.CanEditMaster, cost = r.User.CanSeeCost,
            sale = r.User.CanSell, prod = r.User.CanMake, acct = r.User.CanAccount, price = r.User.CanSeePrice, profit = r.User.CanSeeProfit, steps = t.Setting("wo_steps") ?? Production.DefaultSteps,
            today = Tx.Today, company = Company(t), defaultPassword = t.Long("SELECT pw_default FROM users WHERE id=$1", r.User.Id) == 1,
        });

        // ----- 查詢 -----
        Get("/home", (t, _) => Queries.Home(t));
        Get("/items", (t, r) => Master.Items(t, r["q"], r["cat"], r.Flag("low"), r.Flag("inactive"), r.Flag("instock")));
        Get("/items/{id}", (t, r) => Queries.Item(t, r.Id));
        Get("/lookups", (t, _) => new
        {
            categories = t.Rows("SELECT DISTINCT category AS v FROM items WHERE category<>'' ORDER BY v").Select(x => x.S("v")),
            units = t.Rows("SELECT DISTINCT unit AS v FROM items WHERE unit<>'' ORDER BY v").Select(x => x.S("v")),
            locations = t.Rows("SELECT DISTINCT location AS v FROM items WHERE location<>'' ORDER BY v").Select(x => x.S("v")),
        });
        Get("/short", (t, _) => Queries.Short(t));
        Get("/suppliers", (t, r) => Queries.Suppliers(t, r["q"], r.Flag("inactive")));
        Get("/workorders", (t, r) => Queries.WorkOrders(t, r["q"], r.Flag("closed")));
        Get("/workorders/{id}", (t, r) => Queries.WorkOrder(t, r.Id));
        Get("/reqs", (t, r) => Queries.Reqs(t, r["status"], r["q"]));
        Get("/reqs/{id}", (t, r) => Queries.Req(t, r.Id));
        Get("/reqlines", (t, r) => { r.User.Need(r.User.CanBuy, "採購"); return Purchase.OpenReqLines(t); });
        Get("/pos", (t, r) => Queries.Pos(t, r["status"], r["q"]));
        Get("/pos/{id}", (t, r) => Queries.Po(t, r.Id));
        Get("/docs", (t, r) => Queries.Docs(t, r["kind"], r["q"], r["from"], r["to"]));
        Get("/docs/{id}", (t, r) => Queries.Doc(t, r.Id));

        // ----- 銷售 -----
        Get("/customers", (t, r) => Sales.Customers(t, r["q"], r.Flag("inactive")));
        Post<CustomerIn>("/customers", (t, r, x) => Id(Sales.SaveCustomer(t, r.User, x)));
        Get("/quotes", (t, r) => { r.User.Need(r.User.CanSeePrice, "業務"); return Sales.Quotes(t, r["status"], r["q"]); });
        Get("/quotes/{id}", (t, r) => { r.User.Need(r.User.CanSeePrice, "業務"); return Sales.Quote(t, r.Id); });
        Post<QuoteIn>("/quotes", (t, r, x) => Id(Sales.SaveQuote(t, r.User, x)));
        Post<ActionIn>("/quotes/{id}/action", (t, r, x) => new { so = Sales.QuoteAction(t, r.User, r.Id, x.Action ?? "", x.Reason) });
        Get("/sos", (t, r) => Sales.Sos(t, r["status"], r["q"]));
        Get("/sos/{id}", (t, r) => Sales.So(t, r.Id));
        Post<SoIn>("/sos", (t, r, x) => Id(Sales.SaveSo(t, r.User, x)));
        Post<ActionIn>("/sos/{id}/action", (t, r, x) => { Sales.SoAction(t, r.User, r.Id, x.Action ?? "", x.Reason); return null; });
        Post<MakeIn>("/solines/{id}/make", (t, r, x) => Id(Production.FromOrder(t, r.User, r.Id, x)));

        // ----- BOM 與生產 -----
        Get("/boms", (t, r) => Bom.List(t, r["q"], r.Flag("old")));
        Get("/boms/{id}", (t, r) => Bom.Get(t, r.Id));
        Post<BomIn>("/boms", (t, r, x) => Id(Bom.Save(t, r.User, x)));
        Post<ActionIn>("/boms/{id}/use", (t, r, _) => { Bom.Use(t, r.User, r.Id); return null; });
        Post<PartsIn>("/items/match", (t, r, x) => Hide(Bom.Match(t, x.Parts), r.User.CanSeeCost, r.User.CanSeePrice));
        Get("/shortage", (t, _) => Bom.Shortage(t));
        Post<MaterialsIn>("/workorders/{id}/materials", (t, r, x) => { Bom.SaveMaterials(t, r.User, r.Id, x.Lines); return null; });
        Post<LoadBomIn>("/workorders/{id}/loadbom", (t, r, x) => { Bom.Load(t, r.User, r.Id, x); return null; });
        Post<StepsIn>("/workorders/{id}/steps", (t, r, x) => { Production.SaveSteps(t, r.User, r.Id, x.Lines); return null; });
        Post<ActionIn>("/steps/{id}/action", (t, r, x) => { Production.SetStep(t, r.User, r.Id, x.Action ?? ""); return null; });
        Post<LaborIn>("/workorders/{id}/labor", (t, r, x) => Id(Production.AddLabor(t, r.User, r.Id, x)));
        Post<ActionIn>("/labor/{id}/void", (t, r, _) => { Production.VoidLabor(t, r.User, r.Id); return null; });
        Post<WoCostIn>("/workorders/{id}/costs", (t, r, x) => Id(Production.AddCost(t, r.User, r.Id, x)));
        Post<ActionIn>("/wocosts/{id}/void", (t, r, _) => { Production.VoidCost(t, r.User, r.Id); return null; });
        Get("/profit", (t, r) => { r.User.Need(r.User.CanSeeProfit, "會計"); return Production.Profit(t, r["q"], r["state"]); });
        Get("/prodset", (t, r) => new Row { ["steps"] = t.Setting("wo_steps") ?? Production.DefaultSteps, ["rate_m"] = Production.Rate(t) });
        Post<ProdSetIn>("/prodset", (t, r, x) =>
        {
            r.User.Need(r.User.Admin, "修改生產設定");
            if (x.Rate is < 0 or > 100000) throw new Oops("每小時人工成本不對。");
            t.Setting("wo_steps", Check.Text(x.Steps, 500));
            t.Setting("labor_rate", x.Rate is { } rate ? Num.Round(rate).ToString(System.Globalization.CultureInfo.InvariantCulture) : "");
            t.Log(r.User, "修改生產設定", $"人工 {x.Rate} / 小時");
            return null;
        });

        // ----- 應收應付（side 是 ar 或 ap）-----
        static string Side(Req r) { var s = r["side"] ?? ""; Finance.CanView(r.User, s); return s; }
        Get("/bills", (t, r) => Finance.Bills(t, Side(r), r["q"], r["status"], long.TryParse(r["party"], out var p) ? p : null));
        Get("/bills/{id}", (t, r) => Finance.Bill(t, r.User, r.Id));
        Get("/billable", (t, r) => long.TryParse(r["party"], out var p) ? Finance.Open(t, Side(r), p) : Finance.OpenParties(t, Side(r)));
        Get("/balances", (t, r) => Finance.Balances(t, Side(r)));
        Get("/payments", (t, r) => Finance.Payments(t, Side(r), r["q"]));
        Post<BillIn>("/bills", (t, r, x) => Id(Finance.SaveBill(t, r.User, x)));
        Post<BillIn>("/bills/{id}", (t, r, x) => { Finance.EditBill(t, r.User, r.Id, x); return null; });
        Post<DepositIn>("/deposits", (t, r, x) => Id(Finance.SaveDeposit(t, r.User, x)));
        Post<ActionIn>("/bills/{id}/void", (t, r, x) => { Finance.VoidBill(t, r.User, r.Id, x.Reason); return null; });
        Post<PayIn>("/payments", (t, r, x) => Id(Finance.SavePayment(t, r.User, x)));
        Post<ActionIn>("/payments/{id}/void", (t, r, x) => { Finance.VoidPayment(t, r.User, r.Id, x.Reason); return null; });
        Get("/export/bills", (t, r) => { var s = Side(r); return new FileOut($"{(s == "ar" ? "應收" : "應付")}帳款-{Tx.Today}.xlsx", Excel.Bills(t, s, r["from"], r["to"])); });

        // ----- 存檔 -----
        Post<ItemIn>("/items", (t, r, x) => Id(Master.SaveItem(t, r.User, x)));
        Post<SupplierIn>("/suppliers", (t, r, x) => Id(Master.SaveSupplier(t, r.User, x)));
        Post<WorkOrderIn>("/workorders", (t, r, x) => Id(Master.SaveWorkOrder(t, r.User, x)));
        Post<ReqIn>("/reqs", (t, r, x) => Id(Purchase.SaveReq(t, r.User, x)));
        Post<ActionIn>("/reqs/{id}/action", (t, r, x) => { Purchase.ReviewReq(t, r.User, r.Id, x.Action ?? "", x.Reason); return null; });
        Post<PoIn>("/pos", (t, r, x) => Id(Purchase.SavePo(t, r.User, x)));
        Post<ActionIn>("/pos/{id}/action", (t, r, x) => { Purchase.SetStatus(t, r.User, r.Id, x.Action ?? ""); return null; });
        Post<DocIn>("/docs", (t, r, x) => Id(Stock.Post(t, r.User, x)));
        Post<ActionIn>("/docs/{id}/void", (t, r, x) => { Stock.Void(t, r.User, r.Id, x.Reason); return null; });

        // ----- 管理 -----
        Get("/users", (t, r) => { r.User.Need(r.User.Admin, "管理帳號"); return t.Rows("SELECT id,username,display,is_admin,is_buy,is_stock,is_sale,is_prod,is_acct,active FROM users ORDER BY active DESC,username"); });
        Post<UserIn>("/users", (t, r, x) => Id(Accounts.Save(t, r.User, x)));
        Get("/audit", (t, r) => { r.User.Need(r.User.Admin, "查看操作紀錄"); return Queries.Audit(t, r["q"]); });
        Post<CompanyIn>("/company", (t, r, x) =>
        {
            r.User.Need(r.User.Admin, "修改公司資料");
            t.Setting("company_name", Check.Text(x.Name, 100));
            t.Setting("company_tax", Check.Text(x.TaxId, 20));
            t.Setting("company_phone", Check.Text(x.Phone, 50));
            t.Setting("company_address", Check.Text(x.Address));
            t.Log(r.User, "修改公司資料", x.Name ?? "");
            return null;
        });
        Map("POST", "/import", async c =>
        {
            var u = Need(c);
            u.Need(u.Admin, "匯入");
            var ms = new MemoryStream();
            await c.Request.Body.CopyToAsync(ms);
            if (ms.Length == 0) throw new Oops("請選檔案。");
            var data = ms.ToArray();
            return c.Request.Query["commit"] == "1" ? db.Write(t => Excel.Import(t, u, data)) : db.DryRun(t => Excel.Import(t, u, data));
        });

        // ----- 匯出 -----
        Get("/export/template", (_, _) => new FileOut("ERP物料匯入範本.xlsx", Excel.Template()));
        Get("/export/items", (t, r) => new FileOut($"庫存-{Tx.Today}.xlsx", Excel.Items(t, r.User.CanSeeCost)));
        Get("/export/moves", (t, r) => new FileOut($"庫存異動-{Tx.Today}.xlsx", Excel.Moves(t, r["from"], r["to"], r.User.CanSeeCost)));

        app.MapFallback("/api/{**rest}", (RequestDelegate)(c => Handle(c, _ => throw new Oops("找不到這個功能。", 404))));
    }

    private static object Company(Tx t) => new
    {
        name = t.Setting("company_name") ?? "", taxId = t.Setting("company_tax") ?? "", phone = t.Setting("company_phone") ?? "", address = t.Setting("company_address") ?? "",
    };

    private static async Task<T> Body<T>(HttpContext c) =>
        await c.Request.ReadFromJsonAsync<T>(Json) ?? throw new Oops("沒有收到內容。");
}
