using Erp.Core;
using Erp.Data;

namespace Erp.Tests;

public class SalesTests : Fixture
{
    [Fact]
    public void 報價成交_建立訂單_出貨到完成()
    {
        var a = NewItem("A");
        Buy(a, 10, 100);
        var q = Db.Write(t => Sales.SaveQuote(t, Seller, new QuoteIn(null, null, "k1", null, Cust, null, "王", 5, "月結", "", SL((a, 3, 250.5m)))));
        Assert.Equal(q, Db.Write(t => Sales.SaveQuote(t, Seller, new QuoteIn(null, null, "k1", null, Cust, null, "王", 5, "月結", "", SL((a, 3, 250.5m)))))); // 重送
        var quote = Db.Read(t => Sales.Quote(t, q));
        Assert.Equal((752m, 38m, 790m), (quote.D("sub_p"), quote.D("tax_p"), quote.D("total_p")));
        Assert.Equal(752m, Assert.Single(Db.Read(t => Sales.Quotes(t, null, "範例"))).D("sub_p"));
        var so = Db.Write(t => Sales.QuoteAction(t, Seller, q, "won", null))!.Value;
        Assert.Equal(so, Db.Read(t => Sales.Quote(t, q)).L("so_id"));
        Fails("狀態", () => Db.Write(t => Sales.QuoteAction(t, Seller, q, "won", null)));
        Assert.Equal(("draft", "地址"), (So(so).S("status"), So(so).S("ship_to")));
        Fails("不能出貨", () => SaleDoc("ship", so, a, 1));
        Db.Write(t => Sales.SoAction(t, Seller, so, "confirm", null));
        SaleDoc("ship", so, a, 1);
        Assert.Equal("partial", So(so).S("status"));
        Fails("只剩 2", () => SaleDoc("ship", so, a, 3));
        SaleDoc("ship", so, a, 2);
        Assert.Equal("done", So(so).S("status"));
        Assert.Equal((7m, 700m), Stock_(a));
        Ledger();
    }

    [Fact]
    public void 客戶退回_補貨與不補貨_作廢都能還原()
    {
        var a = NewItem("A");
        Buy(a, 10, 100);
        var so = NewSo(true, (a, 5, 300));
        var ship = SaleDoc("ship", so, a, 5);
        Buy(a, 5, 160); // 平均變 130，退回仍要用出貨時的 100
        var back = SaleDoc("sale_return", so, a, 2, replace: true);
        Assert.Equal((12m, 1500m), Stock_(a));
        Assert.Equal("partial", So(so).S("status"));
        Assert.Equal(3m, Rows(So(so))[0].D("shipped_q"));
        Fails("之後有客戶退回", () => Db.Write(t => Stock.Void(t, Keeper, ship, "x")));
        SaleDoc("ship", so, a, 2);
        Fails("已經補出貨", () => Db.Write(t => Stock.Void(t, Keeper, back, "x")));
        SaleDoc("sale_return", so, a, 4);
        Assert.Equal("done", So(so).S("status"));
        Fails("只剩 1", () => SaleDoc("sale_return", so, a, 2));
        Ledger();
    }

    [Fact]
    public void 訂單的取消_退回草稿_提前結案()
    {
        var a = NewItem("A");
        Buy(a, 10, 100);
        var so = NewSo(true, (a, 5, 300));
        var ship = SaleDoc("ship", so, a, 1);
        Fails("狀態", () => Db.Write(t => Sales.SoAction(t, Seller, so, "cancel", null)));
        Db.Write(t => Stock.Void(t, Keeper, ship, "打錯"));
        Assert.Equal("ordered", So(so).S("status"));
        Fails("作廢過", () => Db.Write(t => Sales.SoAction(t, Seller, so, "draft", null)));
        Db.Write(t => Sales.SoAction(t, Seller, so, "cancel", null));

        var b = NewSo(true, (a, 5, 300));
        Db.Write(t => Sales.SoAction(t, Seller, b, "due", "2030-01-02"));
        Db.Write(t => Sales.SoAction(t, Seller, b, "draft", null));
        var v = (int)So(b).L("version");
        Db.Write(t => Sales.SaveSo(t, Seller, new SoIn(b, v, null, null, Cust, "PO-9", null, 0, "", "", "", SL((a, 2, 10)))));
        Fails("別人改過", () => Db.Write(t => Sales.SaveSo(t, Seller, new SoIn(b, v, null, null, Cust, "", null, 0, "", "", "", SL((a, 2, 10))))));
        Db.Write(t => Sales.SoAction(t, Seller, b, "confirm", null));
        SaleDoc("ship", b, a, 1);
        Db.Write(t => Sales.SoAction(t, Seller, b, "close", null));
        Fails("不能出貨", () => SaleDoc("ship", b, a, 1));
        SaleDoc("sale_return", b, a, 1);
        Assert.Equal("closed", So(b).S("status"));
        Assert.Throws<Oops>(() => Db.Write(t => Sales.SaveSo(t, Keeper, new SoIn(null, null, null, null, Cust, "", null, 5, "", "", "", SL((a, 1, 1))))));
        Ledger();
    }

    [Fact]
    public void 採購單有作廢的進貨單時不能退回草稿()
    {
        var a = NewItem("A");
        var po = NewPo(true, (a, 5, 10, null));
        var d = Doc("receipt", a, 5, po);
        Db.Write(t => Stock.Void(t, Keeper, d, "x"));
        Fails("作廢過", () => Db.Write(t => Purchase.SetStatus(t, Buyer, po, "draft")));
        Db.Write(t => Purchase.SetStatus(t, Buyer, po, "cancel"));
    }

    [Fact]
    public void 沒有看售價權限的人存物料_售價不會被洗掉()
    {
        var a = NewItem("A");
        ItemIn X(decimal? p) => new(a, "A", "A", "", "個", "", "", "", null, 0, true, p, 7);
        Db.Write(t => Master.SaveItem(t, Admin, X(99)));
        Db.Write(t => Master.SaveItem(t, Keeper, X(0)));
        Assert.Equal((99m, 7L), (Item(a).D("price_p"), Item(a).L("lead_days")));
    }
}
