using System.IO;
using Erp.Data;
using Microsoft.Data.Sqlite;

namespace Erp.Services;

/// <summary>
/// 備份：每天第一次檢查時做一份，另外可以手動做。留最近 30 天，加上最近 12 個月每月第一份。
/// 每一份都是完整的資料庫檔，還原就是換回那個檔案。
/// </summary>
public class Backup(Db db, string folder, Func<string> extraFolder)
{
    public string Folder { get; } = folder;

    public string? LastError { get; private set; }

    public DateTime? Last => List().FirstOrDefault()?.LastWriteTime;

    public List<FileInfo> List() => !Directory.Exists(Folder) ? new()
        : new DirectoryInfo(Folder).GetFiles("*.db").OrderByDescending(f => f.LastWriteTime).ToList();

    public void DailyIfDue()
    {
        var today = DateTime.Now.ToString("yyyyMMdd");
        if (!Directory.Exists(Folder) || Directory.GetFiles(Folder, $"erp-{today}-*.db").Length == 0) Now();
        else if (LastError is not null) CopyExtra(Directory.GetFiles(Folder, $"erp-{today}-*.db").Max()!); // 上次第二份失敗（例如隨身碟沒插），再試一次
    }

    public string Now(string prefix = "erp")
    {
        Directory.CreateDirectory(Folder);
        var file = Path.Combine(Folder, $"{prefix}-{DateTime.Now:yyyyMMdd-HHmmss}.db");
        db.CopyTo(file);
        Prune(Folder);
        CopyExtra(file);
        return file;
    }

    private void CopyExtra(string file)
    {
        LastError = null;
        var extra = extraFolder();
        if (string.IsNullOrWhiteSpace(extra)) return;
        try
        {
            Directory.CreateDirectory(extra);
            var to = Path.Combine(extra, Path.GetFileName(file));
            File.Copy(file, to + ".tmp", overwrite: true);
            File.Move(to + ".tmp", to, overwrite: true);
            Prune(extra);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            LastError = $"第二份備份沒有成功：{e.Message}";
        }
    }

    /// <summary>只清本程式產生的 erp-日期-時間.db，資料夾裡的其他檔案不碰。</summary>
    private static void Prune(string dir)
    {
        var files = Directory.GetFiles(dir, "erp-????????-??????.db").Select(f => (File: f, Date: DateOf(f))).Where(x => x.Date is not null).OrderBy(x => x.Date).ToList();
        var keep = files.Where(x => x.Date > DateTime.Now.AddDays(-30)).Select(x => x.File)
            .Concat(files.Where(x => x.Date > DateTime.Now.AddMonths(-12)).GroupBy(x => x.Date!.Value.ToString("yyyyMM")).Select(g => g.First().File)).ToHashSet();
        foreach (var f in files.Where(x => !keep.Contains(x.File))) File.Delete(f.File);
    }

    private static DateTime? DateOf(string f) =>
        DateTime.TryParseExact(Path.GetFileNameWithoutExtension(f)[4..], "yyyyMMdd-HHmmss", null, System.Globalization.DateTimeStyles.None, out var d) ? d : null;

    /// <summary>確認檔案是完整、而且這個版本讀得懂的 ERP 資料庫；不行就丟出原因。</summary>
    public static void Validate(string file)
    {
        try
        {
            using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            c.Open();
            string Ask(string sql) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; return cmd.ExecuteScalar()?.ToString() ?? ""; }
            if (Ask("PRAGMA integrity_check") != "ok") throw new Oops("這個備份檔已經損毀，不能還原。");
            if (Ask("SELECT count(*) FROM sqlite_master WHERE name IN ('moves','items','users')") != "3") throw new Oops("這不是 ERP 的備份檔。");
            if (int.Parse(Ask("PRAGMA user_version")) > Schema.Latest) throw new Oops("這個備份是用比較新版的 ERP 做的，請先更新程式。");
        }
        catch (SqliteException) { throw new Oops("這不是 ERP 的備份檔，或檔案已經損毀。"); }
    }

    /// <summary>還原。呼叫前伺服器必須已經停止；目前的資料會先另存一份 before-restore。</summary>
    public void Restore(string file)
    {
        Validate(file);
        if (File.Exists(db.Path)) Now("before-restore");
        SqliteConnection.ClearAllPools();
        File.Copy(file, db.Path + ".restore", overwrite: true);
        File.Delete(db.Path + "-wal");
        File.Delete(db.Path + "-shm");
        File.Move(db.Path + ".restore", db.Path, overwrite: true);
        db.Init();
        db.Write(t =>
        {
            t.Exec("DELETE FROM sessions"); // 還原後大家重新登入
            t.Log(User.System, "還原備份", Path.GetFileName(file));
        });
    }
}
