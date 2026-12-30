using Erp.Data;
using Microsoft.Data.Sqlite;

namespace Erp.Core;

/// <summary>主檔：物料、廠商、工令。客戶在 <see cref="Sales"/>。</summary>
public static class Master
{
    /// <summary>
    /// 在途量＝已下單、還沒到的數量；請購中＝待核准或已核准、還沒轉成採購單的數量。
    /// 可用量不足的判斷：庫存＋在途＋請購中 低於安全庫存。
    /// </summary>
    public const string ItemSql = """
        SELECT * FROM (
          SELECT i.id,i.part_no,i.name,i.spec,i.unit,i.category,i.location,i.note,i.supplier_id,s.name AS supplier,i.active,
                 i.safety_q,i.stock_q,i.value_m,i.last_cost_m,i.price_p,i.lead_days,i.nostock,
                 CASE WHEN i.stock_q>0 THEN CAST(round(i.value_m*1000.0/i.stock_q) AS INTEGER) ELSE i.last_cost_m END AS cost_m,
                 (SELECT ifnull(sum(l.qty_q-l.received_q),0) FROM po_lines l JOIN pos p ON p.id=l.po_id
                    WHERE l.item_id=i.id AND p.status IN ('ordered','partial')) AS incoming_q,
                 (SELECT ifnull(sum(l.qty_q),0) FROM req_lines l JOIN reqs r ON r.id=l.req_id
                    WHERE l.item_id=i.id AND r.status IN ('pending','approved') AND NOT EXISTS(
                      SELECT 1 FROM po_lines pl JOIN pos p ON p.id=pl.po_id WHERE pl.req_line_id=l.id AND p.status NOT IN ('cancelled','draft')))
                 + (SELECT ifnull(sum(l.qty_q),0) FROM po_lines l JOIN pos p ON p.id=l.po_id
                    WHERE l.item_id=i.id AND p.status='draft' AND l.req_line_id IS NULL) AS requested_q
          FROM items i LEFT JOIN suppliers s ON s.id=i.supplier_id)
        """;

    public const string ShortWhere = "active=1 AND nostock=0 AND safety_q>0 AND stock_q+incoming_q+requested_q<safety_q";

    public static List<Row> Items(Tx t, string? q, string? category, bool low, bool inactive, bool inStock, int limit = 300)
    {
        var where = new List<string>();
        var args = new List<object?>();
        if (!inactive) where.Add("active=1");
        if (low) where.Add(ShortWhere);
        if (inStock) where.Add("stock_q>0");
        if (!string.IsNullOrWhiteSpace(category)) { args.Add(category); where.Add($"category=${args.Count}"); }
        foreach (var w in Words(q))
        {
            args.Add(w);
            where.Add($"instr(lower(part_no||' '||name||' '||spec||' '||category||' '||location||' '||note),${args.Count})>0");
        }
        args.Add(limit);
        return t.Rows($"{ItemSql} {(where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : "")} ORDER BY part_no COLLATE NOCASE LIMIT ${args.Count}", args.ToArray());
    }

