using Erp.Data;

namespace Erp.Core;

/// <summary>畫面上各種清單與明細。欄位名稱結尾 _m 的是金額，沒有看成本權限的人在送出前會被拿掉。</summary>
public static class Queries
{
    private const string OpenPo = "p.status IN ('ordered','partial')";

    public static Row Home(Tx t) => new()
    {
        ["short"] = t.Long($"SELECT count(*) FROM ({Master.ItemSql}) WHERE {Master.ShortWhere}"),
        ["items"] = t.Long("SELECT count(*) FROM items WHERE active=1"),
        ["total_m"] = t.One("SELECT ifnull(sum(value_m),0) AS v_m FROM items")!["v_m"],
        ["pending"] = t.Long("SELECT count(*) FROM reqs WHERE status='pending'"),
        ["to_order"] = (long)Purchase.OpenReqLines(t).Count,
        ["drafts"] = t.Long("SELECT count(*) FROM pos WHERE status='draft'"),
        ["overdue_n"] = t.Long($"SELECT count(*) FROM pos p WHERE {OpenPo} AND p.expected<$1", Tx.Today),
        ["overdue"] = t.Rows($"SELECT p.id,p.no,p.expected,s.name AS supplier FROM pos p JOIN suppliers s ON s.id=p.supplier_id WHERE {OpenPo} AND p.expected<$1 ORDER BY p.expected LIMIT 20", Tx.Today),
        ["arriving"] = t.Rows($"SELECT p.id,p.no,p.expected,s.name AS supplier FROM pos p JOIN suppliers s ON s.id=p.supplier_id WHERE {OpenPo} AND p.expected BETWEEN $1 AND $2 ORDER BY p.expected LIMIT 20", Tx.Today, DateTime.Now.AddDays(7).ToString("yyyy-MM-dd")),
        ["shorts"] = Short(t, 10),
        ["recent"] = Docs(t, null, null, null, null, 8),
    };

    /// <summary>低於安全庫存、而且在途與請購中加起來還是不夠的物料；need_q 是建議補的量。</summary>
    public static List<Row> Short(Tx t, int limit = 500)
    {
        var rows = t.Rows($"{Master.ItemSql} WHERE {Master.ShortWhere} ORDER BY part_no LIMIT $1", limit);
        foreach (var r in rows) r["need_q"] = r.D("safety_q") - r.D("stock_q") - r.D("incoming_q") - r.D("requested_q");
        return rows;
    }

    public static Row Item(Tx t, long id)
    {
        var r = t.One($"{Master.ItemSql} WHERE id=$1", id) ?? throw new Oops("找不到這項物料。", 404);
        r["moves"] = t.Rows("""
            SELECT m.id,m.ts,m.date,m.qty_q,m.value_m,m.balance_q,m.is_void,d.id AS doc_id,d.no,d.kind,w.no AS work_order,u.display AS user_name
            FROM moves m JOIN docs d ON d.id=m.doc_id LEFT JOIN work_orders w ON w.id=d.work_order_id LEFT JOIN users u ON u.id=CASE WHEN m.is_void=1 THEN d.voided_by ELSE d.created_by END
            WHERE m.item_id=$1 ORDER BY m.id DESC LIMIT 200
            """, id);
        r["buys"] = t.Rows("""
            SELECT p.id,p.no,p.date,p.status,p.expected,s.name AS supplier,l.qty_q,l.received_q,l.price_m
            FROM po_lines l JOIN pos p ON p.id=l.po_id JOIN suppliers s ON s.id=p.supplier_id WHERE l.item_id=$1 ORDER BY p.date DESC,p.id DESC LIMIT 50
            """, id);
        return r;
    }

    public static List<Row> Suppliers(Tx t, string? q, bool inactive)
    {
        var (w, a) = Search(q, "name||' '||tax_id||' '||contact||' '||phone||' '||note");
        return t.Rows($"SELECT * FROM suppliers WHERE {(inactive ? "1=1" : "active=1")}{w} ORDER BY name LIMIT 500", a);
    }

    public static List<Row> WorkOrders(Tx t, string? q, bool closed)
    {
        var (w, a) = Search(q, "no||' '||model||' '||customer||' '||project");
        return t.Rows($"SELECT * FROM work_orders WHERE {(closed ? "1=1" : "closed=0")}{w} ORDER BY closed,due IS NULL,due,no LIMIT 500", a);
    }

