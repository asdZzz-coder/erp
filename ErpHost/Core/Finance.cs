using Erp.Data;

namespace Erp.Core;

/// <summary>
/// 應收（ar，客戶）與應付（ap，廠商）。兩邊做法一樣：勾選已出貨／已進貨的明細產生帳單，再登記收款／付款去沖帳。
/// 應收的金額送出時用 _p 結尾、應付用 _m，才能依權限分別隱藏。
/// </summary>
public static class Finance
{
    private sealed record Side(string Code, bool Ar)
    {
        public string M => Ar ? "_p" : "_m";
        public string Party => Ar ? "customer_id" : "supplier_id";
        public string PartyTable => Ar ? "customers" : "suppliers";
        public string PartyName => Ar ? "客戶" : "廠商";
        public string Name => Ar ? "應收" : "應付";
        public string Pay => Ar ? "收款" : "付款";
        public string OrderCol => Ar ? "so_id" : "po_id";
    }

    private static Side Of(string? side) => side switch { "ar" => new("ar", true), "ap" => new("ap", false), _ => throw new Oops("種類不對。") };

    public static void CanView(User u, string? side) => u.Need(Of(side).Ar ? u.CanSeePrice : u.CanSeeCost, Of(side).Ar ? "業務或會計" : "採購或會計");

    private static Row Party(Tx t, Side s, long id) => t.One($"SELECT * FROM {s.PartyTable} WHERE id=$1", id) ?? throw new Oops($"請選{s.PartyName}。");

    // ---------- 可以請款 / 對帳的項目 ----------

    private const string Unbilled = "d.voided_at IS NULL AND l.qty_q<>0 AND NOT EXISTS(SELECT 1 FROM bill_lines x JOIN bills b ON b.id=x.bill_id WHERE x.doc_line_id=l.id AND b.voided_at IS NULL)";

    // 出貨、退給廠商的 qty 是負的。退貨不管會不會補貨都先扣，補來的那批進貨時會再算一次
    private static string LineSql(Side s) => s.Ar
        ? $"SELECT l.id,d.id AS doc_id,d.no,d.kind,d.date,o.id AS order_id,o.no AS order_no,o.tax_rate,o.customer_id AS party_id,i.part_no,CASE WHEN ol.descr<>'' THEN ol.descr ELSE i.name||' '||i.spec END AS descr,i.unit,-l.qty_q AS qty_q,ol.price_p FROM doc_lines l JOIN docs d ON d.id=l.doc_id JOIN so_lines ol ON ol.id=l.so_line_id JOIN sos o ON o.id=ol.so_id JOIN items i ON i.id=l.item_id WHERE {Unbilled}"
        : $"SELECT l.id,d.id AS doc_id,d.no,d.kind,d.date,d.ref_no,o.id AS order_id,o.no AS order_no,o.tax_rate,o.supplier_id AS party_id,i.part_no,i.name||' '||i.spec AS descr,i.unit,l.qty_q,ol.price_m FROM doc_lines l JOIN docs d ON d.id=l.doc_id JOIN po_lines ol ON ol.id=l.po_line_id JOIN pos o ON o.id=ol.po_id JOIN items i ON i.id=l.item_id WHERE {Unbilled}";

    public static Row Open(Tx t, string side, long partyId)
    {
        var s = Of(side);
        var lines = t.Rows($"SELECT * FROM ({LineSql(s)}) WHERE party_id=$1 ORDER BY date,doc_id,id LIMIT 1000", partyId);
        foreach (var l in lines) l["amount" + s.M] = Num.Round(l.D("qty_q") * l.D("price" + s.M));
        return new Row { ["lines"] = lines, ["deposits"] = Deposits(t, s, partyId), ["party"] = Party(t, s, partyId) };
    }

