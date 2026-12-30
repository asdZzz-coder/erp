using Erp.Data;

namespace Erp.Core;

/// <summary>工令的進度、報工、費用與成本。</summary>
public static class Production
{
    /// <summary>沒有設定時預設的工序。</summary>
    public const string DefaultSteps = "設計、備料、機械組裝、電控配線、測試、包裝出貨";

    // 狀態：done 已結案、made 成品全部完工、doing 已經開始、todo 還沒開始
    public const string ListSql = """
        SELECT *,CASE WHEN closed=1 THEN 'done' WHEN product_id IS NOT NULL AND machines>0 AND finished_q>=machines*1000 THEN 'made' WHEN step_on>0 OR touched=1 THEN 'doing' ELSE 'todo' END AS state FROM (
          SELECT w.id,w.no,w.model,w.customer,w.project,w.machines,w.start,w.due,w.closed,w.product_id,w.finished_q,p.part_no AS product_no,w.so_line_id,l.so_id,s.no AS so_no,
            (SELECT count(*) FROM wo_steps x WHERE x.work_order_id=w.id) AS steps,
            (SELECT count(*) FROM wo_steps x WHERE x.work_order_id=w.id AND x.status='done') AS steps_done,
            (SELECT count(*) FROM wo_steps x WHERE x.work_order_id=w.id AND x.status<>'todo') AS step_on,
            (SELECT group_concat(x.name,'、') FROM wo_steps x WHERE x.work_order_id=w.id AND x.status='doing') AS doing,
            EXISTS(SELECT 1 FROM docs d WHERE d.work_order_id=w.id AND d.voided_at IS NULL) OR EXISTS(SELECT 1 FROM labor b WHERE b.work_order_id=w.id AND b.voided_at IS NULL) AS touched
          FROM work_orders w LEFT JOIN items p ON p.id=w.product_id LEFT JOIN so_lines l ON l.id=w.so_line_id LEFT JOIN sos s ON s.id=l.so_id)
        """;

    internal static Row Open(Tx t, long id)
    {
        var w = t.One("SELECT * FROM work_orders WHERE id=$1", id) ?? throw new Oops("找不到這張工令。", 404);
        return w.L("closed") == 0 ? w : throw new Oops($"工令 {w.S("no")} 已經結案。");
    }

    /// <summary>從客戶訂單的一項開工令，成品有 BOM 的自動帶入用料。</summary>
    public static long FromOrder(Tx t, User u, long soLineId, MakeIn x)
    {
        u.Need(u.CanSell || u.CanMake, "開工令");
        var l = t.One("SELECT l.*,s.no,s.status,s.due,c.name AS customer,i.part_no,i.name,i.nostock FROM so_lines l JOIN sos s ON s.id=l.so_id JOIN customers c ON c.id=s.customer_id JOIN items i ON i.id=l.item_id WHERE l.id=$1", soLineId) ?? throw new Oops("找不到這一項。", 404);
        if (l.S("status") is not ("ordered" or "partial")) throw new Oops("訂單要先確認才能開工令。", 409);
        if (x.Qty <= 0 || x.Qty != Math.Truncate(x.Qty)) throw new Oops("工令數量要是大於 0 的整數。");
        var made = t.Long("SELECT ifnull(sum(machines),0) FROM work_orders WHERE so_line_id=$1", soLineId);
        if (made + x.Qty > l.D("qty_q")) throw new Oops($"這一項訂了 {Stock.Fmt(l.D("qty_q"))}，已經開了 {made} 的工令，不能再開 {Stock.Fmt(x.Qty)}。");
        var product = l.L("nostock") == 1 ? (long?)null : l.L("item_id");
        // 開工令的人可能是業務，用系統身分建立，操作紀錄另外記本人
        var id = Master.SaveWorkOrder(t, User.System, new WorkOrderIn(null, x.No, Clip(l.S("part_no")), l.S("customer"), Clip(l.S("descr").Length > 0 ? l.S("descr") : l.S("name")), (int)x.Qty, x.Due ?? l["due"] as string, false, product));
        t.Exec("UPDATE work_orders SET so_line_id=$1 WHERE id=$2", soLineId, id);
        if (x.Explode && product is { } p && Bom.Current(t, p) is { } bom) Bom.Load(t, id, bom, true);
        t.Log(u, "訂單開工令", l.S("no"), t.One("SELECT no FROM work_orders WHERE id=$1", id)!.S("no"));
        return id;
    }

