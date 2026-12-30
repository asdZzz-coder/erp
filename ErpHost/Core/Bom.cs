using Erp.Data;

namespace Erp.Core;

/// <summary>BOM 用料表與缺料計算（MRP）。</summary>
public static class Bom
{
    // ---------- 用料表 ----------

    private const string Sql = """
        SELECT b.id,b.product_id,i.part_no,i.name,i.spec,i.unit,b.rev,b.is_current,b.note,b.version,b.updated_at,u.display AS user_name,(SELECT count(*) FROM bom_lines l WHERE l.bom_id=b.id) AS lines
        FROM boms b JOIN items i ON i.id=b.product_id JOIN users u ON u.id=b.updated_by
        """;

    public static List<Row> List(Tx t, string? q, bool old)
    {
        var (w, a) = Queries.Search(q, "part_no||' '||name||' '||spec||' '||rev||' '||note");
        return t.Rows($"SELECT * FROM ({Sql}) WHERE {(old ? "1=1" : "is_current=1")}{w} ORDER BY part_no COLLATE NOCASE,is_current DESC,id DESC LIMIT 300", a);
    }

    public static Row Get(Tx t, long id)
    {
        var r = t.One($"SELECT * FROM ({Sql}) WHERE id=$1", id) ?? throw new Oops("找不到這份 BOM。", 404);
        r["rows"] = Lines(t, "bom_lines", "bom_id", id);
        r["revs"] = t.Rows("SELECT id,rev,is_current,updated_at FROM boms WHERE product_id=$1 ORDER BY id DESC", r.L("product_id"));
        var tree = new List<Row>();
        r["cost_m"] = Tree(t, CurrentLines(t), LinesOf(t, id), 1, 1, tree);
        r["tree"] = tree;
        return r;
    }

    private static List<Row> Lines(Tx t, string table, string parent, long id) => t.Rows($"""
        SELECT l.id,l.item_id,l.qty_q,l.alt_id,l.note,i.part_no,i.name,i.spec,i.unit,i.stock_q,a.part_no AS alt_no,a.stock_q AS alt_stock_q,
          (SELECT b.id FROM boms b WHERE b.product_id=l.item_id AND b.is_current=1) AS bom_id
        FROM {table} l JOIN items i ON i.id=l.item_id LEFT JOIN items a ON a.id=l.alt_id WHERE l.{parent}=$1 ORDER BY l.id
        """, id);

    /// <summary>展開所有階層；回傳這一層的估計材料成本（依目前平均成本，沒有庫存的用最近進價）。</summary>
    private static decimal Tree(Tx t, ILookup<long, Part> boms, IEnumerable<Part> lines, decimal times, int level, List<Row> into)
    {
        decimal sum = 0;
        foreach (var l in lines)
        {
            if (into.Count >= 5000 || level > 20) throw new Oops("BOM 階層太多，請檢查是不是設定錯了。");
            var i = Stock.Item(t, l.Item);
            var row = new Row { ["level"] = level, ["item_id"] = l.Item, ["part_no"] = i.S("part_no"), ["name"] = i.S("name"), ["spec"] = i.S("spec"), ["unit"] = i.S("unit"), ["qty_q"] = l.Qty * times };
            into.Add(row);
            var cost = boms.Contains(l.Item) ? Tree(t, boms, boms[l.Item], l.Qty * times, level + 1, into) : Num.Round(l.Qty * times * (i.D("stock_q") > 0 ? i.D("value_m") / i.D("stock_q") : i.D("last_cost_m")));
            row["cost_m"] = cost;
            sum += cost;
        }
        return sum;
    }

