using Erp.Data;

namespace Erp.Core;

/// <summary>客戶、報價單、客戶訂單。出貨與退回是動庫存的單據，在 <see cref="Stock"/>。</summary>
public static class Sales
{
    // ---------- 客戶 ----------

    public static long SaveCustomer(Tx t, User u, CustomerIn x)
    {
        u.Need(u.CanSell || u.CanAccount, "業務");
        var name = Check.Must(x.Name, "客戶名稱");
        object?[] v = [name, Check.Text(x.TaxId, 20), Check.Text(x.Contact, 50), Check.Text(x.Phone, 50), Check.Text(x.Email, 100), Check.Text(x.Address), Check.Text(x.ShipTo), Check.Text(x.Terms), Check.Text(x.Note, 500), x.Active ? 1 : 0];
        return Master.Unique($"客戶「{name}」已經有了。", () =>
        {
            if (x.Id is null)
            {
                var id = t.Insert("INSERT INTO customers(name,tax_id,contact,phone,email,address,ship_to,terms,note,active) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10)", v);
                t.Log(u, "新增客戶", name);
                return id;
            }
            if (t.Exec("UPDATE customers SET name=$1,tax_id=$2,contact=$3,phone=$4,email=$5,address=$6,ship_to=$7,terms=$8,note=$9,active=$10 WHERE id=$11", [.. v, x.Id]) == 0)
                throw new Oops("找不到這家客戶。", 404);
            t.Log(u, "修改客戶", name);
            return x.Id.Value;
        });
    }

    public static List<Row> Customers(Tx t, string? q, bool inactive)
    {
        var (w, a) = Queries.Search(q, "name||' '||tax_id||' '||contact||' '||phone||' '||note");
        return t.Rows($"SELECT * FROM customers WHERE {(inactive ? "1=1" : "active=1")}{w} ORDER BY name LIMIT 500", a);
    }

    private static Row Customer(Tx t, long id)
    {
        var c = t.One("SELECT * FROM customers WHERE id=$1", id) ?? throw new Oops("請選客戶。");
        return c.L("active") == 1 ? c : throw new Oops($"客戶「{c.S("name")}」已經停用。");
    }

    private static void SaveLines(Tx t, string table, string parent, long id, List<SaleLineIn> lines)
    {
        foreach (var l in lines)
        {
            Purchase.Active(t, l.ItemId);
            if (l.Price < 0) throw new Oops("單價不能是負數。");
            t.Exec($"INSERT INTO {table}({parent},item_id,descr,qty_q,price_p,note) VALUES($1,$2,$3,$4,$5,$6)", id, l.ItemId, Check.Text(l.Descr, 500), Num.Q(Check.Positive(l.Qty)), Num.M(l.Price), Check.Text(l.Note));
        }
    }

    private static int Rate(int r) => r is 0 or 5 ? r : throw new Oops("稅率只能是 5% 或 0%。");

    /// <summary>明細加上未稅、稅額、合計。</summary>
    private static void AddTotals(Row r, List<Row> rows)
    {
        r["rows"] = rows;
        (r["sub_p"], r["tax_p"], r["total_p"]) = Purchase.Totals(rows.Select(x => (x.D("qty_q"), x.D("price_p"))), r.L("tax_rate"));
    }

    // 未稅小計四捨五入到元（和 Purchase.Totals 一致）
    private static string SubSql(string table, string parent, string alias) => $"""
        (SELECT CAST(round(ifnull(sum(l.qty_q*1.0*l.price_p),0)/10000000.0) AS INTEGER)*10000 FROM {table} l WHERE l.{parent}={alias}.id) AS sub_p,
        (SELECT group_concat(CASE WHEN l.descr<>'' THEN l.descr ELSE i.part_no||' '||i.name END,'、') FROM {table} l JOIN items i ON i.id=l.item_id WHERE l.{parent}={alias}.id) AS parts
        """;

    // ---------- 報價 ----------

    private static readonly string QuoteSql = $"""
        SELECT q.id,q.no,q.date,q.valid_until,q.customer_id,c.name AS customer,q.contact,q.tax_rate,q.status,q.terms,q.note,q.reason,q.version,q.created_at,u.display AS user_name,{SubSql("quote_lines", "quote_id", "q")},
          (SELECT s.id FROM sos s WHERE s.quote_id=q.id AND s.status<>'cancelled') AS so_id,(SELECT s.no FROM sos s WHERE s.quote_id=q.id AND s.status<>'cancelled') AS so_no
        FROM quotes q JOIN customers c ON c.id=q.customer_id JOIN users u ON u.id=q.created_by
        """;