    private static string Clip(string s) => s.Length > 200 ? s[..200] : s;

    // ---------- 工序 ----------

    public static void SaveSteps(Tx t, User u, long wo, List<StepIn>? lines)
    {
        u.Need(u.CanMake, "生管");
        var w = Open(t, wo);
        lines ??= [];
        if (lines.Count > 100) throw new Oops("工序最多 100 個。");
        var old = t.Rows("SELECT id,name FROM wo_steps WHERE work_order_id=$1", wo).ToDictionary(r => r.L("id"), r => r.S("name"));
        var seq = 0;
        foreach (var l in lines)
        {
            var name = Check.Must(l.Name, "工序名稱", 50);
            if (l.Est < 0) throw new Oops("預估工時不能是負數。");
            object?[] v = [++seq, name, Check.DateOrNull(l.Due), Check.Text(l.Person, 50), Num.Q(l.Est)];
            if (l.Id is not { } id) t.Exec("INSERT INTO wo_steps(seq,name,due,person,est_q,work_order_id) VALUES($1,$2,$3,$4,$5,$6)", [.. v, wo]);
            else if (old.Remove(id)) t.Exec("UPDATE wo_steps SET seq=$1,name=$2,due=$3,person=$4,est_q=$5 WHERE id=$6", [.. v, id]);
            else throw new Oops("工序剛剛被別人改過了，請重新開啟後再修改。", 409);
        }
        foreach (var (id, name) in old)
        {
            if (t.Long("SELECT count(*) FROM labor WHERE step_id=$1", id) > 0) throw new Oops($"工序「{name}」已經有報工紀錄，不能刪除。");
            t.Exec("DELETE FROM wo_steps WHERE id=$1", id);
        }
        t.Log(u, "修改工序", w.S("no"), $"{lines.Count} 個");
    }

    /// <summary>現場人員都可以回報工序進度：todo、doing、done。</summary>
    public static void SetStep(Tx t, User u, long stepId, string status)
    {
        if (status is not ("todo" or "doing" or "done")) throw new Oops("動作不對。");
        var s = t.One("SELECT * FROM wo_steps WHERE id=$1", stepId) ?? throw new Oops("找不到這個工序。", 404);
        var w = Open(t, s.L("work_order_id"));
        t.Exec("UPDATE wo_steps SET status=$1,done_at=$2 WHERE id=$3", status, status == "done" ? Tx.Now : null, stepId);
        t.Log(u, "回報工序", w.S("no"), s.S("name") + "：" + status switch { "done" => "完成", "doing" => "進行中", _ => "未開始" });
    }

    // ---------- 報工與費用 ----------

    public static long AddLabor(Tx t, User u, long wo, LaborIn x)
    {
        if (Stock.Existing(t, "labor", x.Key) is { } done) return done;
        var w = Open(t, wo);
        if (Check.Positive(x.Hours, "工時") > 24) throw new Oops("一筆工時不能超過 24 小時，請分天填。");
        if (x.StepId is { } s && t.Long("SELECT count(*) FROM wo_steps WHERE id=$1 AND work_order_id=$2", s, wo) == 0) throw new Oops("這個工序不在這張工令上。");
        var worker = Check.Must(x.Worker, "人員", 50);
        var id = t.Insert("INSERT INTO labor(work_order_id,step_id,date,worker,hours_q,rate_m,note,created_by,created_at,req_key) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10)",
            wo, x.StepId, Check.DocDate(x.Date), worker, Num.Q(x.Hours), Rate(t) is { } r ? Num.M(r) : null, Check.Text(x.Note), u.Id, Tx.Now, Stock.KeyOf(x.Key));
        if (x.StepId is { } step) t.Exec("UPDATE wo_steps SET status='doing' WHERE id=$1 AND status='todo'", step);
        t.Log(u, "報工", w.S("no"), $"{worker} {Stock.Fmt(x.Hours)} 小時");
        return id;
    }