    public static long Save(Tx t, User u, BomIn x)
    {
        u.Need(u.CanMake, "生管");
        var lines = Check.Lines(x.Lines);
        var product = Purchase.Active(t, x.ProductId);
        if (product.L("nostock") == 1) throw new Oops($"{product.S("part_no")} 設定為不計庫存，不能建立 BOM。");
        var rev = Check.Must(x.Rev, "版本", 20);
        return Master.Unique($"{product.S("part_no")} 已經有版本「{rev}」了。", () =>
        {
            long id;
            // 第一份自動當成使用中的版本
            var current = x.Current || Current(t, x.ProductId) is null;
            if (x.Id is null)
                id = t.Insert("INSERT INTO boms(product_id,rev,note,updated_by,updated_at) VALUES($1,$2,$3,$4,$5)", x.ProductId, rev, Check.Text(x.Note, 500), u.Id, Tx.Now);
            else
            {
                id = x.Id.Value;
                var old = t.One("SELECT * FROM boms WHERE id=$1", id) ?? throw new Oops("找不到這份 BOM。", 404);
                if (old.L("version") != x.Version) throw new Oops("這份 BOM 剛剛被別人改過了，請重新開啟後再修改。", 409);
                if (old.L("product_id") != x.ProductId) throw new Oops("不能改 BOM 的成品料號，請另外新增。");
                if (old.L("is_current") == 1) current = true; // 要換版本請把另一版設成使用中
                t.Exec("UPDATE boms SET rev=$1,note=$2,updated_by=$3,updated_at=$4,version=version+1 WHERE id=$5", rev, Check.Text(x.Note, 500), u.Id, Tx.Now, id);
                t.Exec("DELETE FROM bom_lines WHERE bom_id=$1", id);
            }
            SaveParts(t, "bom_lines", "bom_id", id, lines);
            if (current) SetCurrent(t, x.ProductId, id);
            NoLoop(t, x.ProductId, id);
            t.Log(u, x.Id is null ? "新增 BOM" : "修改 BOM", $"{product.S("part_no")} {rev}", $"{lines.Count} 項");
            return id;
        });
    }

    public static void Use(Tx t, User u, long id)
    {
        u.Need(u.CanMake, "生管");
        var b = t.One($"SELECT * FROM ({Sql}) WHERE id=$1", id) ?? throw new Oops("找不到這份 BOM。", 404);
        SetCurrent(t, b.L("product_id"), id);
        NoLoop(t, b.L("product_id"), id);
        t.Log(u, "切換 BOM 版本", $"{b.S("part_no")} {b.S("rev")}");
    }

    private static void SetCurrent(Tx t, long product, long id)
    {
        t.Exec("UPDATE boms SET is_current=0 WHERE product_id=$1", product);
        t.Exec("UPDATE boms SET is_current=1 WHERE id=$1", id);
    }

    private static void SaveParts(Tx t, string table, string parent, long id, List<PartLineIn> lines)
    {
        var seen = new HashSet<long>();
        foreach (var l in lines)
        {
            var item = Purchase.Active(t, l.ItemId);
            if (!seen.Add(l.ItemId)) throw new Oops($"{item.S("part_no")} 重複了，請合併成一列。");
            if (item.L("nostock") == 1) throw new Oops($"{item.S("part_no")} 設定為不計庫存，不能當用料。加工費請在採購單指定工令。");
            if (l.AltId is { } alt)
            {
                if (alt == l.ItemId) throw new Oops($"{item.S("part_no")} 的替代料不能是自己。");
                if (Purchase.Active(t, alt).L("nostock") == 1) throw new Oops("不計庫存的項目不能當替代料。");
            }
            t.Exec($"INSERT INTO {table}({parent},item_id,qty_q,alt_id,note) VALUES($1,$2,$3,$4,$5)", id, l.ItemId, Num.Q(Check.Positive(l.Qty)), l.AltId, Check.Text(l.Note));
        }
    }