    /// <summary>還沒扣完的訂金（未稅）。</summary>
    private static List<Row> Deposits(Tx t, Side s, long partyId) => t.Rows($"""
        SELECT * FROM (SELECT b.id,b.no,b.date,b.tax_rate,o.no AS order_no,o.id AS order_id,b.sub_m AS sub{s.M},
          b.sub_m+(SELECT ifnull(sum(l.amount_m),0) FROM bill_lines l JOIN bills x ON x.id=l.bill_id WHERE l.deposit_id=b.id AND x.voided_at IS NULL) AS left{s.M}
        FROM bills b JOIN {(s.Ar ? "sos" : "pos")} o ON o.id=b.{s.OrderCol} WHERE b.side=$1 AND b.{s.Party}=$2 AND b.deposit=1 AND b.voided_at IS NULL) WHERE left{s.M}>0 ORDER BY id
        """, s.Code, partyId);

    /// <summary>有東西可以請款 / 對帳的客戶或廠商。</summary>
    public static List<Row> OpenParties(Tx t, string side)
    {
        var s = Of(side);
        return t.Rows($"SELECT x.party_id AS id,p.name,count(*) AS lines,min(x.date) AS since,CAST(round(sum(x.qty_q*1.0*x.price{s.M}/1000)) AS INTEGER) AS amount{s.M} FROM ({LineSql(s)}) x JOIN {s.PartyTable} p ON p.id=x.party_id GROUP BY x.party_id ORDER BY p.name");
    }

    // ---------- 帳單 ----------

    public static long SaveBill(Tx t, User u, BillIn x)
    {
        u.Need(u.CanAccount, "會計");
        var s = Of(x.Side);
        if (Stock.Existing(t, "bills", x.Key) is { } done) return done;
        Party(t, s, x.PartyId);
        if (x.TaxRate is not (0 or 5)) throw new Oops("稅率只能是 5% 或 0%。");
        var lines = new List<(long? Doc, long? Deposit, string Descr, decimal? Qty, decimal? Price, decimal Amount)>();

        var open = t.Rows($"SELECT * FROM ({LineSql(s)}) WHERE party_id=$1", x.PartyId).ToDictionary(r => r.L("id"));
        foreach (var id in (x.DocLines ?? []).Distinct())
        {
            if (!open.TryGetValue(id, out var l)) throw new Oops("有項目已經列入別的帳單，或單據已經作廢，請重新整理後再選一次。", 409);
            if (l.L("tax_rate") != x.TaxRate) throw new Oops($"{l.S("no")} 的稅別和這張帳單不一樣，請分開開立。");
            decimal qty = l.D("qty_q"), price = l.D("price" + s.M);
            lines.Add((id, null, $"{l.S("no")} {l.S("part_no")} {l.S("descr")}".Trim(), qty, price, Num.Round(qty * price)));
        }
        var deposits = Deposits(t, s, x.PartyId).ToDictionary(r => r.L("id"));
        foreach (var d in x.Deposits ?? [])
        {
            if (!deposits.Remove(d.Id, out var dep)) throw new Oops("這筆訂金已經扣完或作廢了，請重新整理後再選一次。", 409);
            if (dep.L("tax_rate") != x.TaxRate) throw new Oops($"訂金 {dep.S("no")} 的稅別和這張帳單不一樣。");
            if (Check.Positive(d.Amount, "扣抵的訂金") > dep.D("left" + s.M)) throw new Oops($"訂金 {dep.S("no")} 只剩 {dep.D("left" + s.M):#,0.##} 可以扣。");
            lines.Add((null, d.Id, $"扣抵訂金 {dep.S("no")}", null, null, -d.Amount));
        }
        foreach (var e in x.Extras ?? [])
            if (e.Amount != 0) lines.Add((null, null, Check.Must(e.Descr, "其他項目的說明"), null, null, e.Amount));
        if (lines.Count == 0) throw new Oops("請至少選一個項目。");
        return Insert(t, u, s, x.Key, x.PartyId, null, x.Date, x.Due, x.InvoiceNo, x.TaxRate, x.Tax, x.Note, lines);
    }

