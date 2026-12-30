using Erp.Core;
using Erp.Data;
using Microsoft.Data.Sqlite;

namespace Erp.Tests;

/// <summary>每個測試一份全新的暫存資料庫。</summary>
public abstract class Fixture : IDisposable
{
    protected readonly string Dir = Path.Combine(Path.GetTempPath(), "erp-test-" + Guid.NewGuid().ToString("N"));
    protected readonly Db Db;
    protected readonly User Admin, Buyer, Keeper, Staff, Seller, Maker, Acct;
    protected readonly long Sup, Cust;

    protected Fixture()
    {
        Directory.CreateDirectory(Dir);
        Db = new Db(Path.Combine(Dir, "erp.db"));
        Db.Init();
        // 測試不需要真的雜湊密碼（很慢），要登入的測試另外用 Accounts 建帳號
        User Make(string n, bool a, bool b, bool s) => new(Db.Write(t => t.Insert("INSERT INTO users(username,display,pw_hash,is_admin,is_buy,is_stock) VALUES($1,$1,'x',$2,$3,$4)", n, a ? 1 : 0, b ? 1 : 0, s ? 1 : 0)), n, n, a, b, s);
        Admin = Make("admin", true, false, false);
        Buyer = Make("buyer", false, true, false);
        Keeper = Make("keeper", false, false, true);
        Staff = Make("staff", false, false, false);
        Seller = Make("seller", false, false, false) with { Sale = true };
        Maker = Make("maker", false, false, false) with { Prod = true };
        Acct = Make("acct", false, false, false) with { Acct = true };
        Cust = Db.Write(t => Sales.SaveCustomer(t, Seller, new CustomerIn(null, "範例電子", "", "", "", "", "地址", "", "", "")));
        Sup = Db.Write(t => Master.SaveSupplier(t, Admin, new SupplierIn(null, "大同電機", "", "", "", "", "", "", "")));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(Dir, true); } catch (IOException) { }
        GC.SuppressFinalize(this);
    }

    protected long NewItem(string part, decimal safety = 0) => Db.Write(t => Master.SaveItem(t, Admin, new ItemIn(null, part, part + "名稱", "", "個", "", "", "", null, safety)));
    protected long NewOrder(string no) => Db.Write(t => Master.SaveWorkOrder(t, Admin, new WorkOrderIn(null, no, "", "", "", 1, null, false)));

    protected long NewPo(bool order, params (long Item, decimal Qty, decimal Price, long? Req)[] lines) => Db.Write(t =>
    {
        var id = Purchase.SavePo(t, Buyer, new PoIn(null, null, null, null, Sup, null, 5, "", "", lines.Select(l => new PoLineIn(l.Item, l.Qty, l.Price, l.Req, "")).ToList()));
        if (order) Purchase.SetStatus(t, Buyer, id, "order");
        return id;
    });

    protected long Doc(string kind, long item, decimal qty, long? po = null, long? wo = null, bool replace = false, decimal rejected = 0, decimal? book = null, string? key = null) => Db.Write(t =>
    {
        var line = po is null ? (long?)null : t.Long("SELECT id FROM po_lines WHERE po_id=$1 AND item_id=$2", po, item);
        return Stock.Post(t, Keeper, new DocIn(key, kind, null, po, wo, replace, "", "", "測試", [new DocLineIn(item, qty, rejected, line, book, "")]));
    });

    /// <summary>直接進一批貨（開採購單、下單、進貨）。</summary>
    protected long Buy(long item, decimal qty, decimal price) { var po = NewPo(true, (item, qty, price, null)); Doc("receipt", item, qty, po); return po; }

    protected static List<SaleLineIn> SL(params (long Item, decimal Qty, decimal Price)[] l) => l.Select(x => new SaleLineIn(x.Item, "", x.Qty, x.Price, "")).ToList();
    protected long NewSo(bool confirm, params (long Item, decimal Qty, decimal Price)[] lines) => Db.Write(t =>
    {
        var id = Sales.SaveSo(t, Seller, new SoIn(null, null, null, null, Cust, "", null, 5, "", "", "", SL(lines)));
        if (confirm) Sales.SoAction(t, Seller, id, "confirm", null);
        return id;
    });
    protected Row So(long id) => Db.Read(t => Sales.So(t, id));
    protected static List<Row> Rows(Row r, string key = "rows") => (List<Row>)r[key]!;
    protected long SaleDoc(string kind, long so, long item, decimal qty, bool replace = false) => Db.Write(t =>
        Stock.Post(t, Keeper, new DocIn(null, kind, null, null, null, replace, "", "", "測試", [new DocLineIn(item, qty, 0, null, null, "", t.Long("SELECT id FROM so_lines WHERE so_id=$1 AND item_id=$2", so, item))], so)));
    protected long NewBom(long product, string rev, bool current, params (long Item, decimal Qty)[] lines) => Db.Write(t =>
        Bom.Save(t, Maker, new BomIn(null, null, product, rev, current, "", lines.Select(l => new PartLineIn(l.Item, l.Qty, null, "")).ToList())));
    protected long Make(string no, long product, int machines, string? due = null) => Db.Write(t => Master.SaveWorkOrder(t, Maker, new WorkOrderIn(null, no, "", "", "", machines, due, false, product)));
    protected Row Wo(long id) => Db.Read(t => Queries.WorkOrder(t, id));
    protected static void Fails(string text, Action a) => Assert.Contains(text, Assert.Throws<Oops>(a).Message);

    protected Row Item(long id) => Db.Read(t => Queries.Item(t, id));
    protected string PoStatus(long id) => Db.Read(t => Queries.Po(t, id)).S("status");
    protected (decimal, decimal) Stock_(long id) { var r = Item(id); return (r.D("stock_q"), r.D("value_m")); }

    /// <summary>庫存與金額一定要等於異動帳的加總，任何時候都成立。</summary>
    protected void Ledger()
    {
        foreach (var r in Db.Read(t => t.Rows("SELECT i.part_no,i.stock_q,i.value_m,ifnull((SELECT sum(qty_q) FROM moves WHERE item_id=i.id),0) AS s_q,ifnull((SELECT sum(value_m) FROM moves WHERE item_id=i.id),0) AS v_m FROM items i")))
        {
            Assert.Equal(r.D("s_q"), r.D("stock_q"));
            Assert.Equal(r.D("v_m"), r.D("value_m"));
        }
    }
}
