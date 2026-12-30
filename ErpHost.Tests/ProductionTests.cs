using Erp.Core;
using Erp.Data;

namespace Erp.Tests;

public class ProductionTests : Fixture
{
    private Row Need(long item) => Assert.Single(Db.Read(Bom.Shortage), r => r.L("id") == item);
    private decimal NeedQty(long item) => Db.Read(Bom.Shortage).SingleOrDefault(r => r.L("id") == item)?.D("need_q") ?? 0;
    private long Service(string part) => Db.Write(t => Master.SaveItem(t, Admin, new ItemIn(null, part, part, "", "式", "", "", "", null, 0, NoStock: true)));

    [Fact]
    public void BOM_版本_循環_重複都會檢查()
    {
        long m = NewItem("M"), s = NewItem("S"), p = NewItem("P");
        var v1 = NewBom(m, "1", false, (s, 2), (p, 1));
        Assert.Equal(1, Db.Read(t => Bom.Get(t, v1)).L("is_current")); // 第一份自動使用中
        Fails("已經有版本", () => NewBom(m, "1", false, (p, 1)));
        NewBom(s, "1", true, (p, 3));
        Fails("用到自己", () => NewBom(p, "1", true, (m, 1)));
        Fails("用到自己", () => NewBom(m, "9", true, (m, 1)));
        Fails("重複", () => NewBom(m, "9", true, (p, 1), (p, 2)));
        var v2 = NewBom(m, "2", true, (p, 1));
        Assert.Equal(v2, Db.Read(t => Bom.Current(t, m)));
        Db.Write(t => Bom.Use(t, Maker, v1));
        Assert.Equal(v1, Db.Read(t => Bom.Current(t, m)));
        var tree = Rows(Db.Read(t => Bom.Get(t, v1)), "tree");
        Assert.Equal(["S", "P", "P"], tree.Select(r => r.S("part_no")));
        Assert.Equal(6m, tree[1].D("qty_q"));
        Assert.Throws<Oops>(() => Db.Write(t => Bom.Use(t, Keeper, v2)));
        // 不是使用中的版本也不能藏循環：切過去時會再檢查
        var p1 = NewBom(p, "1", true, (NewItem("Z"), 1));
        Fails("用到自己", () => NewBom(p, "2", false, (s, 1)));
        Assert.Equal(p1, Db.Read(t => Bom.Current(t, p)));
    }

    [Fact]
    public void 缺料計算_逐階展開_扣掉庫存在途與已領()
    {
        long m = NewItem("M"), s = NewItem("S"), p = NewItem("P", safety: 5), alt = NewItem("ALT");
        NewBom(s, "1", true, (p, 3));
        Db.Write(t => Bom.Save(t, Maker, new BomIn(null, null, m, "1", true, "", [new PartLineIn(s, 2, null, ""), new PartLineIn(p, 1, alt, "")])));
        Buy(p, 4, 10);
        NewPo(true, (p, 6, 10, null)); // 在途 6
        var wo = Make("W1", m, 10, "2030-05-20"); // S 20、P 10
        Assert.Equal([20m, 10m], Rows(Wo(wo), "materials").Select(r => r.D("qty_q")));
        Assert.Equal((20m, 1L), (Need(s).D("need_q"), Need(s).L("make")));
        // P：工令 10 ＋ 半成品 20×3 ＋ 安全 5 － 庫存 4 － 在途 6
        Assert.Equal(65m, NeedQty(p));
        Assert.Equal(("2030-05-20", "ALT"), (Need(p).S("need_date"), Need(p).S("alt_no")));
        Doc("issue", p, 4, wo: wo); // 領 4：庫存少 4、需求也少 4
        Assert.Equal(65m, NeedQty(p));
        // 領替代料也算已領
        Buy(alt, 2, 10); Doc("issue", alt, 2, wo: wo);
        Assert.Equal(63m, NeedQty(p));
        // 開了半成品工令之後，需求改由那張工令帶出，總數一樣
        Make("W2", s, 20);
        Assert.Equal((0m, 63m), (NeedQty(s), NeedQty(p)));
        // 請購之後就不再缺
        Db.Write(t => Purchase.SaveReq(t, Staff, new ReqIn(null, null, null, "", [new ReqLineIn(p, 63, null, "")])));
        Assert.Equal(0m, NeedQty(p));
        Db.Write(t => Master.SaveWorkOrder(t, Maker, new WorkOrderIn(wo, "W1", "", "", "", 10, null, true, m)));
        Assert.Equal(0m, NeedQty(m));
    }