    /// <summary>訂金／預付款：依訂單或採購單先開，之後的帳單再扣掉。金額是未稅。</summary>
    public static long SaveDeposit(Tx t, User u, DepositIn x)
    {
        u.Need(u.CanAccount, "會計");
        var s = Of(x.Side);
        if (Stock.Existing(t, "bills", x.Key) is { } done) return done;
        var o = s.Ar ? Sales.So(t, x.OrderId) : Queries.Po(t, x.OrderId);
        if (o.S("status") is "draft" or "cancelled") throw new Oops(s.Ar ? "訂單要先確認才能開訂金。" : "採購單要先下單才能登記訂金。", 409);
        var before = t.One($"SELECT ifnull(sum(sub_m),0) AS v_m FROM bills WHERE {s.OrderCol}=$1 AND deposit=1 AND voided_at IS NULL", x.OrderId)!.D("v_m");
        if (before + Check.Positive(x.Amount, "訂金") > o.D("sub" + s.M)) throw new Oops($"訂金加起來不能超過訂單的未稅金額 {o.D("sub" + s.M):#,0}。");
        return Insert(t, u, s, x.Key, o.L(s.Party), x.OrderId, x.Date, x.Due, x.InvoiceNo, (int)o.L("tax_rate"), null, x.Note, [(null, null, $"訂金（{o.S("no")}）", null, null, x.Amount)]);
    }

    private static long Insert(Tx t, User u, Side s, string? key, long party, long? depositOf, string? date, string? due, string? invoice, int rate, decimal? tax, string? note,
        List<(long? Doc, long? Deposit, string Descr, decimal? Qty, decimal? Price, decimal Amount)> lines)
    {
        var day = Check.DocDate(date);
        var end = Check.DateOrNull(due);
        if (end is not null && string.CompareOrdinal(end, day) < 0) throw new Oops("到期日不能比帳單日期早。");
        var (sub, auto, _) = Purchase.Totals(lines.Select(l => (1m, l.Amount)), rate);
        // 對方發票的稅額可能因為進位差幾元，可以照發票改
        var vat = tax ?? auto;
        if (vat != Math.Round(vat) || Math.Abs(vat - auto) > 10 || (rate == 0 && vat != 0)) throw new Oops($"稅額應該是 {auto:#,0} 左右（最多差 10 元），請檢查。");
        var no = t.NextNo("bills", s.Ar ? "AR" : "AP", day);
        var id = t.Insert($"INSERT INTO bills(no,side,date,due,{s.Party},{s.OrderCol},deposit,invoice_no,tax_rate,sub_m,tax_m,total_m,note,created_by,created_at,req_key) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15,$16)",
            no, s.Code, day, end, party, depositOf, depositOf is null ? 0 : 1, Check.Text(invoice, 50), rate, Num.M(sub), Num.M(vat), Num.M(sub + vat), Check.Text(note, 500), u.Id, Tx.Now, Stock.KeyOf(key));
        foreach (var l in lines)
            t.Exec("INSERT INTO bill_lines(bill_id,doc_line_id,deposit_id,descr,qty_q,price_m,amount_m) VALUES($1,$2,$3,$4,$5,$6,$7)",
                id, l.Doc, l.Deposit, l.Descr.Length > 500 ? l.Descr[..500] : l.Descr, l.Qty is { } q ? Num.Q(q) : null, l.Price is { } p ? Num.M(p) : null, Num.M(l.Amount));
        t.Log(u, $"新增{s.Name}帳單", no, $"{Party(t, s, party).S("name")} {sub + vat:#,0}");
        return id;
    }