    /// <summary>成品不能直接或間接用到自己。</summary>
    private static void NoLoop(Tx t, long product, long bomId)
    {
        var boms = CurrentLines(t);
        var seen = new HashSet<long>();
        var todo = new Stack<long>(LinesOf(t, bomId).Select(l => l.Item));
        while (todo.TryPop(out var i))
        {
            if (i == product) throw new Oops("這份 BOM 會用到自己（成品出現在自己的用料裡），請檢查用料。");
            if (seen.Add(i)) foreach (var l in boms[i]) todo.Push(l.Item);
        }
    }

    private sealed record Part(long Item, decimal Qty, long? Alt, string Note);

    private static ILookup<long, Part> CurrentLines(Tx t) =>
        t.Rows("SELECT b.product_id,l.item_id,l.qty_q,l.alt_id,l.note FROM bom_lines l JOIN boms b ON b.id=l.bom_id WHERE b.is_current=1 ORDER BY l.id").ToLookup(r => r.L("product_id"), ToPart);

    private static List<Part> LinesOf(Tx t, long bomId) => t.Rows("SELECT item_id,qty_q,alt_id,note FROM bom_lines WHERE bom_id=$1 ORDER BY id", bomId).Select(ToPart).ToList();

    private static Part ToPart(Row r) => new(r.L("item_id"), r.D("qty_q"), r.LN("alt_id"), r.S("note"));

    public static long? Current(Tx t, long product) => t.One("SELECT id FROM boms WHERE product_id=$1 AND is_current=1", product)?.L("id");

    /// <summary>用料號找物料，給「從 Excel 貼上」用。</summary>
    public static List<Row> Match(Tx t, List<string>? parts) =>
        (parts ?? []).Take(1000).Select(p => t.One("SELECT id,part_no,name,spec,unit,stock_q,nostock,active FROM items WHERE part_no=$1", (p ?? "").Trim())).OfType<Row>().DistinctBy(r => r.L("id")).ToList();

    // ---------- 工令用料 ----------

    public static List<Row> Materials(Tx t, long wo)
    {
        var used = Master.Usage(t, wo).ToDictionary(r => r.L("item_id"), r => r.D("qty_q"));
        var rows = Lines(t, "wo_materials", "work_order_id", wo);
        AddIssued(rows, used);
        return rows;
    }

    /// <summary>已領數量；領了替代料也算，除非那個料本身也在清單上。</summary>
    private static void AddIssued(List<Row> rows, IReadOnlyDictionary<long, decimal> used)
    {
        var listed = rows.Select(r => r.L("item_id")).ToHashSet();
        foreach (var r in rows)
        {
            var n = used.GetValueOrDefault(r.L("item_id"));
            if (r.LN("alt_id") is { } alt && !listed.Contains(alt)) n += used.GetValueOrDefault(alt);
            r["issued_q"] = n;
            r["left_q"] = Math.Max(0, r.D("qty_q") - n);
        }
    }

    public static void SaveMaterials(Tx t, User u, long wo, List<PartLineIn>? lines)
    {
        u.Need(u.CanMake, "生管");
        var w = Production.Open(t, wo);
        t.Exec("DELETE FROM wo_materials WHERE work_order_id=$1", wo);
        SaveParts(t, "wo_materials", "work_order_id", wo, lines ?? []);
        t.Log(u, "修改工令用料", w.S("no"), $"{lines?.Count ?? 0} 項");
    }

    public static void Load(Tx t, User u, long wo, LoadBomIn x)
    {
        u.Need(u.CanMake, "生管");
        var w = Production.Open(t, wo);
        Load(t, wo, x.BomId, x.Explode);
        t.Log(u, "工令帶入 BOM", w.S("no"));
    }

