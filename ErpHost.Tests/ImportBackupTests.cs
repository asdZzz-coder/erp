using System.Text;
using ClosedXML.Excel;
using Erp.Core;
using Erp.Data;
using Erp.Services;

namespace Erp.Tests;

public class ImportBackupTests : Fixture
{
    private static byte[] Xlsx(params (string Sheet, object[][] Rows)[] sheets)
    {
        using var wb = new XLWorkbook();
        foreach (var (name, rows) in sheets)
        {
            var ws = wb.AddWorksheet(name);
            for (int r = 0; r < rows.Length; r++) for (int c = 0; c < rows[r].Length; c++) ws.Cell(r + 1, c + 1).Value = XLCellValue.FromObject(rows[r][c]);
        }
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    [Fact]
    public void 範本匯入_含期初庫存與廠商_預覽不寫入()
    {
        var f = Xlsx(("物料", [["料號", "名稱", "單位", "安全庫存", "主要廠商", "期初數量", "單價"], ["A1", "端子", "包", 5, "大同電機", 12.5, 80], ["A2", "線", "米", "", "新廠商", "1,000", 2.25], ["", "沒料號", "", "", "", 1, 1], ["a1", "重複", "", "", "", 1, 1], ["A3", "壞的", "", "", "", "很多", 1]]));
        var p = Db.DryRun(t => Excel.Import(t, Admin, f));
        Assert.Empty(Db.Read(t => Master.Items(t, null, null, false, true, false)));
        var r = Db.Write(t => Excel.Import(t, Admin, f));
        Assert.Equal(p.L("items_added"), r.L("items_added"));
        Assert.Equal((2L, 2L, 1L, 3L), (r.L("items_added"), r.L("openings"), r.L("suppliers_added"), r.L("warning_count")));
        var items = Db.Read(t => Master.Items(t, null, null, false, false, false));
        Assert.Equal((12.5m, 1000m, 80m), (items[0].D("stock_q"), items[0].D("value_m"), items[0].D("cost_m")));
        Assert.Equal((1000m, 2250m), (items[1].D("stock_q"), items[1].D("value_m")));
        // 再匯入一次：不會重複加庫存
        r = Db.Write(t => Excel.Import(t, Admin, f));
        Assert.Equal((0L, 2L, 0L), (r.L("items_added"), r.L("items_updated"), r.L("openings")));
        Ledger();
    }

    [Fact]
    public void 排程表的Excel_不會誤讀出料紀錄()
    {
        var r = Db.Write(t => Excel.Import(t, Admin, Xlsx(
            ("排程表", [["工令", "機種", "數量", "客戶", "案名", "預計交期", "實際交貨"], ["W-1", "MCC", 2, "台積", "案", new DateTime(2027, 1, 5), ""], ["W-2", "PLC", 1, "", "", "", new DateTime(2026, 12, 1)]]),
            ("出料紀錄", [["工令", "料號", "名稱", "規格", "數量"], ["W-1", "X9", "不該匯入", "", 3]]),
            ("大倉庫", [["料號", "名稱", "規格", "單位", "分類", "備註"], ["M1", "斷路器", "3P", "個", "斷路器", ""]]))));
        Assert.Equal((1L, 2L), (r.L("items_added"), r.L("orders_added")));
        var w = Db.Read(t => Queries.WorkOrders(t, null, true));
        Assert.Equal(("W-1", "2027-01-05", 0L, 2L), (w[0].S("no"), w[0].S("due"), w[0].L("closed"), w[0].L("machines")));
        Assert.Equal(1, w[1].L("closed"));
        Assert.Equal("M1", Assert.Single(Db.Read(t => Master.Items(t, null, null, false, false, false))).S("part_no"));
    }

    [Fact]
    public void 排程表的Json()
    {
        var json = """{"Jobs":[{"WorkOrder":"W-9","Model":"盤","Quantity":3,"DeliveryPlan":"2027-02-01T00:00:00","DeliveryActual":null}],"Materials":[{"PartNo":"M1","Name":"端子","Unit":"包"}]}""";
        var r = Db.Write(t => Excel.Import(t, Admin, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(json)]));
        Assert.Equal((1L, 1L), (r.L("items_added"), r.L("orders_added")));
        Assert.Equal("2027-02-01", Db.Read(t => Queries.WorkOrders(t, null, false))[0].S("due"));
        foreach (var bad in new[] { "不是檔案", "[]", "{}", "PK壞掉" }) Assert.Throws<Oops>(() => Db.Write(t => Excel.Import(t, Admin, Encoding.UTF8.GetBytes(bad))));
        Assert.Throws<Oops>(() => Db.Write(t => Excel.Import(t, Buyer, Encoding.UTF8.GetBytes(json))));
    }

