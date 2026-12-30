using Erp.Core;
using Erp.Data;

namespace Erp.Tests;

public class PurchaseTests : Fixture
{
    private long Req(long item, decimal qty, bool approve = true) => Db.Write(t =>
    {
        var id = Purchase.SaveReq(t, Staff, new ReqIn(null, null, null, "", [new ReqLineIn(item, qty, null, "")]));
        if (approve) Purchase.ReviewReq(t, Buyer, id, "approve", null);
        return id;
    });
    private Row Open() => Assert.Single(Db.Read(Purchase.OpenReqLines));

    [Fact]
    public void 請購到進貨的完整流程()
    {
        long a = NewItem("A", safety: 20);
        Assert.Equal(20m, Assert.Single(Db.Read(t => Queries.Short(t))).D("need_q"));
        Req(a, 20, approve: false);
        Assert.Empty(Db.Read(t => Queries.Short(t)));
        Assert.Empty(Db.Read(Purchase.OpenReqLines));
        Db.Write(t => Purchase.ReviewReq(t, Buyer, 1, "approve", null));
        var po = NewPo(false, (a, 20, 12.5m, Open().L("id")));
        Assert.Empty(Db.Read(Purchase.OpenReqLines));
        Assert.Equal((20m, 0m), (Item(a).D("requested_q"), Item(a).D("incoming_q")));
        Db.Write(t => Purchase.SetStatus(t, Buyer, po, "order"));
        Assert.Equal((0m, 20m), (Item(a).D("requested_q"), Item(a).D("incoming_q")));
        Doc("receipt", a, 8, po, rejected: 2);
        Assert.Equal("partial", PoStatus(po));
        Assert.Throws<Oops>(() => Doc("receipt", a, 13, po));
        Doc("receipt", a, 12, po);
        Assert.Equal("done", PoStatus(po));
        Assert.Equal((20m, 250m), Stock_(a));
        Assert.Throws<Oops>(() => Doc("receipt", a, 1, po));
    }

    [Fact]
    public void 同一筆請購不能轉兩次_取消採購單後可以再轉()
    {
        long a = NewItem("A");
        Req(a, 5);
        var line = Open().L("id");
        var po = NewPo(true, (a, 5, 1, line));
        Assert.Throws<Oops>(() => NewPo(false, (a, 5, 1, line)));
        Assert.Throws<Oops>(() => Db.Write(t => Purchase.ReviewReq(t, Buyer, 1, "cancel", null)));
        Db.Write(t => Purchase.SetStatus(t, Buyer, po, "cancel"));
        Assert.Equal(line, Open().L("id"));
        Assert.Throws<Oops>(() => NewPo(false, (a, 2, 1, line), (a, 3, 1, line)));
    }

    [Fact]
    public void 草稿要用最新版本修改_下單後不能改()
    {
        long a = NewItem("A"), po = NewPo(false, (a, 5, 1, null));
        PoIn Edit(int v, decimal q) => new(po, v, null, null, Sup, null, 5, "", "", [new PoLineIn(a, q, 1, null, "")]);
        Db.Write(t => Purchase.SavePo(t, Buyer, Edit(1, 6)));
        Assert.Throws<Oops>(() => Db.Write(t => Purchase.SavePo(t, Buyer, Edit(1, 7))));
        Db.Write(t => Purchase.SetStatus(t, Buyer, po, "order"));
        Assert.Throws<Oops>(() => Db.Write(t => Purchase.SavePo(t, Buyer, Edit(3, 7))));
        Db.Write(t => Purchase.SetStatus(t, Buyer, po, "draft"));
    }

    [Fact]
    public void 退貨補貨會重新等貨_不補貨不會()
    {
        long a = NewItem("A"), po = Buy(a, 10, 100);
        var sr = Doc("supplier_return", a, 3, po, replace: true);
        Assert.Equal("partial", PoStatus(po));
        Assert.Equal(7m, Stock_(a).Item1);
        Doc("receipt", a, 3, po);
        Assert.Throws<Oops>(() => Db.Write(t => Stock.Void(t, Keeper, sr, "x")));
        Doc("supplier_return", a, 4, po);
        Assert.Equal("done", PoStatus(po));
        Assert.Throws<Oops>(() => Doc("supplier_return", a, 7, po));
        Assert.Equal((6m, 600m), Stock_(a));
        Ledger();
    }

    [Fact]
    public void 提前結案後不再算在途_也不能選補貨()
    {
        long a = NewItem("A"), po = NewPo(true, (a, 10, 1, null));
        Doc("receipt", a, 4, po);
        Db.Write(t => Purchase.SetStatus(t, Buyer, po, "close"));
        Assert.Equal(0m, Item(a).D("incoming_q"));
        Assert.Throws<Oops>(() => Doc("supplier_return", a, 1, po, replace: true));
        Doc("supplier_return", a, 1, po);
        Assert.Equal("closed", PoStatus(po));
    }

    [Fact]
    public void 稅額四捨五入到元()
    {
        Assert.Equal((1010m, 51m, 1061m), Purchase.Totals([(3m, 336.5m)], 5));
        Assert.Equal((100m, 0m, 100m), Purchase.Totals([(1m, 100m)], 0));
        long a = NewItem("A"), po = NewPo(false, (a, 3, 336.5m, null));
        Assert.Equal(1010m, Db.Read(t => Queries.Pos(t, null, null))[0].D("sub_m"));
        Assert.Equal(1061m, Db.Read(t => Queries.Po(t, po)).D("total_m"));
    }

    [Fact]
    public void 權限()
    {
        long a = NewItem("A");
        Assert.Equal(403, Assert.Throws<Oops>(() => Db.Write(t => Purchase.SetStatus(t, Keeper, 1, "order"))).Status);
        Assert.Equal(403, Assert.Throws<Oops>(() => Db.Write(t => Stock.Post(t, Buyer, new DocIn(null, "count", null, null, null, false, "", "", "", [new DocLineIn(a, 1, 0, null, null, "")])))).Status);
        Assert.Equal(403, Assert.Throws<Oops>(() => Db.Write(t => Master.SaveItem(t, Staff, new ItemIn(null, "B", "B", "", "", "", "", "", null, 0)))).Status);
        Req(a, 1, approve: false);
        Assert.Equal(403, Assert.Throws<Oops>(() => Db.Write(t => Purchase.ReviewReq(t, Staff, 1, "approve", null))).Status);
        Db.Write(t => Purchase.ReviewReq(t, Staff, 1, "cancel", null));
    }

    [Fact]
    public void 搜尋不分大小寫_特殊符號找得到()
    {
        Db.Write(t => Master.SaveItem(t, Admin, new ItemIn(null, "NFB-100a", "斷路器", "Φ22 100Ω", "", "", "", "", null, 0)));
        foreach (var q in new[] { "nfb", "NFB-100A", "Φ22", "100Ω 斷路" }) Assert.Single(Db.Read(t => Master.Items(t, q, null, false, false, false)));
        Assert.Empty(Db.Read(t => Master.Items(t, "nfb 端子", null, false, false, false)));
        Assert.Throws<Oops>(() => NewItem("nfb-100A"));
    }
}
