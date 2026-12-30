using Erp.Data;

namespace Erp.Core;

/// <summary>請購與採購單。</summary>
public static class Purchase
{
    // ---------- 請購 ----------

    public static long SaveReq(Tx t, User u, ReqIn x)
    {
        if (Stock.Existing(t, "reqs", x.Key) is { } done) return done;
        var lines = Check.Lines(x.Lines);
        var date = Check.DocDate(x.Date);
        if (x.WorkOrderId is { } wo && t.One("SELECT id FROM work_orders WHERE id=$1", wo) is null) throw new Oops("找不到這張工令。");
        var no = t.NextNo("reqs", "PR", date);
        var id = t.Insert("INSERT INTO reqs(no,date,work_order_id,status,note,created_by,created_at,req_key) VALUES($1,$2,$3,'pending',$4,$5,$6,$7)",
            no, date, x.WorkOrderId, Check.Text(x.Note, 500), u.Id, Tx.Now, Stock.KeyOf(x.Key));
        foreach (var l in lines)
        {
            Active(t, l.ItemId);
            t.Exec("INSERT INTO req_lines(req_id,item_id,qty_q,need_date,note) VALUES($1,$2,$3,$4,$5)",
                id, l.ItemId, Num.Q(Check.Positive(l.Qty)), Check.DateOrNull(l.NeedDate), Check.Text(l.Note));
        }
        t.Log(u, "新增請購", no, $"{lines.Count} 項");
        return id;
    }

    /// <summary>approve 核准、reject 駁回、cancel 取消（開單的人或採購）。</summary>
    public static void ReviewReq(Tx t, User u, long id, string action, string? reason)
    {
        var r = t.One("SELECT * FROM reqs WHERE id=$1", id) ?? throw new Oops("找不到這張請購單。", 404);
        if (action == "cancel")
        {
            u.Need(u.CanBuy || r.L("created_by") == u.Id, "取消別人的請購單");
            if (r.S("status") is not ("pending" or "approved")) throw new Oops("這張請購單已經處理過了。", 409);
            if (t.Long("SELECT count(*) FROM req_lines l JOIN po_lines pl ON pl.req_line_id=l.id JOIN pos p ON p.id=pl.po_id WHERE l.req_id=$1 AND p.status<>'cancelled'", id) > 0)
                throw new Oops("已經轉成採購單，不能取消。");
        }
        else
        {
            u.Need(u.CanBuy, "核准請購");
            if (r.S("status") != "pending") throw new Oops("這張請購單已經處理過了。", 409);
        }
        var (status, name) = action switch
        {
            "approve" => ("approved", "核准請購"),
            "reject" => ("rejected", "駁回請購"),
            "cancel" => ("cancelled", "取消請購"),
            _ => throw new Oops("動作不對。"),
        };
        var why = action == "reject" ? Check.Must(reason, "駁回原因", 200) : Check.Text(reason);
        t.Exec("UPDATE reqs SET status=$1,reviewed_by=$2,reviewed_at=$3,reason=$4 WHERE id=$5", status, u.Id, Tx.Now, why, id);
        t.Log(u, name, r.S("no"), why);
    }

    /// <summary>已核准、還沒轉成採購單的請購項目。</summary>
    public static List<Row> OpenReqLines(Tx t) => t.Rows("""
        SELECT l.id,l.item_id,l.qty_q,l.need_date,l.note,r.no,r.date,w.no AS work_order,i.part_no,i.name,i.spec,i.unit,i.last_cost_m,i.nostock,r.work_order_id,i.supplier_id,s.name AS supplier
        FROM req_lines l JOIN reqs r ON r.id=l.req_id JOIN items i ON i.id=l.item_id LEFT JOIN work_orders w ON w.id=r.work_order_id LEFT JOIN suppliers s ON s.id=i.supplier_id
        WHERE r.status='approved' AND NOT EXISTS(SELECT 1 FROM po_lines pl JOIN pos p ON p.id=pl.po_id WHERE pl.req_line_id=l.id AND p.status<>'cancelled')
        ORDER BY l.need_date IS NULL,l.need_date,l.id
        """);

    // ---------- 採購單 ----------