    public static long SaveQuote(Tx t, User u, QuoteIn x)
    {
        u.Need(u.CanSell, "業務");
        if (x.Id is null && Stock.Existing(t, "quotes", x.Key) is { } done) return done;
        var lines = Check.Lines(x.Lines);
        var date = Check.DocDate(x.Date);
        var valid = Check.DateOrNull(x.ValidUntil);
        if (valid is not null && string.CompareOrdinal(valid, date) < 0) throw new Oops("有效期限不能比報價日期早。");
        var c = Customer(t, x.CustomerId);
        object?[] v = [date, valid, x.CustomerId, Check.Text(x.Contact, 50), Rate(x.TaxRate), Check.Text(x.Terms), Check.Text(x.Note, 2000)];
        long id;
        string no;
        if (x.Id is null)
        {
            no = t.NextNo("quotes", "QT", date);
            id = t.Insert("INSERT INTO quotes(date,valid_until,customer_id,contact,tax_rate,terms,note,no,status,created_by,created_at,req_key) VALUES($1,$2,$3,$4,$5,$6,$7,$8,'draft',$9,$10,$11)", [.. v, no, u.Id, Tx.Now, Stock.KeyOf(x.Key)]);
        }
        else
        {
            id = x.Id.Value;
            var old = t.One("SELECT * FROM quotes WHERE id=$1", id) ?? throw new Oops("找不到這張報價單。", 404);
            no = old.S("no");
            if (old.S("status") is not ("draft" or "sent")) throw new Oops("已經成交或結束的報價不能修改，請複製成新的報價。", 409);
            if (old.L("version") != x.Version) throw new Oops("這張報價單剛剛被別人改過了，請重新開啟後再修改。", 409);
            t.Exec("UPDATE quotes SET date=$1,valid_until=$2,customer_id=$3,contact=$4,tax_rate=$5,terms=$6,note=$7,version=version+1 WHERE id=$8", [.. v, id]);
            t.Exec("DELETE FROM quote_lines WHERE quote_id=$1", id);
        }
        SaveLines(t, "quote_lines", "quote_id", id, lines);
        t.Log(u, x.Id is null ? "新增報價" : "修改報價", no, $"{c.S("name")}，{lines.Count} 項");
        return id;
    }

    /// <summary>sent 已送出、lost 未成交、reopen 重新開啟、won 成交（建立訂單草稿，回傳訂單 id）。</summary>
    public static long? QuoteAction(Tx t, User u, long id, string action, string? reason)
    {
        u.Need(u.CanSell, "業務");
        var q = Quote(t, id);
        var st = q.S("status");
        var (to, name, ok) = action switch
        {
            "sent" => ("sent", "送出報價", st == "draft"),
            "lost" => ("lost", "報價未成交", st is "draft" or "sent"),
            "reopen" => ("sent", "重新開啟報價", st == "lost" || (st == "won" && q["so_id"] is null)),
            "won" => ("won", "報價成交", st is "draft" or "sent"),
            _ => throw new Oops("動作不對。"),
        };
        if (!ok) throw new Oops("這張報價單目前的狀態不能這樣做，請重新整理後再看一次。", 409);
        t.Exec("UPDATE quotes SET status=$1,reason=$2,version=version+1 WHERE id=$3", to, action == "lost" ? Check.Text(reason) : "", id);
        t.Log(u, name, q.S("no"), Check.Text(reason));
        if (action != "won") return null;
        var c = Customer(t, q.L("customer_id"));
        var so = SaveSo(t, u, new SoIn(null, null, null, null, q.L("customer_id"), "", null, (int)q.L("tax_rate"), q.S("terms"), c.S("ship_to").Length > 0 ? c.S("ship_to") : c.S("address"), "",
            ((List<Row>)q["rows"]!).Select(l => new SaleLineIn(l.L("item_id"), l.S("descr"), l.D("qty_q"), l.D("price_p"), l.S("note"))).ToList()));
        t.Exec("UPDATE sos SET quote_id=$1 WHERE id=$2", id, so);
        return so;
    }