    public static Row WorkOrder(Tx t, long id)
    {
        var r = t.One("SELECT * FROM work_orders WHERE id=$1", id) ?? throw new Oops("找不到這張工令。", 404);
        var usage = Master.Usage(t, id);
        r["usage"] = usage;
        r["cost_m"] = usage.Sum(x => x.D("value_m"));
        r["docs"] = t.Rows("SELECT d.id,d.no,d.kind,d.date,d.person,d.note,d.voided_at FROM docs d WHERE d.work_order_id=$1 ORDER BY d.id DESC", id);
        r["reqs"] = t.Rows("SELECT id,no,date,status,note FROM reqs WHERE work_order_id=$1 ORDER BY id DESC", id);
        return r;
    }

    private const string ReqSql = """
        SELECT r.id,r.no,r.date,r.status,r.note,r.reason,r.created_by,r.created_at,r.reviewed_at,u.display AS user_name,v.display AS reviewer,w.no AS work_order,r.work_order_id,
          (SELECT count(*) FROM req_lines l WHERE l.req_id=r.id) AS lines,
          (SELECT count(*) FROM req_lines l WHERE l.req_id=r.id AND EXISTS(SELECT 1 FROM po_lines pl JOIN pos p ON p.id=pl.po_id WHERE pl.req_line_id=l.id AND p.status<>'cancelled')) AS ordered,
          (SELECT group_concat(i.part_no,'、') FROM req_lines l JOIN items i ON i.id=l.item_id WHERE l.req_id=r.id) AS parts
        FROM reqs r JOIN users u ON u.id=r.created_by LEFT JOIN users v ON v.id=r.reviewed_by LEFT JOIN work_orders w ON w.id=r.work_order_id
        """;

    public static List<Row> Reqs(Tx t, string? status, string? q)
    {
        var (w, a) = Search(q, "no||' '||user_name||' '||ifnull(work_order,'')||' '||note||' '||ifnull(parts,'')");
        if (!string.IsNullOrEmpty(status)) { a = [.. a, status]; w += $" AND status=${a.Length}"; }
        return t.Rows($"SELECT * FROM ({ReqSql}) WHERE 1=1{w} ORDER BY id DESC LIMIT 300", a);
    }

    public static Row Req(Tx t, long id)
    {
        var r = t.One($"SELECT * FROM ({ReqSql}) WHERE id=$1", id) ?? throw new Oops("找不到這張請購單。", 404);
        r["rows"] = t.Rows("""
            SELECT l.id,l.qty_q,l.need_date,l.note,i.id AS item_id,i.part_no,i.name,i.spec,i.unit,i.stock_q,
              (SELECT p.no FROM po_lines pl JOIN pos p ON p.id=pl.po_id WHERE pl.req_line_id=l.id AND p.status<>'cancelled') AS po_no,
              (SELECT p.id FROM po_lines pl JOIN pos p ON p.id=pl.po_id WHERE pl.req_line_id=l.id AND p.status<>'cancelled') AS po_id
            FROM req_lines l JOIN items i ON i.id=l.item_id WHERE l.req_id=$1 ORDER BY l.id
            """, id);
        return r;
    }

    // 未稅小計四捨五入到元（和 Purchase.Totals 一致）
    private const string PoSql = """
        SELECT p.id,p.no,p.date,p.expected,p.status,p.note,p.terms,p.tax_rate,p.version,p.supplier_id,s.name AS supplier,u.display AS user_name,p.created_at,
          (SELECT CAST(round(ifnull(sum(l.qty_q*1.0*l.price_m),0)/10000000.0) AS INTEGER)*10000 FROM po_lines l WHERE l.po_id=p.id) AS sub_m,
          (SELECT count(*) FROM po_lines l WHERE l.po_id=p.id) AS lines,
          (SELECT group_concat(i.part_no,'、') FROM po_lines l JOIN items i ON i.id=l.item_id WHERE l.po_id=p.id) AS parts
        FROM pos p JOIN suppliers s ON s.id=p.supplier_id JOIN users u ON u.id=p.created_by
        """;

    public static List<Row> Pos(Tx t, string? status, string? q)
    {
        var (w, a) = Search(q, "no||' '||supplier||' '||note||' '||ifnull(parts,'')");
        if (status == "open") w += " AND status IN ('ordered','partial')";
        else if (status == "overdue") { a = [.. a, Tx.Today]; w += $" AND status IN ('ordered','partial') AND expected<${a.Length}"; }
        else if (!string.IsNullOrEmpty(status)) { a = [.. a, status]; w += $" AND status=${a.Length}"; }
        return t.Rows($"SELECT * FROM ({PoSql}) WHERE 1=1{w} ORDER BY id DESC LIMIT 300", a);
    }