    public static void VoidBill(Tx t, User u, long id, string? reason)
    {
        u.Need(u.CanAccount, "會計");
        var b = t.One("SELECT * FROM bills WHERE id=$1", id) ?? throw new Oops("找不到這張帳單。", 404);
        var s = Of(b.S("side"));
        if (b["voided_at"] is not null) throw new Oops("這張帳單已經作廢了。", 409);
        if (t.One("SELECT p.no FROM pay_lines l JOIN payments p ON p.id=l.payment_id WHERE l.bill_id=$1 AND p.voided_at IS NULL", id) is { } pay) throw new Oops($"已經有{s.Pay}紀錄 {pay.S("no")}，請先作廢那筆{s.Pay}。");
        if (t.One("SELECT x.no FROM bill_lines l JOIN bills x ON x.id=l.bill_id WHERE l.deposit_id=$1 AND x.voided_at IS NULL", id) is { } used) throw new Oops($"這筆訂金已經在帳單 {used.S("no")} 扣抵，請先作廢那張帳單。");
        t.Exec("UPDATE bills SET voided_by=$1,voided_at=$2,void_reason=$3 WHERE id=$4", u.Id, Tx.Now, Check.Must(reason, "作廢原因", 200), id);
        t.Log(u, $"作廢{s.Name}帳單", b.S("no"), Check.Text(reason));
    }

    /// <summary>補填發票號碼、到期日與備註；金額不能改，寫錯請作廢重開。</summary>
    public static void EditBill(Tx t, User u, long id, BillIn x)
    {
        u.Need(u.CanAccount, "會計");
        var b = t.One("SELECT * FROM bills WHERE id=$1", id) ?? throw new Oops("找不到這張帳單。", 404);
        if (b["voided_at"] is not null) throw new Oops("這張帳單已經作廢了。", 409);
        var due = Check.DateOrNull(x.Due);
        if (due is not null && string.CompareOrdinal(due, b.S("date")) < 0) throw new Oops("到期日不能比帳單日期早。");
        t.Exec("UPDATE bills SET due=$1,invoice_no=$2,note=$3 WHERE id=$4", due, Check.Text(x.InvoiceNo, 50), Check.Text(x.Note, 500), id);
        t.Log(u, "修改帳單", b.S("no"), $"發票 {Check.Text(x.InvoiceNo, 50)}，到期 {due}");
    }

    /// <summary>訂單或採購單已經有訂金帳單時，不能退回或取消。</summary>
    internal static void NoBills(Tx t, string column, long id)
    {
        if (t.One($"SELECT no FROM bills WHERE {column}=$1 AND voided_at IS NULL", id) is { } b) throw new Oops($"已經有訂金帳單 {b.S("no")}，請先作廢那張帳單。");
    }

    private static string BillSql(Side s) => $"""
        SELECT *,total{s.M}-paid{s.M} AS balance{s.M} FROM (
          SELECT b.id,b.no,b.side,b.date,b.due,b.{s.Party} AS party_id,p.name AS party,b.{s.OrderCol} AS order_id,o.no AS order_no,b.deposit,b.invoice_no,b.tax_rate,b.note,b.created_at,b.voided_at,b.void_reason,u.display AS user_name,v.display AS void_user,
            b.sub_m AS sub{s.M},b.tax_m AS tax{s.M},b.total_m AS total{s.M},
            (SELECT ifnull(sum(l.amount_m),0) FROM pay_lines l JOIN payments y ON y.id=l.payment_id WHERE l.bill_id=b.id AND y.voided_at IS NULL) AS paid{s.M}
          FROM bills b JOIN {s.PartyTable} p ON p.id=b.{s.Party} JOIN users u ON u.id=b.created_by LEFT JOIN users v ON v.id=b.voided_by LEFT JOIN {(s.Ar ? "sos" : "pos")} o ON o.id=b.{s.OrderCol} WHERE b.side='{s.Code}')
        """;

