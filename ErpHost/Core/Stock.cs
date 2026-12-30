using Erp.Data;

namespace Erp.Core;

/// <summary>
/// 會動到庫存的單據：進貨、廠商退貨、出料、退料、盤點、期初、完工入庫、出貨、銷貨退回。過帳後不能修改，寫錯就作廢重開。
/// 成本用移動平均：進貨加上實際金額，出庫依當時的平均成本扣掉。
/// </summary>
public static class Stock
{
    public static readonly Dictionary<string, (string Name, string Prefix)> Kinds = new()
    {
        ["receipt"] = ("進貨", "GR"),
        ["supplier_return"] = ("廠商退貨", "SR"),
        ["issue"] = ("出料", "IS"),
        ["return"] = ("退料", "RT"),
        ["count"] = ("盤點", "CT"),
        ["opening"] = ("期初", "OP"),
        ["finish"] = ("完工入庫", "FG"),
        ["ship"] = ("出貨", "SH"),
        ["sale_return"] = ("銷貨退回", "CR"),
    };

    public static long Post(Tx t, User u, DocIn x)
    {
        var kind = x.Kind ?? "";
        if (!Kinds.TryGetValue(kind, out var k) || kind == "opening") throw new Oops("單據種類不對。");
        u.Need(CanPost(u, kind), "倉管");
        if (Existing(t, "docs", x.Key) is { } done) return done;

        var date = Check.DocDate(x.Date);
        var lines = Check.Lines(x.Lines);
        var note = Check.Text(x.Note, 500);
        long? poId = null, woId = null, soId = null;

        if (kind is "receipt" or "supplier_return")
        {
            var po = t.One("SELECT * FROM pos WHERE id=$1", x.PoId) ?? throw new Oops("請選採購單。");
            if (kind == "receipt" && po.S("status") is not ("ordered" or "partial")) throw new Oops($"採購單 {po.S("no")} 目前不能進貨（還沒下單，或已經到齊、結案、取消）。");
            if (kind == "supplier_return" && x.Replace && po.S("status") is "closed") throw new Oops($"採購單 {po.S("no")} 已經提前結案，補的貨進不來，請改選「不補貨」。");
            poId = po.L("id");
        }
        else if (kind is "ship" or "sale_return")
        {
            var so = t.One("SELECT * FROM sos WHERE id=$1", x.SoId) ?? throw new Oops("請選客戶訂單。");
            if (kind == "ship" && so.S("status") is not ("ordered" or "partial")) throw new Oops($"訂單 {so.S("no")} 目前不能出貨（還沒確認，或已經出完、結案、取消）。");
            if (kind == "sale_return" && x.Replace && so.S("status") is "closed") throw new Oops($"訂單 {so.S("no")} 已經提前結案，不能再補出貨，請改選「不補貨」。");
            soId = so.L("id");
        }
        else if (x.WorkOrderId is not null)
        {
            if (kind == "count") throw new Oops("盤點不用選工令。");
            var wo = t.One("SELECT * FROM work_orders WHERE id=$1", x.WorkOrderId) ?? throw new Oops("找不到這張工令。");
            if (kind is "issue" or "finish" && wo.L("closed") == 1) throw new Oops($"工令 {wo.S("no")} 已經結案，不能再{k.Name}。");
            if (kind == "finish" && (lines.Count != 1 || lines[0].ItemId != wo.LN("product_id"))) throw new Oops("完工入庫的料號要和工令的成品一樣。");
            woId = wo.L("id");
        }
        else if (kind == "return") throw new Oops("退料請選當初出料的工令。");
        else if (kind == "finish") throw new Oops("請選工令。");
        else if (kind == "issue" && note.Length == 0) throw new Oops("沒有選工令的出料，請在備註寫用途。");

        if (kind == "count" && lines.GroupBy(l => l.ItemId).FirstOrDefault(g => g.Count() > 1) is { } dup)
            throw new Oops($"盤點單裡 {Item(t, dup.Key).S("part_no")} 重複了。");

        var no = t.NextNo("docs", k.Prefix, date);
        var doc = t.Insert("INSERT INTO docs(no,kind,date,po_id,work_order_id,replace,ref_no,person,note,created_by,created_at,req_key,so_id) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13)",
            no, kind, date, poId, woId, kind is "supplier_return" or "sale_return" && x.Replace ? 1 : 0, Check.Text(x.RefNo, 100), Check.Text(x.Person, 50), note, u.Id, Tx.Now, KeyOf(x.Key), soId);

        foreach (var l in lines)
        {
            var item = Item(t, l.ItemId);
            if (item.L("nostock") == 1 && kind is "issue" or "return" or "count" or "finish") throw new Oops($"{item.S("part_no")} 設定為不計庫存，不能{k.Name}。");
            switch (kind)
            {
                case "receipt": Receive(t, doc, poId!.Value, item, l); break;
                case "supplier_return": SendBack(t, doc, poId!.Value, item, l, x.Replace); break;
                case "issue": Move(t, doc, date, item, -Check.Positive(l.Qty), null, l.Note); break;
                case "return":
                    Check.Positive(l.Qty);
                    var used = Master.Usage(t, woId!.Value).FirstOrDefault(r => r.L("item_id") == l.ItemId);
                    if (used is null || used.D("qty_q") < l.Qty)
                        throw new Oops($"{item.S("part_no")} 這張工令只出了 {Fmt(used?.D("qty_q") ?? 0)}，不能退 {Fmt(l.Qty)}。");
                    // 依這張工令出料時的平均成本退回，工令成本才會剛好沖掉
                    var back = l.Qty == used.D("qty_q") ? used.D("value_m") : Num.Round(used.D("value_m") * l.Qty / used.D("qty_q"));
                    Move(t, doc, date, item, l.Qty, Math.Max(0, back), l.Note);
                    break;
                case "count": Count(t, doc, date, item, l); break;
                case "ship": Ship(t, doc, date, soId!.Value, item, l); break;
                case "sale_return": TakeBack(t, doc, date, soId!.Value, item, l, x.Replace); break;
                case "finish": Finish(t, doc, date, woId!.Value, item, l); break;
            }
        }
        if (poId is not null) Purchase.RefreshStatus(t, poId.Value);
        if (soId is not null) Sales.RefreshStatus(t, soId.Value);
        t.Log(u, "過帳" + k.Name, no, $"{lines.Count} 項");
        return doc;
    }