    [Fact]
    public void 匯出沒有成本權限時不含金額()
    {
        Buy(NewItem("007"), 2, 50);
        int Cols(byte[] b, out string part) { using var wb = new XLWorkbook(new MemoryStream(b)); var ws = wb.Worksheets.First(); part = ws.Cell(2, 1).GetString(); return ws.RangeUsed()!.ColumnCount(); }
        Assert.Equal(14, Cols(Db.Read(t => Excel.Items(t, true)), out var p));
        Assert.Equal("007", p);
        Assert.Equal(12, Cols(Db.Read(t => Excel.Items(t, false)), out _));
        Assert.Equal(14, Cols(Db.Read(t => Excel.Moves(t, null, null, false)), out _));
    }

    [Fact]
    public void 備份與還原()
    {
        var a = NewItem("A");
        var extra = Path.Combine(Dir, "usb");
        var b = new Backup(Db, Path.Combine(Dir, "backup"), () => extra);
        b.DailyIfDue(); b.DailyIfDue();
        var file = Assert.Single(b.List()).FullName;
        Assert.True(File.Exists(Path.Combine(extra, Path.GetFileName(file))));
        NewItem("B");
        b.Restore(file);
        Assert.Equal(a, Assert.Single(Db.Read(t => Master.Items(t, null, null, false, false, false))).L("id"));
        Assert.Contains(b.List(), f => f.Name.StartsWith("before-restore-"));
        var junk = Path.Combine(Dir, "junk.db");
        File.WriteAllText(junk, "這不是資料庫這不是資料庫這不是資料庫");
        Assert.Throws<Oops>(() => b.Restore(junk));
        Assert.Single(Db.Read(t => Master.Items(t, null, null, false, false, false)));
    }

    [Fact]
    public void 舊備份清理_只刪自己的檔案()
    {
        var dir = Path.Combine(Dir, "backup");
        Directory.CreateDirectory(dir);
        string At(DateTime d) => Path.Combine(dir, $"erp-{d:yyyyMMdd-HHmmss}.db");
        var month = new DateTime(DateTime.Now.Year, DateTime.Now.Month, 1).AddMonths(-3);
        string[] keep = [At(DateTime.Now.AddDays(-5)), At(month.AddDays(1)), Path.Combine(dir, "我的.db"), Path.Combine(dir, "before-restore-20200101-000000.db")];
        string[] drop = [At(month.AddDays(2)), At(DateTime.Now.AddYears(-2))];
        foreach (var f in keep.Concat(drop)) File.WriteAllText(f, "");
        new Backup(Db, dir, () => "").Now();
        Assert.All(keep, f => Assert.True(File.Exists(f), f));
        Assert.All(drop, f => Assert.False(File.Exists(f), f));
    }

    [Fact]
    public void 從啟動器開啟的判斷()
    {
        var app = Path.Combine(Dir, "erpsystem", "v1.0.0", "app");
        Directory.CreateDirectory(app);
        Assert.False(UpdateService.FindLauncherMarker(app));
        File.WriteAllText(Path.Combine(Dir, "erpsystem", "v1.0.0", ".launcher.json"), "{}");
        Assert.True(UpdateService.FindLauncherMarker(app));
    }
}
