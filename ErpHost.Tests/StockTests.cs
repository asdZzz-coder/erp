using Erp.Core;
using Erp.Data;

namespace Erp.Tests;

public class StockTests : Fixture
{
    [Fact]
    public void 移動平均成本()
    {
        var a = NewItem("A");
        Buy(a, 10, 100);
        Buy(a, 10, 200);
        Assert.Equal((20m, 3000m), Stock_(a));
        Doc("issue", a, 5, wo: NewOrder("W1"));
        Assert.Equal((15m, 2250m), Stock_(a));
        Ledger();
    }

    [Fact]
    public void 除不盡的成本出完後金額歸零()
    {
        var a = NewItem("A");
        Buy(a, 3, 33.3333m);
        var w = NewOrder("W1");
        Doc("issue", a, 1, wo: w); Doc("issue", a, 1, wo: w); Doc("issue", a, 1, wo: w);
        Assert.Equal((0m, 0m), Stock_(a));
        Assert.Equal(99.9999m, Db.Read(t => Queries.WorkOrder(t, w)).D("cost_m"));
        Ledger();
    }

    [Fact]
    public void 庫存不足不能出料_而且整張都不會過帳()
    {
        long a = NewItem("A"), b = NewItem("B"), w = NewOrder("W1");
        Buy(a, 5, 10); Buy(b, 1, 10);
        var e = Assert.Throws<Oops>(() => Db.Write(t => Stock.Post(t, Keeper, new DocIn(null, "issue", null, null, w, false, "", "", "", [new DocLineIn(a, 5, 0, null, null, ""), new DocLineIn(b, 2, 0, null, null, "")]))));
        Assert.Contains("庫存不足", e.Message);
        Assert.Equal((5m, 50m), Stock_(a));
        Ledger();
    }

    [Fact]
    public void 同一張單同一個料兩列_合計超過庫存要擋()
    {
        long a = NewItem("A"), w = NewOrder("W1");
        Buy(a, 5, 10);
        Assert.Throws<Oops>(() => Db.Write(t => Stock.Post(t, Keeper, new DocIn(null, "issue", null, null, w, false, "", "", "", [new DocLineIn(a, 3, 0, null, null, ""), new DocLineIn(a, 3, 0, null, null, "")]))));
        Assert.Equal(5m, Stock_(a).Item1);
    }

    [Fact]
    public void 重送同一張表單只會過帳一次()
    {
        long a = NewItem("A"), w = NewOrder("W1");
        Buy(a, 5, 10);
        Assert.Equal(Doc("issue", a, 2, wo: w, key: "k1"), Doc("issue", a, 2, wo: w, key: "k1"));
        Assert.Equal(3m, Stock_(a).Item1);
    }

    [Fact]
    public void 退料依出料成本退回_不能超過出料量()
    {
        long a = NewItem("A"), w = NewOrder("W1");
        Buy(a, 10, 100);
        Doc("issue", a, 4, wo: w);
        Buy(a, 6, 300);
        Assert.Throws<Oops>(() => Doc("return", a, 5, wo: w));
        Doc("return", a, 4, wo: w);
        Assert.Equal((16m, 2800m), Stock_(a));
        Assert.Equal(0m, Db.Read(t => Queries.WorkOrder(t, w)).D("cost_m"));
        Ledger();
    }

    [Fact]
    public void 作廢出料會沖回_有退料時要先作廢退料()
    {
        long a = NewItem("A"), w = NewOrder("W1");
        Buy(a, 10, 100);
        long issue = Doc("issue", a, 4, wo: w), back = Doc("return", a, 1, wo: w);
        Assert.Throws<Oops>(() => Db.Write(t => Stock.Void(t, Keeper, issue, "寫錯")));
        Db.Write(t => Stock.Void(t, Keeper, back, "寫錯"));
        Db.Write(t => Stock.Void(t, Keeper, issue, "寫錯"));
        Assert.Equal((10m, 1000m), Stock_(a));
        Assert.Throws<Oops>(() => Db.Write(t => Stock.Void(t, Keeper, issue, "再一次")));
        Ledger();
    }