    /// <summary>完工入庫由生管或倉管做，其他都是倉管。</summary>
    private static bool CanPost(User u, string kind) => u.CanStock || (kind == "finish" && u.CanMake);

    private static void Ship(Tx t, long doc, string date, long soId, Row item, DocLineIn l)
    {
        Check.Positive(l.Qty);
        var sl = SoLine(t, soId, item, l);
        var left = sl.D("qty_q") - sl.D("shipped_q");
        if (l.Qty > left) throw new Oops($"{item.S("part_no")} 這張訂單只剩 {Fmt(left)} 還沒出，不能出 {Fmt(l.Qty)}。");
        t.Exec("UPDATE so_lines SET shipped_q=shipped_q+$1 WHERE id=$2", Num.Q(l.Qty), sl.L("id"));
        Move(t, doc, date, item, -l.Qty, null, l.Note, soLine: sl.L("id"));
    }

    private static void TakeBack(Tx t, long doc, string date, long soId, Row item, DocLineIn l, bool replace)
    {
        Check.Positive(l.Qty);
        var sl = SoLine(t, soId, item, l);
        var max = sl.D("shipped_q") - Returned(t, "so_line_id", sl.L("id"));
        if (l.Qty > max) throw new Oops($"{item.S("part_no")} 這張訂單只剩 {Fmt(max)} 可以退，不能退 {Fmt(l.Qty)}。");
        if (replace) t.Exec("UPDATE so_lines SET shipped_q=shipped_q-$1 WHERE id=$2", Num.Q(l.Qty), sl.L("id"));
        // 依出貨時的成本退回（扣掉之前已經退的）
        var o = t.One("SELECT -ifnull(sum(l.qty_q),0) AS n_q,-ifnull(sum(l.value_m),0) AS v_m FROM doc_lines l JOIN docs d ON d.id=l.doc_id WHERE l.so_line_id=$1 AND d.voided_at IS NULL", sl.L("id"))!;
        var value = o.D("n_q") > 0 ? Math.Max(0, l.Qty == o.D("n_q") ? o.D("v_m") : Num.Round(o.D("v_m") * l.Qty / o.D("n_q"))) : 0;
        Move(t, doc, date, item, l.Qty, value, l.Note, soLine: sl.L("id"));
    }

