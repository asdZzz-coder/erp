using System.Security.Cryptography;
using System.Text;
using Erp.Data;

namespace Erp.Core;

/// <summary>帳號、密碼與登入狀態。資料庫只存密碼與登入憑證的雜湊值，不存原文。</summary>
public static class Accounts
{
    public const int MinPassword = 4, MaxPassword = 8;
    public const string DefaultAdmin = "admin", DefaultPassword = "1234";
    private const int Iterations = 200_000;
    private static readonly TimeSpan SessionLife = TimeSpan.FromHours(12);
    private static readonly string Dummy = Hash("dummy-password");

    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        return $"{Iterations}.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(Derive(password, salt, Iterations))}";
    }

    public static bool Verify(string password, string stored)
    {
        var p = stored.Split('.');
        return p.Length == 3 && int.TryParse(p[0], out var n)
            && CryptographicOperations.FixedTimeEquals(Derive(password, Convert.FromBase64String(p[1]), n), Convert.FromBase64String(p[2]));
    }

    private static byte[] Derive(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, 32);

    private static string TokenHash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static User ToUser(Row r) => new(r.L("id"), r.S("username"), r.S("display"), r.L("is_admin") == 1, r.L("is_buy") == 1, r.L("is_stock") == 1, r.L("is_sale") == 1, r.L("is_prod") == 1, r.L("is_acct") == 1);

    /// <summary>登入成功回傳憑證；帳號不存在、停用、密碼不對都回傳 null（不透露是哪一種）。</summary>
    public static (string Token, User User)? Login(Db db, string? username, string? password)
    {
        var row = db.Read(t => t.One("SELECT * FROM users WHERE username=$1 AND active=1", (username ?? "").Trim()));
        // 帳號不存在時也算一次雜湊，回應時間才不會洩漏帳號是否存在
        var ok = Verify(password ?? "", row?.S("pw_hash") ?? Dummy);
        if (row is null || !ok) return null;
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        db.Write(t =>
        {
            t.Exec("DELETE FROM sessions WHERE expires<$1", Tx.Now);
            t.Exec("INSERT INTO sessions(token_hash,user_id,expires) VALUES($1,$2,$3)", TokenHash(token), row.L("id"), (DateTime.Now + SessionLife).ToString("yyyy-MM-dd HH:mm:ss"));
        });
        return (token, ToUser(row));
    }

    public static User? FromToken(Tx t, string? token) =>
        string.IsNullOrEmpty(token) ? null
        : t.One("SELECT u.* FROM sessions s JOIN users u ON u.id=s.user_id WHERE s.token_hash=$1 AND s.expires>$2 AND u.active=1", TokenHash(token), Tx.Now) is { } r ? ToUser(r) : null;

    public static void Logout(Tx t, string? token) => t.Exec("DELETE FROM sessions WHERE token_hash=$1", TokenHash(token ?? ""));

    public static bool HasAdmin(Tx t) => t.Long("SELECT count(*) FROM users WHERE is_admin=1 AND active=1") > 0;

    public static long Save(Tx t, User u, UserIn x)
    {
        u.Need(u.Admin, "管理帳號");
        var name = Check.Must(x.Username, "帳號", 50);
        var display = Check.Must(x.Display, "姓名", 50);
        if (x.Id is null || !string.IsNullOrEmpty(x.Password)) CheckPassword(x.Password);
        return Master.Unique($"帳號「{name}」已經有了。", () =>
        {
            long id;
            if (x.Id is null)
            {
                id = t.Insert("INSERT INTO users(username,display,pw_hash,is_admin,is_buy,is_stock,active,is_sale,is_prod,is_acct) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10)",
                    name, display, "", x.Admin ? 1 : 0, x.Buy ? 1 : 0, x.Stock ? 1 : 0, x.Active ? 1 : 0, x.Sale ? 1 : 0, x.Prod ? 1 : 0, x.Acct ? 1 : 0);
                SetPassword(t, id, x.Password!);
                t.Log(u, "新增帳號", name, Roles(x));
            }
            else
            {
                id = x.Id.Value;
                if (t.Exec("UPDATE users SET username=$1,display=$2,is_admin=$3,is_buy=$4,is_stock=$5,active=$6,is_sale=$7,is_prod=$8,is_acct=$9 WHERE id=$10",
                        name, display, x.Admin ? 1 : 0, x.Buy ? 1 : 0, x.Stock ? 1 : 0, x.Active ? 1 : 0, x.Sale ? 1 : 0, x.Prod ? 1 : 0, x.Acct ? 1 : 0, id) == 0) throw new Oops("找不到這個帳號。", 404);
                if (!HasAdmin(t)) throw new Oops("至少要留一個啟用中的管理員。");
                if (!string.IsNullOrEmpty(x.Password)) SetPassword(t, id, x.Password);
                if (!x.Active) t.Exec("DELETE FROM sessions WHERE user_id=$1", id);
                t.Log(u, "修改帳號", name, Roles(x) + (x.Active ? "" : "，停用") + (string.IsNullOrEmpty(x.Password) ? "" : "，重設密碼"));
            }
            return id;
        });
    }

    /// <summary>改自己的密碼；其他電腦上的登入會一起登出。</summary>
    public static void ChangePassword(Db db, User u, string? old, string? password, string? keepToken)
    {
        CheckPassword(password);
        var row = db.Read(t => t.One("SELECT * FROM users WHERE id=$1", u.Id))!;
        if (!Verify(old ?? "", row.S("pw_hash"))) throw new Oops("目前的密碼不對。");
        if (password == old) throw new Oops("新密碼不能和目前的一樣。");
        db.Write(t =>
        {
            StorePassword(t, u.Id, password!);
            t.Exec("DELETE FROM sessions WHERE user_id=$1 AND token_hash<>$2", u.Id, TokenHash(keepToken ?? ""));
            t.Log(u, "修改密碼", u.Username);
        });
    }

    /// <summary>第一次使用（還沒有任何管理員）時建立預設管理員。已經有管理員就什麼都不做，不會多開一個大家都知道密碼的帳號。</summary>
    public static bool EnsureAdmin(Tx t)
    {
        if (HasAdmin(t)) return false;
        t.Exec("INSERT INTO users(username,display,pw_hash) VALUES($1,'系統管理員','') ON CONFLICT(username) DO NOTHING", DefaultAdmin);
        var id = t.Long("SELECT id FROM users WHERE username=$1", DefaultAdmin);
        t.Exec("UPDATE users SET is_admin=1,active=1 WHERE id=$1", id);
        SetPassword(t, id, DefaultPassword);
        t.Log(User.System, "新增帳號", DefaultAdmin, "建立預設管理員");
        return true;
    }

    /// <summary>主機視窗用，不必登入：只能重設現有管理員的密碼，不能新增帳號或提高權限，那些只有管理員登入後才能做。</summary>
    public static void ResetAdmin(Tx t, string? username, string? password)
    {
        var name = Check.Must(username, "帳號", 50);
        CheckPassword(password);
        var row = t.One("SELECT * FROM users WHERE username=$1 AND is_admin=1 AND active=1", name)
            ?? throw new Oops($"「{name}」不是啟用中的管理員。這裡只能重設管理員的密碼；新增帳號或改權限，請管理員登入後到「管理 → 帳號」。");
        SetPassword(t, row.L("id"), password!);
        t.Log(User.System, "修改帳號", name, "在主機上重設管理員密碼");
    }

    /// <summary>管理員又設回預設密碼時，照樣要提醒更換。</summary>
    private static void StorePassword(Tx t, long id, string password) =>
        t.Exec("UPDATE users SET pw_hash=$1,pw_default=is_admin*$2 WHERE id=$3", Hash(password), password == DefaultPassword ? 1 : 0, id);

    private static void SetPassword(Tx t, long id, string password)
    {
        StorePassword(t, id, password);
        t.Exec("DELETE FROM sessions WHERE user_id=$1", id);
    }

    /// <summary>只在設定新密碼時檢查；以前設的較長密碼仍然可以登入。</summary>
    private static void CheckPassword(string? p)
    {
        if ((p ?? "").Length is < MinPassword or > MaxPassword) throw new Oops($"密碼要 {MinPassword} 到 {MaxPassword} 碼。");
    }

    private static string Roles(UserIn x)
    {
        var r = new[] { x.Admin ? "管理員" : "", x.Buy ? "採購" : "", x.Stock ? "倉管" : "", x.Sale ? "業務" : "", x.Prod ? "生管" : "", x.Acct ? "會計" : "" }.Where(s => s.Length > 0).ToList();
        return r.Count > 0 ? string.Join("、", r) : "一般";
    }
}

/// <summary>同一台電腦對同一個帳號連續打錯 5 次密碼，暫停 1 分鐘。</summary>
public class LoginThrottle
{
    private readonly Dictionary<string, (int Fails, DateTime Until)> _map = new(StringComparer.OrdinalIgnoreCase);

    public void Check(string key)
    {
        lock (_map)
            if (_map.TryGetValue(key, out var x) && x.Fails >= 5 && x.Until > DateTime.UtcNow)
                throw new Oops("密碼錯太多次，請 1 分鐘後再試。", 429);
    }

    public void Result(string key, bool ok)
    {
        lock (_map)
        {
            if (_map.Count > 1000) _map.Clear();
            if (ok) { _map.Remove(key); return; }
            var old = _map.TryGetValue(key, out var x) && x.Until > DateTime.UtcNow ? x.Fails : 0;
            _map[key] = (old + 1, DateTime.UtcNow.AddMinutes(1));
        }
    }
}