    public static List<Row> Quotes(Tx t, string? status, string? q)
    {
        var (w, a) = Queries.Search(q, "no||' '||customer||' '||note||' '||ifnull(parts,'')");
        if (!string.IsNullOrEmpty(status)) { a = [.. a, status]; w += $" AND status=${a.Length}"; }
        return t.Rows($"SELECT * FROM ({QuoteSql}) WHERE 1=1{w} ORDER BY id DESC LIMIT 300", a);
    }

    public static Row Quote(Tx t, long id)
    {
        var r = t.One($"SELECT * FROM ({QuoteSql}) WHERE id=$1", id) ?? throw new Oops("找不到這張報價單。", 404);
        AddTotals(r, t.Rows("SELECT l.id,l.item_id,l.descr,l.qty_q,l.price_p,l.note,i.part_no,i.name,i.spec,i.unit,i.nostock FROM quote_lines l JOIN items i ON i.id=l.item_id WHERE l.quote_id=$1 ORDER BY l.id", id));
        r["customer_info"] = t.One("SELECT * FROM customers WHERE id=$1", r.L("customer_id"));
        return r;
    }

    // ---------- 客戶訂單 ----------

    private static readonly string SoSql = $"""
        SELECT s.id,s.no,s.date,s.customer_id,c.name AS customer,s.quote_id,q.no AS quote_no,s.customer_po,s.due,s.tax_rate,s.status,s.terms,s.ship_to,s.note,s.version,s.created_at,u.display AS user_name,{SubSql("so_lines", "so_id", "s")}
        FROM sos s JOIN customers c ON c.id=s.customer_id JOIN users u ON u.id=s.created_by LEFT JOIN quotes q ON q.id=s.quote_id
        """;

    public static long SaveSo(Tx t, User u, SoIn x)
    {
        u.Need(u.CanSell, "業務");
        if (x.Id is null && Stock.Existing(t, "sos", x.Key) is { } done) return done;
        var lines = Check.Lines(x.Lines);
        var date = Check.DocDate(x.Date);
        var c = Customer(t, x.CustomerId);
        object?[] v = [date, x.CustomerId, Check.Text(x.CustomerPo, 100), Check.DateOrNull(x.Due), Rate(x.TaxRate), Check.Text(x.Terms), Check.Text(x.ShipTo), Check.Text(x.Note, 2000)];
        long id;
        string no;
        if (x.Id is null)
        {
            no = t.NextNo("sos", "SO", date);
            id = t.Insert("INSERT INTO sos(date,customer_id,customer_po,due,tax_rate,terms,ship_to,note,no,status,created_by,created_at,req_key) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,'draft',$10,$11,$12)", [.. v, no, u.Id, Tx.Now, Stock.KeyOf(x.Key)]);
        }
        else
        {
            id = x.Id.Value;
            var old = GetSo(t, id);
            no = old.S("no");
            if (old.S("status") != "draft") throw new Oops("只有草稿可以修改；已確認的請先退回草稿。", 409);
            if (old.L("version") != x.Version) throw new Oops("這張訂單剛剛被別人改過了，請重新開啟後再修改。", 409);
            t.Exec("UPDATE sos SET date=$1,customer_id=$2,customer_po=$3,due=$4,tax_rate=$5,terms=$6,ship_to=$7,note=$8,version=version+1 WHERE id=$9", [.. v, id]);
            t.Exec("DELETE FROM so_lines WHERE so_id=$1", id);
        }
        SaveLines(t, "so_lines", "so_id", id, lines);
        t.Log(u, x.Id is null ? "新增訂單" : "修改訂單", no, $"{c.S("name")}，{lines.Count} 項");
        return id;
    }