    public static void VoidLabor(Tx t, User u, long id)
    {
        var l = t.One("SELECT * FROM labor WHERE id=$1", id) ?? throw new Oops("找不到這筆報工。", 404);
        u.Need(u.CanMake || l.L("created_by") == u.Id, "刪除別人的報工");
        Void(t, u, "labor", l, "刪除報工", $"{l.S("worker")} {Stock.Fmt(l.D("hours_q"))} 小時");
    }

    public static long AddCost(Tx t, User u, long wo, WoCostIn x)
    {
        u.Need(u.CanSeeCost, "工令費用");
        if (Stock.Existing(t, "wo_costs", x.Key) is { } done) return done;
        var w = Open(t, wo);
        if (x.Amount == 0) throw new Oops("請填金額。");
        var what = Check.Must(x.Descr, "費用說明");
        var id = t.Insert("INSERT INTO wo_costs(work_order_id,date,descr,amount_m,created_by,created_at,req_key) VALUES($1,$2,$3,$4,$5,$6,$7)", wo, Check.DocDate(x.Date), what, Num.M(x.Amount), u.Id, Tx.Now, Stock.KeyOf(x.Key));
        t.Log(u, "新增工令費用", w.S("no"), what);
        return id;
    }

    public static void VoidCost(Tx t, User u, long id)
    {
        u.Need(u.CanSeeCost, "工令費用");
        var c = t.One("SELECT * FROM wo_costs WHERE id=$1", id) ?? throw new Oops("找不到這筆費用。", 404);
        Void(t, u, "wo_costs", c, "刪除工令費用", c.S("descr"));
    }

    private static void Void(Tx t, User u, string table, Row r, string action, string detail)
    {
        if (r["voided_at"] is not null) throw new Oops("這一筆已經刪除了。", 409);
        var w = Open(t, r.L("work_order_id"));
        t.Exec($"UPDATE {table} SET voided_by=$1,voided_at=$2 WHERE id=$3", u.Id, Tx.Now, r.L("id"));
        t.Log(u, action, w.S("no"), detail);
    }

    // ---------- 成本 ----------

