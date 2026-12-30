using System.Globalization;
using System.IO;
using System.Text.Json;
using ClosedXML.Excel;
using Erp.Data;

namespace Erp.Core;

/// <summary>
/// 匯入與匯出。可以匯入：本程式的範本（物料＋期初庫存）、「工作排程表」匯出的 Excel、排程表的 schedule.json。
/// </summary>
public static class Excel
{
    private static readonly (string Field, string[] Names)[] ItemHeads =
    {
        ("part", ["料號", "品號", "料件編號", "物料編號"]), ("name", ["名稱", "品名", "物料名稱", "料件名稱"]), ("spec", ["規格", "型號", "規格型號"]), ("unit", ["單位"]),
        ("cat", ["分類", "類別", "種類"]), ("loc", ["庫位", "儲位", "位置"]), ("safety", ["安全庫存", "安全存量"]), ("sup", ["主要廠商", "廠商", "供應商"]),
        ("qty", ["期初數量", "庫存數量", "數量"]), ("price", ["單價", "成本", "單位成本"]), ("note", ["備註"]),
    };
    private static readonly (string Field, string[] Names)[] OrderHeads =
    {
        ("no", ["工令"]), ("model", ["機種"]), ("qty", ["數量"]), ("cust", ["客戶"]), ("proj", ["案名"]), ("due", ["預計交期"]), ("done", ["實際交貨"]),
    };

    private sealed record Line(string Where, Dictionary<string, string> V)
    {
        public string this[string k] => V.TryGetValue(k, out var s) ? s.Trim() : "";
    }