    /// <summary>完工入庫：把這張工令到目前為止的成本，依台數分攤到成品庫存。</summary>
    private static void Finish(Tx t, long doc, string date, long woId, Row item, DocLineIn l)
    {
        Check.Positive(l.Qty);
        var wo = t.One("SELECT * FROM work_orders WHERE id=$1", woId)!;
        var left = wo.L("machines") - wo.D("finished_q");
        if (l.Qty > left) throw new Oops($"工令 {wo.S("no")} 只剩 {Fmt(left)} 台還沒完工，不能入庫 {Fmt(l.Qty)}。");
        var open = Production.Cost(t, woId).D("total_m") - Production.Capitalized(t, woId);
        Move(t, doc, date, item, l.Qty, Math.Max(0, l.Qty == left ? open : Num.Round(open * l.Qty / left)), l.Note);
        t.Exec("UPDATE work_orders SET finished_q=finished_q+$1 WHERE id=$2", Num.Q(l.Qty), woId);
    }

    /// <summary>不補貨的退貨數量。這種退貨不會改「已到／已出數量」，要另外扣掉，才不會同一批貨退兩次。</summary>
    private static decimal Returned(Tx t, string column, long lineId) =>
        t.One($"SELECT ifnull(sum(abs(l.qty_q)),0) AS n_q FROM doc_lines l JOIN docs d ON d.id=l.doc_id WHERE l.{column}=$1 AND d.kind IN ('supplier_return','sale_return') AND d.replace=0 AND d.voided_at IS NULL", lineId)!.D("n_q");

    private static Row SoLine(Tx t, long soId, Row item, DocLineIn l) =>
        t.One("SELECT * FROM so_lines WHERE id=$1 AND so_id=$2 AND item_id=$3", l.SoLineId, soId, item.L("id")) ?? throw new Oops($"{item.S("part_no")} 不在這張訂單上。");

    private static void Receive(Tx t, long doc, long poId, Row item, DocLineIn l)
    {
        if (l.Qty < 0 || l.Rejected < 0) throw new Oops("數量不能是負數。");
        if (l.Qty == 0 && l.Rejected == 0) throw new Oops($"{item.S("part_no")} 的合格與退回數量都是 0，請填數量或移除這一項。");
        var pl = PoLine(t, poId, item, l);
        var left = pl.D("qty_q") - pl.D("received_q");
        if (l.Qty > left) throw new Oops($"{item.S("part_no")} 只剩 {Fmt(left)} 還沒到，不能進 {Fmt(l.Qty)}。多送的請另開採購單。");
        t.Exec("UPDATE po_lines SET received_q=received_q+$1 WHERE id=$2", Num.Q(l.Qty), pl.L("id"));
        Move(t, doc, DateOf(t, doc), item, l.Qty, Num.Round(l.Qty * pl.D("price_m")), l.Note, pl.L("id"), l.Rejected);
        if (l.Qty > 0) t.Exec("UPDATE items SET last_cost_m=$1 WHERE id=$2", Num.M(pl.D("price_m")), item.L("id"));
    }

    private static void SendBack(Tx t, long doc, long poId, Row item, DocLineIn l, bool replace)
    {
        Check.Positive(l.Qty);
        var pl = PoLine(t, poId, item, l);
        var max = pl.D("received_q") - Returned(t, "po_line_id", pl.L("id"));
        if (l.Qty > max) throw new Oops($"{item.S("part_no")} 這張採購單只剩 {Fmt(max)} 可以退，不能退 {Fmt(l.Qty)}。");
        if (replace) t.Exec("UPDATE po_lines SET received_q=received_q-$1 WHERE id=$2", Num.Q(l.Qty), pl.L("id"));
        // 不計庫存的（加工費）沒有平均成本，依採購單價沖回
        Move(t, doc, DateOf(t, doc), item, -l.Qty, item.L("nostock") == 1 ? -Num.Round(l.Qty * pl.D("price_m")) : null, l.Note, pl.L("id"));
    }

    private static void Count(Tx t, long doc, string date, Row item, DocLineIn l)
    {
        if (l.Qty < 0) throw new Oops("盤點數量不能是負數。");
        var now = item.D("stock_q");
        if (l.Book is { } book && book != now)
            throw new Oops($"{item.S("part_no")} 在盤點期間有進出（帳上從 {Fmt(book)} 變成 {Fmt(now)}），請重新確認數量。", 409);
        var diff = l.Qty - now;
        Move(t, doc, date, item, diff, diff > 0 ? Num.Round(diff * UnitCost(item)) : null, l.Note, counted: l.Qty);
    }

