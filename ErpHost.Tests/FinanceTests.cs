using Erp.Core;
using Erp.Data;

namespace Erp.Tests;

public class FinanceTests : Fixture
{
    private Row Open(string side, long party) => Db.Read(t => Finance.Open(t, side, party));
    private Row Bill(long id) => Db.Read(t => Finance.Bill(t, Acct, id));
    private long NewBill(string side, long party, List<long> docLines, List<DepositUseIn>? dep = null, List<ExtraIn>? extra = null, decimal? tax = null) =>
        Db.Write(t => Finance.SaveBill(t, Acct, new BillIn(null, side, party, null, null, "AB12345678", 5, tax, "", docLines, dep, extra)));
    private long Pay(string side, long party, long bill, decimal amount, decimal fee = 0) =>
        Db.Write(t => Finance.SavePayment(t, Acct, new PayIn(null, side, party, null, "匯款", "", fee, "", [new PayLineIn(bill, amount)])));
    private static List<long> Ids(Row open) => Rows(open, "lines").Select(l => l.L("id")).ToList();

    [Fact]
    public void 訂金_尾款_收款_手續費()
    {
        var a = NewItem("A");
        Buy(a, 10, 100);
        var so = NewSo(true, (a, 4, 1000));
        var dep = Db.Write(t => Finance.SaveDeposit(t, Acct, new DepositIn(null, "ar", so, null, null, "", 1200, "")));
        Assert.Equal((1200m, 60m, 1260m), (Bill(dep).D("sub_p"), Bill(dep).D("tax_p"), Bill(dep).D("total_p")));
        Fails("不能超過", () => Db.Write(t => Finance.SaveDeposit(t, Acct, new DepositIn(null, "ar", so, null, null, "", 2801, ""))));
        Fails("訂金帳單", () => Db.Write(t => Sales.SoAction(t, Seller, so, "draft", null)));
        Pay("ar", Cust, dep, 1260, fee: 30);
        Assert.Equal((1230m, 30m), (Db.Read(t => Finance.Payments(t, "ar", null))[0].D("amount_p"), Db.Read(t => Finance.Payments(t, "ar", null))[0].D("fee_p")));

        var ship = SaleDoc("ship", so, a, 4);
        Assert.Equal(4000m, Assert.Single(Db.Read(t => Finance.OpenParties(t, "ar"))).D("amount_p"));
        var open = Open("ar", Cust);
        Fails("只剩", () => NewBill("ar", Cust, Ids(open), [new(dep, 1201)]));
        var bill = NewBill("ar", Cust, Ids(open), [new(dep, 1200)]);
        Assert.Equal((2800m, 140m, 2940m), (Bill(bill).D("sub_p"), Bill(bill).D("tax_p"), Bill(bill).D("balance_p")));
        Assert.Empty(Rows(Open("ar", Cust), "lines"));
        Assert.Empty(Rows(Open("ar", Cust), "deposits"));
        Fails("別的帳單", () => NewBill("ar", Cust, Ids(open)));
        Fails("列入帳單", () => Db.Write(t => Stock.Void(t, Keeper, ship, "x")));
        Fails("扣抵", () => { Db.Write(t => Finance.VoidPayment(t, Acct, 1, "x")); Db.Write(t => Finance.VoidBill(t, Acct, dep, "x")); });
        Assert.Equal(2, Rows(So(so), "bills").Count);

        var pay = Pay("ar", Cust, bill, 1000);
        Fails("沒結清", () => Pay("ar", Cust, bill, 1941));
        Fails("先作廢那筆收款", () => Db.Write(t => Finance.VoidBill(t, Acct, bill, "x")));
        Pay("ar", Cust, bill, 1940);
        Assert.Equal(0m, Bill(bill).D("balance_p"));
        Db.Write(t => Finance.VoidPayment(t, Acct, pay, "跳票"));
        Assert.Equal(1000m, Bill(bill).D("balance_p"));
        // 訂金的收款也作廢了，所以兩張都沒結清
        Assert.Equal(2260m, Assert.Single(Db.Read(t => Finance.Balances(t, "ar"))).D("balance_p"));
    }

    [Fact]
    public void 應付_退貨扣款_稅額照發票微調_作廢後可以重開()
    {
        var a = NewItem("A");
        var po = Buy(a, 10, 33.33m);
        Doc("supplier_return", a, 2, po);
        var open = Open("ap", Sup);
        Assert.Equal([333.3m, -66.66m], Rows(open, "lines").Select(l => l.D("amount_m")));
        Fails("稅額", () => NewBill("ap", Sup, Ids(open), tax: 40));
        var b = NewBill("ap", Sup, Ids(open), extra: [new("運費", 100)], tax: 19);
        Assert.Equal((367m, 19m, 386m), (Bill(b).D("sub_m"), Bill(b).D("tax_m"), Bill(b).D("total_m")));
        Assert.Single(Rows(Db.Read(t => Queries.Po(t, po)), "bills"));
        Db.Write(t => Finance.VoidBill(t, Acct, b, "重開"));
        Assert.Equal(2, Rows(Open("ap", Sup), "lines").Count);
        var b2 = NewBill("ap", Sup, Ids(open));
        Pay("ap", Sup, b2, Bill(b2).D("total_m"));
        Assert.Empty(Db.Read(t => Finance.Balances(t, "ap")));
        Assert.Throws<Oops>(() => Db.Write(t => Finance.VoidBill(t, Buyer, b2, "x")));
    }

    [Fact]
    public void 折讓帳單是負數_可以和別張一起沖()
    {
        var a = NewItem("A");
        Buy(a, 10, 100);
        var so = NewSo(true, (a, 5, 200));
        SaleDoc("ship", so, a, 5);
        var b1 = NewBill("ar", Cust, Ids(Open("ar", Cust)));
        SaleDoc("sale_return", so, a, 1);
        var b2 = NewBill("ar", Cust, Ids(Open("ar", Cust)));
        Assert.Equal((1050m, -210m), (Bill(b1).D("balance_p"), Bill(b2).D("balance_p")));
        Db.Write(t => Finance.SavePayment(t, Acct, new PayIn(null, "ar", Cust, null, "匯款", "", 0, "", [new PayLineIn(b1, 1050), new PayLineIn(b2, -210)])));
        Assert.Equal(840m, Db.Read(t => Finance.Payments(t, "ar", null))[0].D("amount_p"));
        Assert.Empty(Db.Read(t => Finance.Balances(t, "ar")));
    }

    [Fact]
    public void 逾期會算進提醒()
    {
        var a = NewItem("A");
        Buy(a, 1, 100);
        var b = NewBill("ap", Sup, Ids(Open("ap", Sup)));
        Assert.Equal(0, Db.Read(t => Queries.Home(t)).L("ap_overdue"));
        Db.Write(t => t.Exec("UPDATE bills SET date='2020-01-01',due='2020-01-31' WHERE id=$1", b));
        Assert.Equal(1, Db.Read(t => Queries.Home(t)).L("ap_overdue"));
        Assert.Equal(105m, Assert.Single(Db.Read(t => Finance.Balances(t, "ap"))).D("overdue_m"));
        Assert.Single(Db.Read(t => Finance.Bills(t, "ap", null, "overdue", null)));
        Assert.Empty(Db.Read(t => Finance.Bills(t, "ap", null, "paid", null)));
        Assert.NotEmpty(Db.Read(t => Excel.Bills(t, "ap", null, null)));
    }
}