    public static long SavePo(Tx t, User u, PoIn x)
    {
        u.Need(u.CanBuy, "採購");
        if (x.Id is null && Stock.Existing(t, "pos", x.Key) is { } done) return done;
        var lines = Check.Lines(x.Lines);
        var date = Check.DocDate(x.Date);
        var expected = Check.DateOrNull(x.Expected);
        if (expected is not null && string.CompareOrdinal(expected, date) < 0) throw new Oops("預計到貨不能比採購日期早。");
        if (x.TaxRate is not (0 or 5)) throw new Oops("稅率只能是 5% 或 0%。");
        var sup = t.One("SELECT * FROM suppliers WHERE id=$1", x.SupplierId) ?? throw new Oops("請選廠商。");
        if (sup.L("active") == 0) throw new Oops($"廠商「{sup.S("name")}」已經停用。");

        long id;
        string no;
        if (x.Id is null)
        {
            no = t.NextNo("pos", "PO", date);
            id = t.Insert("INSERT INTO pos(no,date,supplier_id,expected,tax_rate,status,terms,note,created_by,created_at,req_key) VALUES($1,$2,$3,$4,$5,'draft',$6,$7,$8,$9,$10)",
                no, date, x.SupplierId, expected, x.TaxRate, Check.Text(x.Terms), Check.Text(x.Note, 500), u.Id, Tx.Now, Stock.KeyOf(x.Key));
        }
        else
        {
            id = x.Id.Value;
            var old = Get(t, id);
            no = old.S("no");
            if (old.S("status") != "draft") throw new Oops("只有草稿可以修改；已下單的請先退回草稿。", 409);
            if (old.L("version") != x.Version) throw new Oops("這張採購單剛剛被別人改過了，請重新開啟後再修改。", 409);
            t.Exec("UPDATE pos SET date=$1,supplier_id=$2,expected=$3,tax_rate=$4,terms=$5,note=$6,version=version+1 WHERE id=$7",
                date, x.SupplierId, expected, x.TaxRate, Check.Text(x.Terms), Check.Text(x.Note, 500), id);
            t.Exec("DELETE FROM po_lines WHERE po_id=$1", id);
        }

        var open = OpenReqLines(t).ToDictionary(r => r.L("id"), r => r.L("item_id"));
        foreach (var l in lines)
        {
            var item = Active(t, l.ItemId);
            if (l.Price < 0) throw new Oops("單價不能是負數。");
            // Remove：同一張採購單裡也不能把同一筆請購帶入兩次
            if (l.ReqLineId is { } rl && (!open.Remove(rl, out var itemId) || itemId != l.ItemId))
                throw new Oops($"{item.S("part_no")} 的請購項目已經轉到別的採購單了。", 409);
            if (l.WorkOrderId is { } wo)
            {
                if (item.L("nostock") == 0) throw new Oops($"{item.S("part_no")} 會進庫存，成本在出料時才算進工令，這裡不用選工令。");
                var w = t.One("SELECT no,closed FROM work_orders WHERE id=$1", wo) ?? throw new Oops("找不到這張工令。");
                if (w.L("closed") == 1) throw new Oops($"工令 {w.S("no")} 已經結案。");
            }
            t.Exec("INSERT INTO po_lines(po_id,item_id,qty_q,price_m,req_line_id,note,work_order_id) VALUES($1,$2,$3,$4,$5,$6,$7)",
                id, l.ItemId, Num.Q(Check.Positive(l.Qty)), Num.M(l.Price), l.ReqLineId, Check.Text(l.Note), l.WorkOrderId);
        }
        t.Log(u, x.Id is null ? "新增採購單" : "修改採購單", no, $"{sup.S("name")}，{lines.Count} 項");
        return id;
    }

    /// <summary>order 下單、draft 退回草稿、cancel 取消、close 提前結案（剩下的不等了）。</summary>
    public static void SetStatus(Tx t, User u, long id, string action)
    {
        u.Need(u.CanBuy, "採購");
        var po = Get(t, id);
        var st = po.S("status");
        var touched = t.Long("SELECT count(*) FROM docs WHERE po_id=$1 AND voided_at IS NULL", id) > 0;
        var (to, name, ok) = action switch
        {
            "order" => ("ordered", "下單", st == "draft"),
            "draft" => ("draft", "退回草稿", st == "ordered" && !touched),
            "cancel" => ("cancelled", "取消採購單", st is "draft" or "ordered" && !touched),
            "close" => ("closed", "提前結案", st is "partial" || (st == "ordered" && touched)),
            _ => throw new Oops("動作不對。"),
        };
        if (!ok) throw new Oops("這張採購單目前的狀態不能這樣做，請重新整理後再看一次。", 409);
        // 作廢的進貨單還連著原本的明細，退回草稿重改會對不起來
        if (action == "draft" && t.Long("SELECT count(*) FROM docs WHERE po_id=$1", id) > 0) throw new Oops("這張採購單有作廢過的進貨單，不能退回草稿。請取消後另開一張。", 409);
        if (action is "draft" or "cancel") Finance.NoBills(t, "po_id", id);
        t.Exec("UPDATE pos SET status=$1,version=version+1 WHERE id=$2", to, id);
        t.Log(u, name, po.S("no"));
    }

    /// <summary>進貨、退貨或作廢之後，依到貨數量重算狀態。提前結案的維持結案。</summary>
    internal static void RefreshStatus(Tx t, long id)
    {
        if (Get(t, id).S("status") is not ("ordered" or "partial" or "done")) return;
        var s = t.One("SELECT sum(received_q) AS got_q,sum(qty_q) AS all_q FROM po_lines WHERE po_id=$1", id)!;
        var status = s.D("got_q") == 0 ? "ordered" : s.D("got_q") < s.D("all_q") ? "partial" : "done";
        t.Exec("UPDATE pos SET status=$1,version=version+1 WHERE id=$2", status, id);
    }

    /// <summary>未稅小計四捨五入到元，再算稅額。</summary>
    public static (decimal Sub, decimal Tax, decimal Total) Totals(IEnumerable<(decimal Qty, decimal Price)> lines, long taxRate)
    {
        var sub = Math.Round(lines.Sum(l => l.Qty * l.Price), 0, MidpointRounding.AwayFromZero);
        var tax = Math.Round(sub * taxRate / 100m, 0, MidpointRounding.AwayFromZero);
        return (sub, tax, sub + tax);
    }

    internal static Row Get(Tx t, long id) => t.One("SELECT * FROM pos WHERE id=$1", id) ?? throw new Oops("找不到這張採購單。", 404);

    internal static Row Active(Tx t, long itemId)
    {
        var i = Stock.Item(t, itemId);
        return i.L("active") == 1 ? i : throw new Oops($"物料 {i.S("part_no")} 已經停用。");
    }
}