    /// <summary>讀檔並寫進資料庫。預覽時由 <see cref="Db.DryRun"/> 執行同一段，再放棄變更，所以預覽結果一定和正式匯入相同。</summary>
    public static Row Import(Tx t, User u, byte[] file)
    {
        u.Need(u.Admin, "匯入");
        var (items, orders) = file.Length > 0 && file[0] == (byte)'P' ? FromXlsx(file) : FromJson(file);
        if (items.Count == 0 && orders.Count == 0) throw new Oops("檔案裡找不到物料或工令。Excel 的第一列要有「料號」或「工令」等標題。");

        var warn = new List<string>();
        int added = 0, updated = 0, woAdded = 0, woUpdated = 0, supAdded = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var opening = new List<(long, decimal, decimal)>();

        foreach (var l in items)
        {
            try
            {
                var part = Check.Text(l["part"], 100);
                if (part.Length == 0) { warn.Add($"{l.Where}：「{l["name"]}」沒有料號，略過。"); continue; }
                if (!seen.Add(part)) { warn.Add($"{l.Where}：料號 {part} 在檔案裡重複，只用第一筆。"); continue; }
                string name = Check.Text(l["name"], 100), spec = Check.Text(l["spec"]), unit = Check.Text(l["unit"], 20), cat = Check.Text(l["cat"], 50), loc = Check.Text(l["loc"], 50), note = Check.Text(l["note"], 500);
                var safety = Number(l["safety"], "安全庫存", 3);
                var qty = Number(l["qty"], "期初數量", 3);
                var price = Number(l["price"], "單價", 4);

                long? sup = null;
                if (Check.Text(l["sup"], 100) is { Length: > 0 } sn)
                {
                    sup = t.One("SELECT id FROM suppliers WHERE name=$1", sn)?.L("id");
                    if (sup is null) { sup = t.Insert("INSERT INTO suppliers(name) VALUES($1)", sn); supAdded++; }
                }

                long id;
                if (t.One("SELECT id FROM items WHERE part_no=$1", part) is { } old)
                {
                    // 檔案裡空白的欄位保留原本的
                    id = old.L("id");
                    t.Exec("""
                        UPDATE items SET name=ifnull(nullif($1,''),name),spec=ifnull(nullif($2,''),spec),unit=ifnull(nullif($3,''),unit),category=ifnull(nullif($4,''),category),
                          location=ifnull(nullif($5,''),location),note=ifnull(nullif($6,''),note),supplier_id=ifnull($7,supplier_id),safety_q=ifnull($8,safety_q) WHERE id=$9
                        """, name, spec, unit, cat, loc, note, sup, safety is null ? null : Num.Q(safety.Value), id);
                    updated++;
                }
                else
                {
                    id = t.Insert("INSERT INTO items(part_no,name,spec,unit,category,location,note,supplier_id,safety_q) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9)",
                        part, name.Length > 0 ? name : part, spec, unit, cat, loc, note, sup, Num.Q(safety ?? 0));
                    added++;
                }

                if (qty is not > 0) continue;
                if (t.Long("SELECT nostock FROM items WHERE id=$1", id) == 1) { warn.Add($"{l.Where}：{part} 設定為不計庫存，期初數量略過。"); continue; }
                if (t.Long("SELECT count(*) FROM moves WHERE item_id=$1", id) > 0) warn.Add($"{l.Where}：{part} 已經有庫存異動，期初數量略過（要調整請用盤點）。");
                else
                {
                    if (price is null) warn.Add($"{l.Where}：{part} 有期初數量但沒有單價，成本先以 0 計算。");
                    opening.Add((id, qty.Value, price ?? 0));
                }
            }
            catch (Oops e) { warn.Add($"{l.Where}：{e.Message}（這一列略過）"); }
        }
        if (opening.Count > 0) Stock.Opening(t, u, Tx.Today, opening);

        seen.Clear();
        foreach (var l in orders)
        {
            try
            {
                var no = Check.Text(l["no"], 100);
                if (no.Length == 0) { warn.Add($"{l.Where}：沒有工令號碼，略過。"); continue; }
                if (!seen.Add(no)) { warn.Add($"{l.Where}：工令 {no} 重複，只用第一筆。"); continue; }
                var qty = Number(l["qty"], "數量", 0) ?? 1;
                if (qty > 1_000_000) throw new Oops("數量太大。");
                object?[] v = [no, Check.Text(l["model"]), Check.Text(l["cust"]), Check.Text(l["proj"]), (long)qty, Date(l["due"]), Date(l["done"]) is null ? 0 : 1];
                if (t.One("SELECT id FROM work_orders WHERE no=$1", no) is { } old)
                {
                    t.Exec("UPDATE work_orders SET no=$1,model=$2,customer=$3,project=$4,machines=$5,due=$6,closed=max(closed,$7) WHERE id=$8", [.. v, old.L("id")]);
                    woUpdated++;
                }
                else
                {
                    t.Insert("INSERT INTO work_orders(no,model,customer,project,machines,due,closed) VALUES($1,$2,$3,$4,$5,$6,$7)", v);
                    woAdded++;
                }
            }
            catch (Oops e) { warn.Add($"{l.Where}：{e.Message}（這一列略過）"); }
        }

        t.Log(u, "匯入", "檔案", $"物料新增 {added}、更新 {updated}；期初 {opening.Count} 項；工令新增 {woAdded}、更新 {woUpdated}");
        return new Row
        {
            ["items_added"] = added, ["items_updated"] = updated, ["openings"] = opening.Count, ["suppliers_added"] = supAdded,
            ["orders_added"] = woAdded, ["orders_updated"] = woUpdated, ["warnings"] = warn.Take(200).ToList(), ["warning_count"] = warn.Count,
        };
    }

    private static decimal? Number(string s, string what, int digits)
    {
        s = s.Replace(",", "").Trim();
        if (s.Length == 0) return null;
        if (!decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) throw new Oops($"{what}不是數字：{s}");
        if (d < 0) throw new Oops($"{what}不能是負數：{s}");
        if (d > 1_000_000_000m) throw new Oops($"{what}太大了：{s}");
        return Math.Round(d, digits, MidpointRounding.AwayFromZero);
    }

    private static string? Date(string s) =>
        s.Length > 0 && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d.Year is >= 2000 and <= 2100 ? d.ToString("yyyy-MM-dd") : null;