    public static IEnumerable<string> Words(string? q) =>
        AsciiLower(q ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Take(8);

    // SQLite 的 lower() 只轉英文字母；這裡也只轉英文，否則 Ω、Φ 這類符號會被轉成 ω、φ 而找不到
    private static string AsciiLower(string s) => string.Concat(s.Select(char.ToLowerInvariant).Zip(s, (l, o) => char.IsAscii(o) ? l : o));

    public static long SaveItem(Tx t, User u, ItemIn x)
    {
        u.Need(u.CanEditMaster, "修改物料");
        var part = Check.Must(x.PartNo, "料號");
        var name = Check.Must(x.Name, "名稱");
        if (x.Safety < 0) throw new Oops("安全庫存不能是負數。");
        if (x.LeadDays is < 0 or > 1000) throw new Oops("前置天數要在 0 到 1000 之間。");
        // 沒有看售價權限的人存檔時，原本的售價不能被洗掉
        var price = u.CanSeePrice ? x.Price : null;
        if (price < 0) throw new Oops("售價不能是負數。");
        object?[] v = [part, name, Check.Text(x.Spec), Check.Text(x.Unit, 20), Check.Text(x.Category, 50), Check.Text(x.Location, 50), Check.Text(x.Note, 500), x.SupplierId, Num.Q(x.Safety), x.Active ? 1 : 0, price is null ? null : Num.M(price.Value), x.LeadDays, x.NoStock ? 1 : 0];
        return Unique($"料號「{part}」已經有了。", () =>
        {
            if (x.Id is null)
            {
                var id = t.Insert("INSERT INTO items(part_no,name,spec,unit,category,location,note,supplier_id,safety_q,active,price_p,lead_days,nostock) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,ifnull($11,0),$12,$13)", v);
                t.Log(u, "新增物料", part, name);
                return id;
            }
            var old = t.One("SELECT * FROM items WHERE id=$1", x.Id) ?? throw new Oops("找不到這項物料。", 404);
            if (!x.Active && old.D("stock_q") > 0) throw new Oops("還有庫存的物料不能停用，請先出料或盤點歸零。");
                if (old.L("nostock") != (x.NoStock ? 1 : 0) && t.Long("SELECT (SELECT count(*) FROM doc_lines WHERE item_id=$1)+(SELECT count(*) FROM bom_lines WHERE item_id=$1 OR alt_id=$1)+(SELECT count(*) FROM boms WHERE product_id=$1)+(SELECT count(*) FROM wo_materials WHERE item_id=$1 OR alt_id=$1)", x.Id) > 0)
                    throw new Oops("這項物料已經有進出紀錄或用在 BOM，不能改「不計庫存」。請另外新增一個料號。");
            t.Exec("UPDATE items SET part_no=$1,name=$2,spec=$3,unit=$4,category=$5,location=$6,note=$7,supplier_id=$8,safety_q=$9,active=$10,price_p=ifnull($11,price_p),lead_days=$12,nostock=$13 WHERE id=$14", [.. v, x.Id]);
            t.Log(u, "修改物料", part, Diff(old, ("料號", "part_no", part), ("名稱", "name", name), ("規格", "spec", v[2]), ("單位", "unit", v[3]),
                ("安全庫存", "safety_q", x.Safety), ("啟用", "active", v[9])));
            return x.Id.Value;
        });
    }

    public static long SaveSupplier(Tx t, User u, SupplierIn x)
    {
        u.Need(u.CanBuy, "採購");
        var name = Check.Must(x.Name, "廠商名稱");
        object?[] v = [name, Check.Text(x.TaxId, 20), Check.Text(x.Contact, 50), Check.Text(x.Phone, 50), Check.Text(x.Email, 100), Check.Text(x.Address), Check.Text(x.Terms), Check.Text(x.Note, 500), x.Active ? 1 : 0];
        return Unique($"廠商「{name}」已經有了。", () =>
        {
            if (x.Id is null)
            {
                var id = t.Insert("INSERT INTO suppliers(name,tax_id,contact,phone,email,address,terms,note,active) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9)", v);
                t.Log(u, "新增廠商", name);
                return id;
            }
            if (t.Exec("UPDATE suppliers SET name=$1,tax_id=$2,contact=$3,phone=$4,email=$5,address=$6,terms=$7,note=$8,active=$9 WHERE id=$10", [.. v, x.Id]) == 0)
                throw new Oops("找不到這家廠商。", 404);
            t.Log(u, "修改廠商", name);
            return x.Id.Value;
        });
    }

    public static long SaveWorkOrder(Tx t, User u, WorkOrderIn x)
    {
        u.Need(u.CanEditMaster, "修改工令");
        // 新增時沒填工令號碼就自動編號
        var no = x.Id is null && string.IsNullOrWhiteSpace(x.No) ? t.NextNo("work_orders", "WO", Tx.Today) : Check.Must(x.No, "工令");
        if (x.Machines is < 0 or > 1_000_000) throw new Oops("台數不對。");
        if (x.ProductId is { } pid)
        {
            var product = Stock.Item(t, pid);
            if (product.L("nostock") == 1) throw new Oops($"{product.S("part_no")} 設定為不計庫存，不能當工令的成品。");
        }
        object?[] v = [no, Check.Text(x.Model), Check.Text(x.Customer), Check.Text(x.Project), x.Machines, Check.DateOrNull(x.Due), x.Closed ? 1 : 0, x.ProductId, Check.DateOrNull(x.Start)];
        return Unique($"工令「{no}」已經有了。", () =>
        {
            if (x.Id is null)
            {
                var id = t.Insert("INSERT INTO work_orders(no,model,customer,project,machines,due,closed,product_id,start) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9)", v);
                t.Log(u, "新增工令", no);
                if (x.ProductId is { } p && Bom.Current(t, p) is { } bom) Bom.Load(t, id, bom, false);
                return id;
            }
            var old = t.One("SELECT * FROM work_orders WHERE id=$1", x.Id) ?? throw new Oops("找不到這張工令。", 404);
            if (old.D("finished_q") > 0 && old.LN("product_id") != x.ProductId) throw new Oops("已經有完工入庫，不能改成品料號。");
            if (old.D("finished_q") > x.Machines) throw new Oops($"已經完工 {Stock.Fmt(old.D("finished_q"))} 台，台數不能比這個少。");
            t.Exec("UPDATE work_orders SET no=$1,model=$2,customer=$3,project=$4,machines=$5,due=$6,closed=$7,product_id=$8,start=$9 WHERE id=$10", [.. v, x.Id]);
            t.Log(u, "修改工令", no, x.Closed ? "已結案" : "");
            return x.Id.Value;
        });
    }

    /// <summary>這張工令用掉的料（出料減退料，不含作廢）。</summary>
    public static List<Row> Usage(Tx t, long workOrderId) => t.Rows("""
        SELECT i.id AS item_id,i.part_no,i.name,i.spec,i.unit,-sum(m.qty_q) AS qty_q,-sum(m.value_m) AS value_m
        FROM moves m JOIN docs d ON d.id=m.doc_id JOIN items i ON i.id=m.item_id
        WHERE d.work_order_id=$1 AND d.kind IN ('issue','return') GROUP BY i.id HAVING sum(m.qty_q)<>0 ORDER BY i.part_no
        """, workOrderId);

    private static string Diff(Row old, params (string Label, string Key, object? New)[] fields) =>
        string.Join("；", fields.Where(f => !Same(old[f.Key], f.New)).Select(f => $"{f.Label}：{old[f.Key]} → {f.New}"));

    private static bool Same(object? a, object? b) =>
        a is decimal or long or int ? Convert.ToDecimal(a) == Convert.ToDecimal(b) : a?.ToString() == b?.ToString();

    internal static long Unique(string message, Func<long> f)
    {
        try { return f(); }
        catch (SqliteException e) when (e.SqliteExtendedErrorCode == 2067) { throw new Oops(message, 409); }
    }
}
