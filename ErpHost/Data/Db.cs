using System.IO;
using Microsoft.Data.Sqlite;

namespace Erp.Data;

/// <summary>可以直接顯示給使用者看的錯誤（輸入不對、庫存不足、沒有權限…）。</summary>
public class Oops(string message, int status = 400) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>
/// SQLite 沒有十進位小數型別，用浮點數存金額會有誤差，所以一律存成整數：
/// 欄位名稱結尾 _q 是數量（×1000，小數 3 位）、_m 是成本類的金額（×10000，小數 4 位）、
/// _p 是售價類的金額（同樣 ×10000）。成本與售價分開命名，送出前才能依權限分別拿掉。
/// 讀出來時由 <see cref="Tx.Rows"/> 依欄位名稱自動換回 decimal。
/// </summary>
public static class Num
{
    public static long Q(decimal v) => Scale(v, 1000m, 3, "數量");
    public static long M(decimal v) => Scale(v, 10000m, 4, "金額");
    public static decimal Round(decimal v) => Math.Round(v, 4, MidpointRounding.AwayFromZero);

    private static long Scale(decimal v, decimal factor, int digits, string what)
    {
        if (Math.Abs(v) > 1_000_000_000m) throw new Oops($"{what}太大了：{v}");
        if (decimal.Round(v, digits) != v) throw new Oops($"{what}最多小數 {digits} 位：{v}");
        return (long)(v * factor);
    }
}

public class Row : Dictionary<string, object?>
{
    public long L(string k) => this[k] is null ? 0 : Convert.ToInt64(this[k]);
    public long? LN(string k) => this[k] is null ? null : Convert.ToInt64(this[k]);
    public string S(string k) => this[k]?.ToString() ?? "";
    public decimal D(string k) => this[k] is null ? 0m : Convert.ToDecimal(this[k]);
}

public class Db(string path)
{
    public string Path { get; } = path;

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path, ForeignKeys = true, DefaultTimeout = 15 }.ToString());
        c.Open();
        return c;
    }

    public void Init()
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        using (var c = Open())
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "PRAGMA journal_mode=WAL";
            cmd.ExecuteNonQuery();
        }
        Write(Schema.Migrate);
    }

    /// <summary>讀取：整個動作看到同一個時間點的資料。</summary>
    public T Read<T>(Func<Tx, T> f)
    {
        using var c = Open();
        using var tran = c.BeginTransaction(deferred: true);
        return f(new Tx(c, tran));
    }

    /// <summary>寫入：一開始就取得寫入鎖，同時只有一筆在寫；中途出錯全部復原。</summary>
    public T Write<T>(Func<Tx, T> f)
    {
        using var c = Open();
        using var tran = c.BeginTransaction(deferred: false);
        var r = f(new Tx(c, tran));
        tran.Commit();
        return r;
    }

    public void Write(Action<Tx> f) => Write<object?>(t => { f(t); return null; });

    /// <summary>試做：照樣執行但不存檔，用來預覽匯入結果。</summary>
    public T DryRun<T>(Func<Tx, T> f)
    {
        using var c = Open();
        using var tran = c.BeginTransaction(deferred: false);
        return f(new Tx(c, tran));
    }

    /// <summary>產生一份完整、可以直接拿來用的資料庫副本（使用中也可以做）。</summary>
    public void CopyTo(string file)
    {
        var tmp = file + ".tmp";
        File.Delete(tmp);
        using (var c = Open())
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "VACUUM INTO $f";
            cmd.Parameters.AddWithValue("$f", tmp);
            cmd.ExecuteNonQuery();
        }
        File.Move(tmp, file, overwrite: true);
    }
}

public class Tx(SqliteConnection conn, SqliteTransaction tran)
{
    /// <summary>參數依序對應 SQL 裡的 $1、$2…</summary>
    private SqliteCommand Cmd(string sql, object?[] args)
    {
        var cmd = conn.CreateCommand();
        cmd.Transaction = tran;
        cmd.CommandText = sql;
        for (int i = 0; i < args.Length; i++) cmd.Parameters.AddWithValue("$" + (i + 1), args[i] ?? DBNull.Value);
        return cmd;
    }

    public List<Row> Rows(string sql, params object?[] args)
    {
        using var cmd = Cmd(sql, args);
        using var r = cmd.ExecuteReader();
        var list = new List<Row>();
        while (r.Read())
        {
            var row = new Row();
            for (int i = 0; i < r.FieldCount; i++)
            {
                var name = r.GetName(i);
                object? v = r.IsDBNull(i) ? null : r.GetValue(i);
                if (v is not null && name.EndsWith("_q")) v = Convert.ToInt64(v) / 1000m;
                else if (v is not null && (name.EndsWith("_m") || name.EndsWith("_p"))) v = Convert.ToInt64(v) / 10000m;
                row[name] = v;
            }
            list.Add(row);
        }
        return list;
    }

    public Row? One(string sql, params object?[] args) => Rows(sql, args).FirstOrDefault();

    public long Long(string sql, params object?[] args)
    {
        using var cmd = Cmd(sql, args);
        return cmd.ExecuteScalar() is { } v and not DBNull ? Convert.ToInt64(v) : 0;
    }

    public int Exec(string sql, params object?[] args)
    {
        using var cmd = Cmd(sql, args);
        return cmd.ExecuteNonQuery();
    }

    public long Insert(string sql, params object?[] args)
    {
        Exec(sql, args);
        return Long("SELECT last_insert_rowid()");
    }

    public void Log(User u, string action, string target, string detail = "") =>
        Exec("INSERT INTO audit(ts,user_name,action,target,detail) VALUES($1,$2,$3,$4,$5)", Now, u.Display, action, target, detail);

    public string? Setting(string key) => One("SELECT value FROM settings WHERE key=$1", key)?.S("value");
    public void Setting(string key, string value) =>
        Exec("INSERT INTO settings(key,value) VALUES($1,$2) ON CONFLICT(key) DO UPDATE SET value=excluded.value", key, value);

    /// <summary>單號：前綴-日期-流水號，例如 PO-20270104-001。</summary>
    public string NextNo(string table, string prefix, string date)
    {
        var head = $"{prefix}-{date.Replace("-", "")}-";
        var n = Long($"SELECT max(CAST(substr(no,$2) AS INTEGER)) FROM {table} WHERE no LIKE $1", head + "%", head.Length + 1) + 1;
        return head + n.ToString("000");
    }

    public static string Now => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
    public static string Today => DateTime.Now.ToString("yyyy-MM-dd");
}

/// <summary>登入的使用者。沒有勾任何權限的是一般使用者：可以查庫存、開請購單，看不到單價與成本。</summary>
public record User(long Id, string Username, string Display, bool Admin, bool Buy, bool Stock, bool Sale = false, bool Prod = false, bool Acct = false)
{
    public bool CanBuy => Admin || Buy;
    public bool CanStock => Admin || Stock;
    public bool CanSell => Admin || Sale;
    public bool CanMake => Admin || Prod;
    public bool CanAccount => Admin || Acct;
    public bool CanEditMaster => Admin || Buy || Stock || Prod;
    public bool CanSeeCost => Admin || Buy || Acct;
    public bool CanSeePrice => Admin || Sale || Acct;
    /// <summary>毛利要同時知道成本和售價。</summary>
    public bool CanSeeProfit => CanSeeCost && CanSeePrice;

    public static readonly User System = new(0, "system", "系統", true, true, true);

    public void Need(bool ok, string what)
    {
        if (!ok) throw new Oops($"你的帳號沒有「{what}」的權限，請找管理員設定。", 403);
    }
}