    private static (List<Line>, List<Line>) FromJson(byte[] file)
    {
        try
        {
            using var doc = JsonDocument.Parse(file.AsMemory(file is [0xEF, 0xBB, 0xBF, ..] ? 3 : 0));
            List<Line> Take(string list, params (string From, string To)[] map)
            {
                var r = new List<Line>();
                if (!doc.RootElement.TryGetProperty(list, out var a) || a.ValueKind != JsonValueKind.Array) return r;
                foreach (var e in a.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object))
                    r.Add(new Line($"{(list == "Jobs" ? "工令" : "大倉庫")}第 {r.Count + 1} 筆", map.ToDictionary(m => m.To, m => e.TryGetProperty(m.From, out var v) && v.ValueKind != JsonValueKind.Null ? v.ToString() : "")));
                return r;
            }
            return (Take("Materials", ("PartNo", "part"), ("Name", "name"), ("Spec", "spec"), ("Unit", "unit"), ("Category", "cat"), ("Note", "note")),
                    Take("Jobs", ("WorkOrder", "no"), ("Model", "model"), ("Quantity", "qty"), ("Customer", "cust"), ("ProjectName", "proj"), ("DeliveryPlan", "due"), ("DeliveryActual", "done")));
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { throw new Oops("看不懂這個檔案。請選 .xlsx，或工作排程表的 schedule.json。"); }
    }

    private static (List<Line>, List<Line>) FromXlsx(byte[] file)
    {
        XLWorkbook wb;
        try { wb = new XLWorkbook(new MemoryStream(file)); }
        catch (Exception) { throw new Oops("這個 Excel 檔打不開，可能損毀或有密碼保護。請另存成一般的 .xlsx 再試。"); }
        using (wb)
        {
            IXLWorksheet? Sheet(params string[] names) => wb.Worksheets.FirstOrDefault(s => names.Contains(s.Name.Trim()));
            var orderSheet = Sheet("排程表", "工令");
            // 沒有指定名稱的工作表時讀第一張；排程表檔案裡的「出料紀錄」也有料號，但不是物料清單，不能誤讀
            var itemSheet = Sheet("物料", "大倉庫") ?? (orderSheet is null ? wb.Worksheets.First() : null);
            return (Read(itemSheet, ItemHeads, "part"), Read(orderSheet, OrderHeads, "no"));
        }
    }

    private static List<Line> Read(IXLWorksheet? ws, (string Field, string[] Names)[] heads, string key)
    {
        var r = new List<Line>();
        if (ws?.RangeUsed() is not { } used) return r;
        int first = used.FirstRow().RowNumber(), last = used.LastRow().RowNumber();
        var cols = new Dictionary<string, int>();
        foreach (var c in ws.Row(first).CellsUsed())
        {
            var text = c.GetFormattedString().Trim();
            var f = heads.FirstOrDefault(h => h.Names.Contains(text)).Field;
            if (f is not null) cols.TryAdd(f, c.Address.ColumnNumber);
        }
        if (!cols.ContainsKey(key)) return r;
        if (last - first > 20000) throw new Oops("一次最多匯入 20000 列。");
        for (int n = first + 1; n <= last; n++)
        {
            var v = cols.ToDictionary(c => c.Key, c => Text(ws.Cell(n, c.Value)));
            if (v.Values.All(string.IsNullOrWhiteSpace)) continue;
            r.Add(new Line($"{ws.Name} 第 {n} 列", v));
        }
        return r;
    }

    /// <summary>數字用實際的值（不受顯示格式的小數位數影響），日期統一格式，其他用顯示的文字。</summary>
    private static string Text(IXLCell c)
    {
        try
        {
            var v = c.Value;
            if (v.IsDateTime) return v.GetDateTime().ToString("yyyy-MM-dd");
            // 料號設成 00000 這類格式時要保留前面的 0，只有一般格式才用原始數值
            if (v.IsNumber && (c.Style.NumberFormat.Format is "" or "General" || c.GetFormattedString().Contains(',') || c.GetFormattedString().Contains('.'))) return ((decimal)v.GetNumber()).ToString(CultureInfo.InvariantCulture);
            return c.GetFormattedString();
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return c.CachedValue.ToString(CultureInfo.InvariantCulture); }
    }

    // ---------- 匯出 ----------

    public static byte[] Template() => Book("物料",
        ["料號", "名稱", "規格", "單位", "分類", "庫位", "安全庫存", "主要廠商", "期初數量", "單價", "備註"], []);