    public static List<Row> Bills(Tx t, string side, string? q, string? status, long? party, string? from = null, string? to = null, int limit = 300)
    {
        var s = Of(side);
        var (w, a) = Queries.Search(q, "no||' '||party||' '||invoice_no||' '||note||' '||ifnull(order_no,'')");
        void Add(string sql, object v) { a = [.. a, v]; w += $" AND {sql}${a.Length}"; }
        if (status is "open" or "overdue") w += $" AND voided_at IS NULL AND balance{s.M}<>0";
        if (status == "overdue") Add("due<", Tx.Today);
        if (status == "paid") w += $" AND voided_at IS NULL AND balance{s.M}=0";
        if (party is not null) Add("party_id=", party);
        if (Check.DateOrNull(from) is { } f) Add("date>=", f);
        if (Check.DateOrNull(to) is { } e) Add("date<=", e);
        a = [.. a, limit];
        return t.Rows($"SELECT * FROM ({BillSql(s)}) WHERE 1=1{w} ORDER BY {(party is null ? "id DESC" : "due IS NULL,due,id")} LIMIT ${a.Length}", a);
    }

    internal static List<Row> BillsOf(Tx t, string side, string orderColumn, long orderId)
    {
        var s = Of(side);
        return t.Rows($"SELECT * FROM ({BillSql(s)}) WHERE voided_at IS NULL AND (order_id=$1 OR id IN (SELECT x.bill_id FROM bill_lines x JOIN doc_lines l ON l.id=x.doc_line_id JOIN {(s.Ar ? "so_lines ol ON ol.id=l.so_line_id" : "po_lines ol ON ol.id=l.po_line_id")} WHERE ol.{orderColumn}=$1)) ORDER BY id", orderId);
    }

    public static Row Bill(Tx t, User u, long id)
    {
        var side = t.One("SELECT side FROM bills WHERE id=$1", id)?.S("side") ?? throw new Oops("找不到這張帳單。", 404);
        CanView(u, side);
        var s = Of(side);
        var r = t.One($"SELECT * FROM ({BillSql(s)}) WHERE id=$1", id)!;
        r["rows"] = t.Rows($"SELECT l.id,l.descr,l.qty_q,l.price_m AS price{s.M},l.amount_m AS amount{s.M},d.id AS doc_id,d.date AS doc_date,i.unit FROM bill_lines l LEFT JOIN doc_lines x ON x.id=l.doc_line_id LEFT JOIN docs d ON d.id=x.doc_id LEFT JOIN items i ON i.id=x.item_id WHERE l.bill_id=$1 ORDER BY l.id", id);
        r["payments"] = t.Rows($"SELECT p.id,p.no,p.date,p.method,p.ref_no,l.amount_m AS amount{s.M} FROM pay_lines l JOIN payments p ON p.id=l.payment_id WHERE l.bill_id=$1 AND p.voided_at IS NULL ORDER BY p.id", id);
        r["party_info"] = Party(t, s, r.L("party_id"));
        return r;
    }

    /// <summary>各客戶／廠商的未結餘額與逾期金額。</summary>
    public static List<Row> Balances(Tx t, string side)
    {
        var s = Of(side);
        return t.Rows($"""
            SELECT party_id AS id,party AS name,count(*) AS bills,sum(balance{s.M}) AS balance{s.M},sum(CASE WHEN due<$1 THEN balance{s.M} ELSE 0 END) AS overdue{s.M},min(due) AS due
            FROM ({BillSql(s)}) WHERE voided_at IS NULL AND balance{s.M}<>0 GROUP BY party_id ORDER BY 5 DESC,4 DESC
            """, Tx.Today);
    }

    internal static long Overdue(Tx t, string side) => t.Long($"SELECT count(*) FROM ({BillSql(Of(side))}) WHERE voided_at IS NULL AND balance{Of(side).M}>0 AND due<$1", Tx.Today);

    // ---------- 收款與付款 ----------