    public static Row Po(Tx t, long id)
    {
        var r = t.One($"SELECT * FROM ({PoSql}) WHERE id=$1", id) ?? throw new Oops("找不到這張採購單。", 404);
        var rows = t.Rows("""
            SELECT l.id,l.item_id,l.qty_q,l.price_m,l.received_q,l.req_line_id,l.note,i.part_no,i.name,i.spec,i.unit,i.stock_q,r.no AS req_no,
              (SELECT ifnull(sum(-x.qty_q),0) FROM doc_lines x JOIN docs d ON d.id=x.doc_id WHERE x.po_line_id=l.id AND d.kind='supplier_return' AND d.replace=0 AND d.voided_at IS NULL) AS returned_q
            FROM po_lines l JOIN items i ON i.id=l.item_id LEFT JOIN req_lines rl ON rl.id=l.req_line_id LEFT JOIN reqs r ON r.id=rl.req_id WHERE l.po_id=$1 ORDER BY l.id
            """, id);
        r["rows"] = rows;
        var (sub, tax, total) = Purchase.Totals(rows.Select(x => (x.D("qty_q"), x.D("price_m"))), r.L("tax_rate"));
        r["sub_m"] = sub;
        r["tax_m"] = tax;
        r["total_m"] = total;
        r["supplier_info"] = t.One("SELECT * FROM suppliers WHERE id=$1", r.L("supplier_id"));
        r["docs"] = t.Rows("SELECT id,no,kind,date,ref_no,note,voided_at,replace FROM docs WHERE po_id=$1 ORDER BY id DESC", id);
        return r;
    }

    private const string DocSql = """
        SELECT d.id,d.no,d.kind,d.date,d.ref_no,d.person,d.note,d.replace,d.created_at,d.voided_at,d.void_reason,d.po_id,p.no AS po_no,s.name AS supplier,
          d.work_order_id,w.no AS work_order,w.model,w.customer,ifnull(u.display,'系統') AS user_name,v.display AS void_user,
          (SELECT count(*) FROM doc_lines l WHERE l.doc_id=d.id) AS lines,
          (SELECT group_concat(i.part_no,'、') FROM doc_lines l JOIN items i ON i.id=l.item_id WHERE l.doc_id=d.id) AS parts
        FROM docs d LEFT JOIN pos p ON p.id=d.po_id LEFT JOIN suppliers s ON s.id=p.supplier_id LEFT JOIN work_orders w ON w.id=d.work_order_id
          LEFT JOIN users u ON u.id=d.created_by LEFT JOIN users v ON v.id=d.voided_by
        """;

    public static List<Row> Docs(Tx t, string? kind, string? q, string? from, string? to, int limit = 300)
    {
        var (w, a) = Search(q, "no||' '||ifnull(work_order,'')||' '||ifnull(po_no,'')||' '||ifnull(supplier,'')||' '||ref_no||' '||person||' '||note||' '||ifnull(parts,'')");
        void Add(string sql, object v) { a = [.. a, v]; w += $" AND {sql}${a.Length}"; }
        if (!string.IsNullOrEmpty(kind)) Add("kind=", kind);
        if (Check.DateOrNull(from) is { } f) Add("date>=", f);
        if (Check.DateOrNull(to) is { } e) Add("date<=", e);
        a = [.. a, limit];
        return t.Rows($"SELECT * FROM ({DocSql}) WHERE 1=1{w} ORDER BY id DESC LIMIT ${a.Length}", a);
    }

    public static Row Doc(Tx t, long id)
    {
        var r = t.One($"SELECT * FROM ({DocSql}) WHERE id=$1", id) ?? throw new Oops("找不到這張單據。", 404);
        r["rows"] = t.Rows("""
            SELECT l.id,l.item_id,l.qty_q,l.rejected_q,l.book_q,l.counted_q,l.value_m,l.note,i.part_no,i.name,i.spec,i.unit,i.location
            FROM doc_lines l JOIN items i ON i.id=l.item_id WHERE l.doc_id=$1 ORDER BY l.id
            """, id);
        return r;
    }

    public static List<Row> Audit(Tx t, string? q)
    {
        var (w, a) = Search(q, "user_name||' '||action||' '||target||' '||detail");
        return t.Rows($"SELECT * FROM audit WHERE 1=1{w} ORDER BY id DESC LIMIT 500", a);
    }

    private static (string Where, object?[] Args) Search(string? q, string fields)
    {
        var words = Master.Words(q).ToArray();
        return (string.Concat(words.Select((_, i) => $" AND instr(lower({fields}),${i + 1})>0")), words);
    }
}