    /// <summary>匯入時的期初庫存；只能用在還沒有任何異動的物料。</summary>
    public static long Opening(Tx t, User u, string date, List<(long ItemId, decimal Qty, decimal Price)> lines)
    {
        var no = t.NextNo("docs", "OP", date);
        var doc = t.Insert("INSERT INTO docs(no,kind,date,note,created_by,created_at) VALUES($1,'opening',$2,'Excel 匯入期初庫存',$3,$4)", no, date, u.Id == 0 ? null : u.Id, Tx.Now);
        foreach (var (id, qty, price) in lines)
        {
            var item = Item(t, id);
            if (t.Long("SELECT count(*) FROM moves WHERE item_id=$1", id) > 0) throw new Oops($"{item.S("part_no")} 已經有庫存異動，不能再匯入期初數量，請改用盤點。");
            Move(t, doc, date, item, Check.Positive(qty), Num.Round(qty * price), "");
            t.Exec("UPDATE items SET last_cost_m=$1 WHERE id=$2", Num.M(price), id);
        }
        t.Log(u, "過帳期初", no, $"{lines.Count} 項");
        return doc;
    }

    /// <summary>作廢：每一筆異動再記一筆相反的，原本的單據和紀錄都留著。</summary>
    public static void Void(Tx t, User u, long docId, string? reason)
    {
        var doc = t.One("SELECT * FROM docs WHERE id=$1", docId) ?? throw new Oops("找不到這張單據。", 404);
        u.Need(CanPost(u, doc.S("kind")), "倉管");
        if (doc["voided_at"] is not null) throw new Oops("這張單據已經作廢了。", 409);
        var why = Check.Must(reason, "作廢原因", 200);
        var kind = doc.S("kind");
        if (t.One("SELECT b.no FROM bill_lines bl JOIN bills b ON b.id=bl.bill_id JOIN doc_lines l ON l.id=bl.doc_line_id WHERE l.doc_id=$1 AND b.voided_at IS NULL", docId) is { } billed)
            throw new Oops($"這張單據已經列入帳單 {billed.S("no")}，請先作廢那張帳單。");

        foreach (var l in t.Rows("SELECT * FROM doc_lines WHERE doc_id=$1 ORDER BY id DESC", docId))
        {
            var item = Item(t, l.L("item_id"));
            var qty = l.D("qty_q");
            if (l.LN("po_line_id") is { } plId && (kind == "receipt" || doc.L("replace") == 1))
            {
                var pl = t.One("SELECT * FROM po_lines WHERE id=$1", plId)!;
                var after = pl.D("received_q") - qty;
                if (after < 0) throw new Oops($"{item.S("part_no")} 之後有退貨給廠商，請先作廢那張退貨單。");
                if (after > pl.D("qty_q")) throw new Oops($"{item.S("part_no")} 補的貨已經進來了，請先作廢後來的進貨單。");
                if (after < Returned(t, "po_line_id", plId)) throw new Oops($"{item.S("part_no")} 之後有退貨給廠商，請先作廢那張退貨單。");
                t.Exec("UPDATE po_lines SET received_q=$1 WHERE id=$2", Num.Q(after), plId);
            }
            // 出貨的 qty 是負的：作廢出貨會減少已出數量，作廢會補貨的退回則加回來
            if (l.LN("so_line_id") is { } slId && (kind == "ship" || doc.L("replace") == 1))
            {
                var sl = t.One("SELECT * FROM so_lines WHERE id=$1", slId)!;
                var after = sl.D("shipped_q") + qty;
                if (after < 0 || after < Returned(t, "so_line_id", slId)) throw new Oops($"{item.S("part_no")} 之後有客戶退回，請先作廢那張退回單。");
                if (after > sl.D("qty_q")) throw new Oops($"{item.S("part_no")} 已經補出貨了，請先作廢後來的出貨單。");
                t.Exec("UPDATE so_lines SET shipped_q=$1 WHERE id=$2", Num.Q(after), slId);
            }
            if (kind == "finish") t.Exec("UPDATE work_orders SET finished_q=finished_q-$1 WHERE id=$2", Num.Q(qty), doc.L("work_order_id"));
            if (qty != 0 && item.L("nostock") == 0) Apply(t, docId, l.L("id"), Tx.Today, item, -qty, -l.D("value_m"), true);
        }
        t.Exec("UPDATE docs SET voided_by=$1,voided_at=$2,void_reason=$3 WHERE id=$4", u.Id, Tx.Now, why, docId);

        if (kind == "issue" && doc.LN("work_order_id") is { } wo && Master.Usage(t, wo).FirstOrDefault(r => r.D("qty_q") < 0) is { } neg)
            throw new Oops($"{neg.S("part_no")} 之後有退料，請先作廢那張退料單。");
        if (doc.LN("po_id") is { } po) Purchase.RefreshStatus(t, po);
        if (doc.LN("so_id") is { } so) Sales.RefreshStatus(t, so);
        t.Log(u, "作廢" + Kinds[kind].Name, doc.S("no"), why);
    }