    /// <summary>confirm 確認、draft 退回草稿、cancel 取消、close 提前結案、due 改交期（日期放在 reason）。</summary>
    public static void SoAction(Tx t, User u, long id, string action, string? reason)
    {
        u.Need(u.CanSell, "業務");
        var so = GetSo(t, id);
        var st = so.S("status");
        if (action == "due")
        {
            if (st is not ("ordered" or "partial")) throw new Oops("只有進行中的訂單可以改交期。", 409);
            var due = Check.DateOrNull(reason);
            t.Exec("UPDATE sos SET due=$1,version=version+1 WHERE id=$2", due, id);
            t.Log(u, "修改訂單交期", so.S("no"), $"{so.S("due")} → {due}");
            return;
        }
        var shipped = t.Long("SELECT count(*) FROM docs WHERE so_id=$1 AND voided_at IS NULL", id) > 0;
        var (to, name, ok) = action switch
        {
            "confirm" => ("ordered", "確認訂單", st == "draft"),
            "draft" => ("draft", "訂單退回草稿", st == "ordered" && !shipped),
            "cancel" => ("cancelled", "取消訂單", st is "draft" or "ordered" && !shipped),
            "close" => ("closed", "訂單提前結案", st is "partial" || (st == "ordered" && shipped)),
            _ => throw new Oops("動作不對。"),
        };
        if (!ok) throw new Oops("這張訂單目前的狀態不能這樣做，請重新整理後再看一次。", 409);
        if (action == "draft" && t.Long("SELECT count(*) FROM docs WHERE so_id=$1", id) > 0) throw new Oops("這張訂單有作廢過的出貨單，不能退回草稿。請取消後另開一張。", 409);
        if (action is "draft" or "cancel")
        {
            Finance.NoBills(t, "so_id", id);
            var where = action == "draft" ? "" : " AND w.closed=0";
            if (t.One($"SELECT w.no FROM work_orders w JOIN so_lines l ON l.id=w.so_line_id WHERE l.so_id=$1{where}", id) is { } wo)
                throw new Oops(action == "draft" ? $"已經開了工令 {wo.S("no")}，不能退回草稿。" : $"工令 {wo.S("no")} 還在進行，請先把它結案。");
        }
        t.Exec("UPDATE sos SET status=$1,version=version+1 WHERE id=$2", to, id);
        t.Log(u, name, so.S("no"));
    }

    /// <summary>出貨、退回或作廢之後，依已出數量重算狀態。提前結案的維持結案。</summary>
    internal static void RefreshStatus(Tx t, long id)
    {
        if (GetSo(t, id).S("status") is not ("ordered" or "partial" or "done")) return;
        var s = t.One("SELECT sum(shipped_q) AS got_q,sum(qty_q) AS all_q FROM so_lines WHERE so_id=$1", id)!;
        t.Exec("UPDATE sos SET status=$1,version=version+1 WHERE id=$2", s.D("got_q") == 0 ? "ordered" : s.D("got_q") < s.D("all_q") ? "partial" : "done", id);
    }

    internal static Row GetSo(Tx t, long id) => t.One("SELECT * FROM sos WHERE id=$1", id) ?? throw new Oops("找不到這張訂單。", 404);

    public static List<Row> Sos(Tx t, string? status, string? q)
    {
        var (w, a) = Queries.Search(q, "no||' '||customer||' '||customer_po||' '||note||' '||ifnull(parts,'')");
        if (status == "open") w += " AND status IN ('ordered','partial')";
        else if (status == "overdue") { a = [.. a, Tx.Today]; w += $" AND status IN ('ordered','partial') AND due<${a.Length}"; }
        else if (!string.IsNullOrEmpty(status)) { a = [.. a, status]; w += $" AND status=${a.Length}"; }
        return t.Rows($"SELECT * FROM ({SoSql}) WHERE 1=1{w} ORDER BY id DESC LIMIT 300", a);
    }

    public static Row So(Tx t, long id)
    {
        var r = t.One($"SELECT * FROM ({SoSql}) WHERE id=$1", id) ?? throw new Oops("找不到這張訂單。", 404);
        AddTotals(r, t.Rows("""
            SELECT l.id,l.item_id,l.descr,l.qty_q,l.price_p,l.shipped_q,l.note,i.part_no,i.name,i.spec,i.unit,i.nostock,i.stock_q,
              (SELECT ifnull(sum(x.qty_q),0) FROM doc_lines x JOIN docs d ON d.id=x.doc_id WHERE x.so_line_id=l.id AND d.kind='sale_return' AND d.replace=0 AND d.voided_at IS NULL) AS returned_q,
              (SELECT ifnull(sum(w.machines),0)*1000 FROM work_orders w WHERE w.so_line_id=l.id) AS making_q
            FROM so_lines l JOIN items i ON i.id=l.item_id WHERE l.so_id=$1 ORDER BY l.id
            """, id));
        r["customer_info"] = t.One("SELECT * FROM customers WHERE id=$1", r.L("customer_id"));
        r["docs"] = t.Rows("SELECT id,no,kind,date,ref_no,note,voided_at,replace FROM docs WHERE so_id=$1 ORDER BY id DESC", id);
        r["orders"] = t.Rows($"SELECT * FROM ({Production.ListSql}) WHERE so_id=$1 ORDER BY id", id);
        r["bills"] = Finance.BillsOf(t, "ar", "so_id", id);
        return r;
    }
}