    /// <summary>把 BOM × 台數寫進工令用料。explode：半成品直接展開成零件（不另外開工令做半成品時用）。</summary>
    internal static void Load(Tx t, long wo, long bomId, bool explode)
    {
        var machines = t.Long("SELECT machines FROM work_orders WHERE id=$1", wo);
        var lines = LinesOf(t, bomId);
        if (lines.Count == 0) throw new Oops("找不到這份 BOM。", 404);
        var sum = new Dictionary<long, Part>();
        void Add(IEnumerable<Part> parts, decimal times, ILookup<long, Part>? boms, int level)
        {
            if (level > 20) throw new Oops("BOM 階層太多，請檢查是不是設定錯了。");
            foreach (var p in parts)
            {
                if (boms?.Contains(p.Item) == true) { Add(boms[p.Item], times * p.Qty, boms, level + 1); continue; }
                var old = sum.GetValueOrDefault(p.Item);
                sum[p.Item] = p with { Qty = p.Qty * times + (old?.Qty ?? 0), Alt = old?.Alt ?? p.Alt, Note = old?.Note ?? p.Note };
            }
        }
        Add(lines, machines, explode ? CurrentLines(t) : null, 1);
        t.Exec("DELETE FROM wo_materials WHERE work_order_id=$1", wo);
        // 多階相乘可能超過 3 位小數，無條件進位才不會少料
        foreach (var p in sum.Values.Where(p => p.Qty > 0))
            t.Exec("INSERT INTO wo_materials(work_order_id,item_id,qty_q,alt_id,note) VALUES($1,$2,$3,$4,$5)", wo, p.Item, Num.Q(Up(p.Qty)), p.Alt, p.Note);
    }

    private static decimal Up(decimal q) => Math.Ceiling(q * 1000) / 1000;

    // ---------- 缺料計算 ----------

    private sealed record Need(string? Date, decimal Qty, string From);