    public static byte[] Items(Tx t, bool cost)
    {
        var rows = t.Rows($"{Master.ItemSql} WHERE active=1 ORDER BY part_no");
        string[] heads = ["料號", "名稱", "規格", "單位", "分類", "庫位", "庫存", "在途", "請購中", "安全庫存", "主要廠商", "備註"];
        if (cost) heads = [.. heads, "平均成本", "庫存金額"];
        return Book("庫存", heads, rows.Select(r =>
        {
            object?[] v = [r["part_no"], r["name"], r["spec"], r["unit"], r["category"], r["location"], r["stock_q"], r["incoming_q"], r["requested_q"], r["safety_q"], r["supplier"], r["note"]];
            return cost ? [.. v, r["cost_m"], r["value_m"]] : v;
        }));
    }

    public static byte[] Moves(Tx t, string? from, string? to, bool cost)
    {
        var rows = t.Rows("""
            SELECT m.date,m.ts,d.no,d.kind,m.is_void,i.part_no,i.name,i.spec,i.unit,m.qty_q,m.balance_q,m.value_m,w.no AS work_order,s.name AS supplier,d.person,d.note
            FROM moves m JOIN docs d ON d.id=m.doc_id JOIN items i ON i.id=m.item_id LEFT JOIN work_orders w ON w.id=d.work_order_id
              LEFT JOIN pos p ON p.id=d.po_id LEFT JOIN suppliers s ON s.id=p.supplier_id
            WHERE m.date>=$1 AND m.date<=$2 ORDER BY m.id
            """, Check.DateOrNull(from) ?? "2000-01-01", Check.DateOrNull(to) ?? "2100-12-31");
        string[] heads = ["日期", "記錄時間", "單號", "種類", "料號", "名稱", "規格", "單位", "異動數量", "結存", "工令", "廠商", "領料 / 經手人", "備註"];
        if (cost) heads = [.. heads, "異動金額"];
        return Book("庫存異動", heads, rows.Select(r =>
        {
            object?[] v = [r["date"], r["ts"], r["no"], Stock.Kinds[r.S("kind")].Name + (r.L("is_void") == 1 ? "（作廢）" : ""), r["part_no"], r["name"], r["spec"], r["unit"], r["qty_q"], r["balance_q"], r["work_order"], r["supplier"], r["person"], r["note"]];
            return cost ? [.. v, r["value_m"]] : v;
        }));
    }

    public static byte[] Bills(Tx t, string side, string? from, string? to)
    {
        var p = side == "ar" ? "_p" : "_m";
        return Book(side == "ar" ? "應收帳款" : "應付帳款", ["帳單", "日期", side == "ar" ? "客戶" : "廠商", "發票號碼", "到期日", "未稅", "稅額", "合計", side == "ar" ? "已收" : "已付", "未結", "狀態", "備註"],
            Finance.Bills(t, side, null, null, null, from, to, 100000).Select(r => new object?[] { r["no"], r["date"], r["party"], r["invoice_no"], r["due"], r["sub" + p], r["tax" + p], r["total" + p], r["paid" + p], r["balance" + p], r["voided_at"] is null ? (r.L("deposit") == 1 ? "訂金" : "") : "作廢", r["note"] }));
    }

    private static byte[] Book(string sheet, string[] heads, IEnumerable<object?[]> rows)
    {
        using var wb = new XLWorkbook();
        var ws = wb.AddWorksheet(sheet);
        for (int c = 0; c < heads.Length; c++) ws.Cell(1, c + 1).SetValue(heads[c]);
        ws.Row(1).Style.Font.Bold = true;
        ws.SheetView.FreezeRows(1);
        // 料號設成文字格式，在 Excel 裡填 00123 才不會變成 123
        if (sheet == "物料") ws.Column(1).Style.NumberFormat.Format = "@";
        int r = 1;
        foreach (var row in rows)
        {
            r++;
            for (int c = 0; c < row.Length; c++)
            {
                var cell = ws.Cell(r, c + 1);
                if (row[c] is decimal d) cell.SetValue(d);
                else if (row[c]?.ToString() is { Length: > 0 } s) cell.SetValue(s);
            }
        }
        for (int c = 1; c <= heads.Length; c++)
        {
            ws.Column(c).AdjustToContents(1, Math.Min(r, 200));
            ws.Column(c).Width = Math.Clamp(ws.Column(c).Width + 2, 9, 45);
        }
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }
}