    [Fact]
    public void 作廢進貨_料已經用掉時不行()
    {
        long a = NewItem("A"), w = NewOrder("W1"), po = NewPo(true, (a, 10, 100, null));
        var gr = Doc("receipt", a, 10, po);
        var issue = Doc("issue", a, 1, wo: w);
        Assert.Throws<Oops>(() => Db.Write(t => Stock.Void(t, Keeper, gr, "x")));
        Assert.Equal("done", PoStatus(po));
        Db.Write(t => Stock.Void(t, Keeper, issue, "x"));
        Db.Write(t => Stock.Void(t, Keeper, gr, "x"));
        Assert.Equal((0m, 0m), Stock_(a));
        Assert.Equal("ordered", PoStatus(po));
        Ledger();
    }

    [Fact]
    public void 盤點調整庫存_帳上數量變了要擋()
    {
        var a = NewItem("A");
        Buy(a, 10, 100);
        Assert.Throws<Oops>(() => Doc("count", a, 8, book: 9));
        Doc("count", a, 8, book: 10);
        Assert.Equal((8m, 800m), Stock_(a));
        Doc("count", a, 12, book: 8);
        Assert.Equal((12m, 1200m), Stock_(a));
        Doc("count", a, 0, book: 12);
        Assert.Equal((0m, 0m), Stock_(a));
        Ledger();
    }

    [Fact]
    public void 異動帳不能被修改或刪除()
    {
        Buy(NewItem("A"), 1, 1);
        Assert.ThrowsAny<Exception>(() => Db.Write(t => t.Exec("UPDATE moves SET qty_q=0")));
        Assert.ThrowsAny<Exception>(() => Db.Write(t => t.Exec("DELETE FROM moves")));
    }

    [Fact]
    public void 已結案的工令不能出料_沒有工令要寫用途()
    {
        long a = NewItem("A"), w = NewOrder("W1");
        Buy(a, 5, 10);
        Db.Write(t => Master.SaveWorkOrder(t, Admin, new WorkOrderIn(w, "W1", "", "", "", 1, null, true)));
        Assert.Throws<Oops>(() => Doc("issue", a, 1, wo: w));
        Assert.Throws<Oops>(() => Db.Write(t => Stock.Post(t, Keeper, new DocIn(null, "issue", null, null, null, false, "", "", "", [new DocLineIn(a, 1, 0, null, null, "")]))));
    }

    [Fact]
    public void 隨機操作後帳仍然一致()
    {
        var rnd = new Random(20261230);
        var items = Enumerable.Range(1, 4).Select(i => NewItem("P" + i)).ToArray();
        long w = NewOrder("W1");
        var docs = new List<long>();
        int refused = 0;
        for (int i = 0; i < 250; i++)
        {
            var a = items[rnd.Next(4)];
            var q = rnd.Next(1, 9000) / 1000m;
            try
            {
                switch (rnd.Next(5))
                {
                    case 0: docs.Add(Doc("receipt", a, q, NewPo(true, (a, q, rnd.Next(1, 99999) / 10000m, null)))); break;
                    case 1: docs.Add(Doc("issue", a, q, wo: w)); break;
                    case 2: docs.Add(Doc("return", a, q, wo: w)); break;
                    case 3: docs.Add(Doc("count", a, q)); break;
                    case 4: if (docs.Count > 0) { var d = docs[rnd.Next(docs.Count)]; Db.Write(t => Stock.Void(t, Keeper, d, "x")); } break;
                }
            }
            catch (Oops) { refused++; }
        }
        Assert.InRange(refused, 1, 200);
        Ledger();
    }

    [Fact]
    public async Task 同時搶同一批料_不會出超過庫存()
    {
        long a = NewItem("A"), w = NewOrder("W1");
        Buy(a, 10, 10);
        var ok = (await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => { try { Doc("issue", a, 1, wo: w); return true; } catch (Oops) { return false; } })))).Count(x => x);
        Assert.Equal(10, ok);
        Assert.Equal((0m, 0m), Stock_(a));
        Ledger();
    }
}