    /// <summary>
    /// 需求＝未結案工令還沒領的料＋訂單還沒出的貨＋安全庫存；供給＝庫存＋在途＋請購中＋工令還沒完工的成品。
    /// 不夠的部分：有 BOM 的建議開工令，並把下一階的料也算進需求；其他建議請購。從最上層往下算，每個料只算一次。
    /// </summary>
    public static List<Row> Shortage(Tx t)
    {
        var items = t.Rows($"{Master.ItemSql} WHERE nostock=0").ToDictionary(r => r.L("id"));
        var boms = CurrentLines(t);
        var need = new Dictionary<long, List<Need>>();
        void Want(long item, string? date, decimal qty, string from)
        {
            if (qty <= 0 || !items.ContainsKey(item)) return;
            if (!need.TryGetValue(item, out var l)) need[item] = l = [];
            l.Add(new(date, qty, from));
        }

        var used = t.Rows("SELECT d.work_order_id,m.item_id,-sum(m.qty_q) AS n_q FROM moves m JOIN docs d ON d.id=m.doc_id JOIN work_orders w ON w.id=d.work_order_id WHERE w.closed=0 AND d.kind IN ('issue','return') GROUP BY 1,2")
            .GroupBy(r => r.L("work_order_id")).ToDictionary(g => g.Key, g => g.ToDictionary(r => r.L("item_id"), r => r.D("n_q")));
        // 成品已經全部完工的工令，沒領完的料不再算需求
        var open = t.Rows("SELECT m.work_order_id,m.item_id,m.qty_q,m.alt_id,w.no,ifnull(w.start,w.due) AS date FROM wo_materials m JOIN work_orders w ON w.id=m.work_order_id WHERE w.closed=0 AND (w.product_id IS NULL OR w.finished_q<w.machines*1000)");
        var alts = open.Where(r => r["alt_id"] is not null).GroupBy(r => r.L("item_id")).ToDictionary(g => g.Key, g => g.First().L("alt_id"));
        foreach (var g in open.GroupBy(r => r.L("work_order_id")))
        {
            var rows = g.ToList();
            AddIssued(rows, used.GetValueOrDefault(g.Key) ?? []);
            foreach (var r in rows) Want(r.L("item_id"), r["date"] as string, r.D("left_q"), "工令 " + r.S("no"));
        }
        foreach (var r in t.Rows("SELECT l.item_id,l.qty_q-l.shipped_q AS left_q,s.no,s.due FROM so_lines l JOIN sos s ON s.id=l.so_id WHERE s.status IN ('ordered','partial') AND l.qty_q>l.shipped_q"))
            Want(r.L("item_id"), r["due"] as string, r.D("left_q"), "訂單 " + r.S("no"));
        var making = t.Rows("SELECT product_id,sum(max(machines*1000-finished_q,0)) AS n_q FROM work_orders WHERE closed=0 AND product_id IS NOT NULL GROUP BY 1").ToDictionary(r => r.L("product_id"), r => r.D("n_q"));

        var result = new List<Row>();
        foreach (var id in TopDown(items.Keys, boms))
        {
            var i = items[id];
            var wants = need.GetValueOrDefault(id) ?? [];
            var safety = i.L("active") == 1 ? i.D("safety_q") : 0;
            if (wants.Count == 0 && safety == 0) continue;
            decimal demand = wants.Sum(w => w.Qty), supply = i.D("stock_q") + i.D("incoming_q") + i.D("requested_q") + making.GetValueOrDefault(id), lack = demand + safety - supply;
            if (lack <= 0) continue;

            // 依日期先後用掉供給，第一個不夠用的日期就是最晚要到料的日期
            string? date = null;
            decimal run = 0;
            foreach (var w in wants.OrderBy(w => w.Date is null).ThenBy(w => w.Date, StringComparer.Ordinal))
                if ((run += w.Qty) > supply) { date = w.Date; break; }
            var start = date is null ? null : DateOnly.ParseExact(date, "yyyy-MM-dd").AddDays(-(int)i.L("lead_days")).ToString("yyyy-MM-dd");

            var make = boms.Contains(id);
            if (make)
            {
                lack = Math.Ceiling(lack);
                foreach (var p in boms[id]) Want(p.Item, start, Up(p.Qty * lack), "半成品 " + i.S("part_no"));
            }
            var alt = alts.TryGetValue(id, out var a) ? items.GetValueOrDefault(a) : null;
            result.Add(new Row
            {
                ["id"] = id, ["part_no"] = i["part_no"], ["name"] = i["name"], ["spec"] = i["spec"], ["unit"] = i["unit"], ["supplier"] = i["supplier"], ["make"] = make ? 1 : 0,
                ["demand_q"] = demand, ["safety_q"] = safety, ["stock_q"] = i["stock_q"], ["coming_q"] = i.D("incoming_q") + i.D("requested_q") + making.GetValueOrDefault(id), ["need_q"] = lack,
                ["need_date"] = date, ["order_by"] = start, ["lead_days"] = i["lead_days"], ["alt_no"] = alt?["part_no"], ["alt_stock_q"] = alt?["stock_q"],
                ["sources"] = string.Join("、", wants.GroupBy(w => w.From).Select(g => $"{g.Key}（{Stock.Fmt(g.Sum(w => w.Qty))}）").Take(8)) + (safety > 0 ? (wants.Count > 0 ? "、" : "") + "安全庫存" : ""),
            });
        }
        return [.. result.OrderBy(r => r["order_by"] is null).ThenBy(r => r["order_by"] as string, StringComparer.Ordinal).ThenBy(r => r.S("part_no"), StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>排出計算順序：用到某個料的所有成品都算完，才輪到那個料。</summary>
    private static List<long> TopDown(IEnumerable<long> ids, ILookup<long, Part> boms)
    {
        var order = new List<long>();
        var seen = new HashSet<long>();
        var all = ids.ToHashSet();
        void Visit(long id)
        {
            if (!all.Contains(id) || !seen.Add(id)) return;
            foreach (var p in boms[id]) Visit(p.Item);
            order.Add(id);
        }
        foreach (var id in all) Visit(id);
        order.Reverse();
        return order;
    }
}