    // ---------- 記帳 ----------

    private static void Move(Tx t, long doc, string date, Row item, decimal qty, decimal? value, string? note, long? poLine = null, decimal rejected = 0, decimal? counted = null, long? soLine = null)
    {
        var line = t.Insert("INSERT INTO doc_lines(doc_id,item_id,po_line_id,qty_q,rejected_q,book_q,counted_q,note,so_line_id) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9)",
            doc, item.L("id"), poLine, Num.Q(qty), Num.Q(rejected), counted is null ? null : Num.Q(item.D("stock_q")), counted is null ? null : Num.Q(counted.Value), Check.Text(note), soLine);
        if (qty == 0) return;
        // 不計庫存的項目（加工費、維修費）只記金額，不動庫存
        var v = item.L("nostock") == 1 ? value ?? 0 : Apply(t, doc, line, date, item, qty, value, false);
        t.Exec("UPDATE doc_lines SET value_m=$1 WHERE id=$2", Num.M(v), line);
    }

    /// <summary>更新庫存並記一筆異動。value 是 null 時依平均成本計算。回傳實際記的金額。</summary>
    private static decimal Apply(Tx t, long doc, long line, string date, Row stale, decimal qty, decimal? value, bool isVoid)
    {
        // 同一張單可能有兩列同一個料，每次都重讀目前的庫存
        var item = Item(t, stale.L("id"));
        decimal stock = item.D("stock_q"), total = item.D("value_m");
        var newStock = stock + qty;
        if (newStock < 0)
            throw new Oops($"庫存不足：{item.S("part_no")} {item.S("name")} 目前 {Fmt(stock)} {item.S("unit")}，需要 {Fmt(-qty)}。", 409);

        var v = value ?? Num.Round(total * qty / stock);
        if (newStock == 0) v = -total;           // 出完時金額一起歸零，不留尾差
        else if (total + v < 0) v = -total;      // 作廢較貴的進貨、但部分已依平均成本出掉
        t.Exec("UPDATE items SET stock_q=$1,value_m=$2 WHERE id=$3", Num.Q(newStock), Num.M(total + v), item.L("id"));
        t.Exec("INSERT INTO moves(ts,date,doc_id,line_id,item_id,qty_q,value_m,balance_q,balance_m,is_void) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10)",
            Tx.Now, date, doc, line, item.L("id"), Num.Q(qty), Num.M(v), Num.Q(newStock), Num.M(total + v), isVoid ? 1 : 0);
        return v;
    }

    private static decimal UnitCost(Row item) => item.D("stock_q") > 0 ? item.D("value_m") / item.D("stock_q") : item.D("last_cost_m");

    internal static Row Item(Tx t, long id) => t.One("SELECT * FROM items WHERE id=$1", id) ?? throw new Oops("找不到物料，可能已經被刪除。");

    private static Row PoLine(Tx t, long poId, Row item, DocLineIn l) =>
        t.One("SELECT * FROM po_lines WHERE id=$1 AND po_id=$2 AND item_id=$3", l.PoLineId, poId, item.L("id")) ?? throw new Oops($"{item.S("part_no")} 不在這張採購單上。");

    private static string DateOf(Tx t, long doc) => t.One("SELECT date FROM docs WHERE id=$1", doc)!.S("date");

    internal static string Fmt(decimal d) => d.ToString("0.###");

    internal static string? KeyOf(string? key) => string.IsNullOrWhiteSpace(key) ? null : Check.Text(key, 64);

    /// <summary>同一張表單重送：回傳已經建立的那一張。</summary>
    internal static long? Existing(Tx t, string table, string? key) =>
        KeyOf(key) is { } k ? t.One($"SELECT id FROM {table} WHERE req_key=$1", k)?.L("id") : null;
}