    public static long SavePayment(Tx t, User u, PayIn x)
    {
        u.Need(u.CanAccount, "會計");
        var s = Of(x.Side);
        if (Stock.Existing(t, "payments", x.Key) is { } done) return done;
        var party = Party(t, s, x.PartyId);
        var lines = (x.Lines ?? []).Where(l => l.Amount != 0).ToList();
        if (lines.Count == 0) throw new Oops($"請至少填一張帳單的{s.Pay}金額。");
        if (lines.Select(l => l.BillId).Distinct().Count() != lines.Count) throw new Oops("同一張帳單重複了。");
        if (x.Fee < 0) throw new Oops("手續費不能是負數。");
        var sum = lines.Sum(l => l.Amount);
        if (sum - x.Fee < 0) throw new Oops($"沖帳金額合計 {sum:#,0.##}，扣掉手續費後不能是負數。");
        var date = Check.DocDate(x.Date);
        var no = t.NextNo("payments", s.Ar ? "RC" : "PY", date);
        var id = t.Insert($"INSERT INTO payments(no,side,date,{s.Party},method,ref_no,amount_m,fee_m,note,created_by,created_at,req_key) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12)",
            no, s.Code, date, x.PartyId, Check.Must(x.Method, s.Pay + "方式", 20), Check.Text(x.RefNo, 100), Num.M(sum - x.Fee), Num.M(x.Fee), Check.Text(x.Note, 500), u.Id, Tx.Now, Stock.KeyOf(x.Key));
        foreach (var l in lines)
        {
            var b = t.One($"SELECT * FROM ({BillSql(s)}) WHERE id=$1 AND party_id=$2 AND voided_at IS NULL", l.BillId, x.PartyId) ?? throw new Oops("找不到這張帳單，可能已經作廢。", 409);
            var left = b.D("balance" + s.M);
            // 折讓的帳單是負數，沖帳金額也要是負的
            if (left > 0 ? l.Amount < 0 || l.Amount > left : l.Amount > 0 || l.Amount < left) throw new Oops($"帳單 {b.S("no")} 還有 {left:#,0.##} 沒結清，不能沖 {l.Amount:#,0.##}。", 409);
            t.Exec("INSERT INTO pay_lines(payment_id,bill_id,amount_m) VALUES($1,$2,$3)", id, l.BillId, Num.M(l.Amount));
        }
        t.Log(u, "登記" + s.Pay, no, $"{party.S("name")} {sum - x.Fee:#,0.##}");
        return id;
    }

    public static void VoidPayment(Tx t, User u, long id, string? reason)
    {
        u.Need(u.CanAccount, "會計");
        var p = t.One("SELECT * FROM payments WHERE id=$1", id) ?? throw new Oops("找不到這筆紀錄。", 404);
        if (p["voided_at"] is not null) throw new Oops("這筆紀錄已經作廢了。", 409);
        t.Exec("UPDATE payments SET voided_by=$1,voided_at=$2,void_reason=$3 WHERE id=$4", u.Id, Tx.Now, Check.Must(reason, "作廢原因", 200), id);
        t.Log(u, "作廢" + Of(p.S("side")).Pay, p.S("no"), Check.Text(reason));
    }

    public static List<Row> Payments(Tx t, string side, string? q)
    {
        var s = Of(side);
        var (w, a) = Queries.Search(q, "no||' '||party||' '||method||' '||ref_no||' '||note||' '||ifnull(bills,'')");
        return t.Rows($"""
            SELECT * FROM (SELECT p.id,p.no,p.date,c.name AS party,p.method,p.ref_no,p.note,p.amount_m AS amount{s.M},p.fee_m AS fee{s.M},p.voided_at,p.void_reason,u.display AS user_name,
              (SELECT group_concat(b.no,'、') FROM pay_lines l JOIN bills b ON b.id=l.bill_id WHERE l.payment_id=p.id) AS bills
            FROM payments p JOIN {s.PartyTable} c ON c.id=p.{s.Party} JOIN users u ON u.id=p.created_by WHERE p.side='{s.Code}') WHERE 1=1{w} ORDER BY id DESC LIMIT 300
            """, a);
    }
}