    [Fact]
    public void 訂單也算需求_前置天數決定最晚下單日()
    {
        long m = NewItem("M"), p = NewItem("P");
        Db.Write(t => Master.SaveItem(t, Admin, new ItemIn(p, "P", "P", "", "個", "", "", "", null, 0, LeadDays: 10)));
        NewBom(m, "1", true, (p, 2));
        var so = NewSo(true, (m, 3, 1000));
        Db.Write(t => Sales.SoAction(t, Seller, so, "due", "2030-05-20"));
        Assert.Equal((3m, 6m, "2030-05-10"), (NeedQty(m), NeedQty(p), Need(p).S("order_by")));
        var line = Rows(So(so))[0].L("id");
        var wo = Db.Write(t => Production.FromOrder(t, Seller, line, new MakeIn("", 3, null, false)));
        Assert.StartsWith("WO", Wo(wo).S("no"));
        Assert.Equal(("範例電子", "2030-05-20", m), (Wo(wo).S("customer"), Wo(wo).S("due"), Wo(wo).L("product_id")));
        Assert.Equal((0m, 6m), (NeedQty(m), NeedQty(p)));
        Fails("不能再開", () => Db.Write(t => Production.FromOrder(t, Seller, line, new MakeIn("X", 1, null, false))));
        Fails("還在進行", () => Db.Write(t => Sales.SoAction(t, Seller, so, "cancel", null)));
    }

    [Fact]
    public void 工令成本_材料人工外包其他_完工入庫與毛利()
    {
        long m = NewItem("M"), p = NewItem("P"), svc = Service("加工費");
        NewBom(m, "1", true, (p, 5));
        Buy(p, 20, 100);
        Db.Write(t => t.Setting("labor_rate", "400"));
        var so = NewSo(true, (m, 2, 5000));
        var wo = Db.Write(t => Production.FromOrder(t, Maker, Rows(So(so))[0].L("id"), new MakeIn("W1", 2, null, false)));
        Doc("issue", p, 12, wo: wo); Doc("return", p, 2, wo: wo);           // 材料 1000
        Db.Write(t => Production.AddLabor(t, Staff, wo, new LaborIn(null, null, null, "小明", 2.5m, "")));  // 人工 1000
        Db.Write(t => Production.AddCost(t, Acct, wo, new WoCostIn(null, null, "運費", 300)));
        var po = Db.Write(t => { var id = Purchase.SavePo(t, Buyer, new PoIn(null, null, null, null, Sup, null, 5, "", "", [new PoLineIn(svc, 2, 350, null, "", wo)])); Purchase.SetStatus(t, Buyer, id, "order"); return id; });
        Doc("receipt", svc, 2, po);                                           // 外包 700
        Assert.Equal((0m, 0m), Stock_(svc));
        var c = Db.Read(t => Production.Cost(t, wo));
        Assert.Equal((1000m, 1000m, 700m, 300m, 3000m), (c.D("material_m"), c.D("labor_m"), c.D("outside_m"), c.D("other_m"), c.D("total_m")));

        var finish = Doc("finish", m, 1, wo: wo);
        Assert.Equal((1m, 1500m), Stock_(m));
        Assert.Equal("doing", Wo(wo).S("state"));
        Fails("只剩 1", () => Doc("finish", m, 2, wo: wo));
        Doc("finish", m, 1, wo: wo);
        Assert.Equal((2m, 3000m), Stock_(m));
        Assert.Equal("made", Wo(wo).S("state"));
        SaleDoc("ship", so, m, 2);
        Assert.Equal((0m, 0m), Stock_(m));
        var r = Assert.Single(Db.Read(t => Production.Profit(t, "W1", "open")));
        Assert.Equal((10000m, 7000m), (r.D("income_m"), r.D("profit_m")));
        Fails("庫存", () => Db.Write(t => Stock.Void(t, Keeper, finish, "x")));
        // 不計庫存的退回：成本要扣掉
        Doc("supplier_return", svc, 1, po);
        Assert.Equal(350m, Db.Read(t => Production.Cost(t, wo)).D("outside_m"));
        Ledger();
    }