    /// <summary>每小時人工成本；還沒設定時是 null。</summary>
    public static decimal? Rate(Tx t) => decimal.TryParse(t.Setting("labor_rate"), System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;

    // $1 是目前的每小時人工成本：報工時還沒設定費率的，用目前的費率算
    private const string CostSql = """
        SELECT w.id,
          (SELECT -ifnull(sum(m.value_m),0) FROM moves m JOIN docs d ON d.id=m.doc_id WHERE d.work_order_id=w.id AND d.kind IN ('issue','return')) AS material_m,
          (SELECT CAST(ifnull(round(sum(b.hours_q*1.0*ifnull(b.rate_m,$1))/1000),0) AS INTEGER) FROM labor b WHERE b.work_order_id=w.id AND b.voided_at IS NULL) AS labor_m,
          (SELECT ifnull(sum(b.hours_q),0) FROM labor b WHERE b.work_order_id=w.id AND b.voided_at IS NULL) AS hours_q,
          (SELECT ifnull(sum(l.value_m),0) FROM po_lines p JOIN doc_lines l ON l.po_line_id=p.id JOIN docs d ON d.id=l.doc_id WHERE p.work_order_id=w.id AND d.voided_at IS NULL) AS outside_m,
          (SELECT ifnull(sum(c.amount_m),0) FROM wo_costs c WHERE c.work_order_id=w.id AND c.voided_at IS NULL) AS other_m
        FROM work_orders w
        """;

    public static Row Cost(Tx t, long wo) => AddTotal(t.One(CostSql + " WHERE w.id=$2", Num.M(Rate(t) ?? 0), wo) ?? throw new Oops("找不到這張工令。", 404));

    private static Row AddTotal(Row r)
    {
        r["total_m"] = r.D("material_m") + r.D("labor_m") + r.D("outside_m") + r.D("other_m");
        return r;
    }

    /// <summary>已經轉進成品庫存的成本。</summary>
    internal static decimal Capitalized(Tx t, long wo) =>
        t.One("SELECT ifnull(sum(m.value_m),0) AS v_m FROM moves m JOIN docs d ON d.id=m.doc_id WHERE d.work_order_id=$1 AND d.kind='finish'", wo)!.D("v_m");

    /// <summary>工令成本與毛利。收入＝訂單單價 × 工令台數（未稅）；沒有連到訂單的只列成本。</summary>
    public static List<Row> Profit(Tx t, string? q, string? state)
    {
        var (w, a) = Queries.Search(q, "no||' '||model||' '||customer||' '||project||' '||ifnull(so_no,'')");
        if (state == "open") w += " AND closed=0"; else if (state == "closed") w += " AND closed=1";
        var rows = t.Rows($"SELECT x.*,l.price_p FROM ({ListSql}) x LEFT JOIN so_lines l ON l.id=x.so_line_id WHERE 1=1{w} ORDER BY x.id DESC LIMIT 300", a);
        foreach (var r in rows)
        {
            foreach (var (k, v) in Cost(t, r.L("id"))) if (k != "id") r[k] = v;
            if (r["price_p"] is null) continue;
            r["income_m"] = Num.Round(r.D("price_p") * r.L("machines"));
            r["profit_m"] = r.D("income_m") - r.D("total_m");
        }
        return rows;
    }

    /// <summary>工令頁面上的用料、工序、報工、外包與費用。</summary>
    public static void AddTo(Tx t, Row r)
    {
        var id = r.L("id");
        r["materials"] = Bom.Materials(t, id);
        r["step_list"] = t.Rows("SELECT s.*,(SELECT ifnull(sum(b.hours_q),0) FROM labor b WHERE b.step_id=s.id AND b.voided_at IS NULL) AS hours_q FROM wo_steps s WHERE s.work_order_id=$1 ORDER BY s.seq", id);
        r["labor"] = t.Rows("SELECT b.id,b.date,b.worker,b.hours_q,b.note,b.created_by,s.name AS step FROM labor b LEFT JOIN wo_steps s ON s.id=b.step_id WHERE b.work_order_id=$1 AND b.voided_at IS NULL ORDER BY b.date DESC,b.id DESC", id);
        r["costs"] = t.Rows("SELECT c.id,c.date,c.descr,c.amount_m FROM wo_costs c WHERE c.work_order_id=$1 AND c.voided_at IS NULL ORDER BY c.date DESC,c.id DESC", id);
        r["outside"] = t.Rows("""
            SELECT p.id,p.no,p.status,p.expected,s.name AS supplier,i.part_no,i.name,l.qty_q,l.received_q,l.note,
              (SELECT ifnull(sum(x.value_m),0) FROM doc_lines x JOIN docs d ON d.id=x.doc_id WHERE x.po_line_id=l.id AND d.voided_at IS NULL) AS value_m
            FROM po_lines l JOIN pos p ON p.id=l.po_id JOIN suppliers s ON s.id=p.supplier_id JOIN items i ON i.id=l.item_id WHERE l.work_order_id=$1 AND p.status<>'cancelled' ORDER BY p.id DESC
            """, id);
        r["cost"] = Cost(t, id);
        // 只有連到訂單的工令才有收入
        if (r.LN("so_line_id") is { } line) r["income_p"] = Num.Round(t.One("SELECT price_p FROM so_lines WHERE id=$1", line)!.D("price_p") * r.L("machines"));
        r["bom_id"] = r.LN("product_id") is { } p ? Bom.Current(t, p) : null;
    }
}