    [Fact]
    public void 完工入庫作廢後可以重做()
    {
        long m = NewItem("M"), p = NewItem("P");
        Buy(p, 3, 10);
        var wo = Make("W1", m, 3);
        Doc("issue", p, 3, wo: wo);
        var d = Doc("finish", m, 1, wo: wo);
        Db.Write(t => Stock.Void(t, Keeper, d, "x"));
        Assert.Equal((0m, 0m), (Wo(wo).D("finished_q"), Stock_(m).Item2));
        Doc("finish", m, 3, wo: wo);
        Assert.Equal((3m, 30m), Stock_(m));
        Fails("成品一樣", () => Doc("finish", p, 1, wo: wo));
        Fails("台數不能", () => Db.Write(t => Master.SaveWorkOrder(t, Maker, new WorkOrderIn(wo, "W1", "", "", "", 2, null, false, m))));
        Fails("不能改成品", () => Db.Write(t => Master.SaveWorkOrder(t, Maker, new WorkOrderIn(wo, "W1", "", "", "", 3, null, false, p))));
        Ledger();
    }

    [Fact]
    public void 工序與報工()
    {
        var wo = NewOrder("W1");
        Db.Write(t => Production.SaveSteps(t, Maker, wo, [new StepIn(null, "組裝", null, "", 8), new StepIn(null, "測試", null, "", 0)]));
        var steps = Rows(Wo(wo), "step_list");
        var id = Db.Write(t => Production.AddLabor(t, Staff, wo, new LaborIn("k", steps[0].L("id"), null, "小明", 3, "")));
        Assert.Equal(id, Db.Write(t => Production.AddLabor(t, Staff, wo, new LaborIn("k", steps[0].L("id"), null, "小明", 3, ""))));
        steps = Rows(Wo(wo), "step_list");
        Assert.Equal(("doing", 3m), (steps[0].S("status"), steps[0].D("hours_q")));
        Fails("報工紀錄", () => Db.Write(t => Production.SaveSteps(t, Maker, wo, [new StepIn(steps[1].L("id"), "測試", null, "", 0)])));
        Fails("24", () => Db.Write(t => Production.AddLabor(t, Staff, wo, new LaborIn(null, null, null, "小明", 25, ""))));
        Assert.Throws<Oops>(() => Db.Write(t => Production.VoidLabor(t, Keeper, id)));
        Db.Write(t => Production.VoidLabor(t, Staff, id));
        Assert.Equal(0m, Db.Read(t => Production.Cost(t, wo)).D("hours_q"));
        Db.Write(t => Production.SetStep(t, Staff, steps[1].L("id"), "done"));
        Assert.Equal((1L, 2L), (Wo(wo).L("steps_done"), Wo(wo).L("steps")));
        Db.Write(t => Master.SaveWorkOrder(t, Maker, new WorkOrderIn(wo, "W1", "", "", "", 1, null, true)));
        Fails("結案", () => Db.Write(t => Production.AddLabor(t, Staff, wo, new LaborIn(null, null, null, "小明", 1, ""))));
    }

    [Fact]
    public void 不計庫存的項目不能出料盤點或當用料()
    {
        long svc = Service("加工費"), p = NewItem("P"), wo = NewOrder("W1");
        Fails("不計庫存", () => Doc("issue", svc, 1, wo: wo));
        Fails("不計庫存", () => Doc("count", svc, 1, book: 0));
        Fails("不計庫存", () => NewBom(p, "1", true, (svc, 1)));
        Fails("會進庫存", () => Db.Write(t => Purchase.SavePo(t, Buyer, new PoIn(null, null, null, null, Sup, null, 5, "", "", [new PoLineIn(p, 1, 1, null, "", wo)]))));
        Buy(p, 1, 1);
        Fails("不能改「不計庫存」", () => Db.Write(t => Master.SaveItem(t, Admin, new ItemIn(p, "P", "P", "", "個", "", "", "", null, 0, NoStock: true))));
    }
}
