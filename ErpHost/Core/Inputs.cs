using System.Globalization;
using Erp.Data;

namespace Erp.Core;

// 網頁送來的內容。Key 是每張單據開啟表單時產生的識別碼，網路不穩重送時不會變成兩張單
public record ItemIn(long? Id, string? PartNo, string? Name, string? Spec, string? Unit, string? Category, string? Location, string? Note, long? SupplierId, decimal Safety, bool Active = true);
public record SupplierIn(long? Id, string? Name, string? TaxId, string? Contact, string? Phone, string? Email, string? Address, string? Terms, string? Note, bool Active = true);
public record WorkOrderIn(long? Id, string? No, string? Model, string? Customer, string? Project, int Machines, string? Due, bool Closed);
public record ReqLineIn(long ItemId, decimal Qty, string? NeedDate, string? Note);
public record ReqIn(string? Key, string? Date, long? WorkOrderId, string? Note, List<ReqLineIn>? Lines);
public record PoLineIn(long ItemId, decimal Qty, decimal Price, long? ReqLineId, string? Note);
public record PoIn(long? Id, int? Version, string? Key, string? Date, long SupplierId, string? Expected, int TaxRate, string? Terms, string? Note, List<PoLineIn>? Lines);
public record DocLineIn(long ItemId, decimal Qty, decimal Rejected, long? PoLineId, decimal? Book, string? Note);
public record DocIn(string? Key, string? Kind, string? Date, long? PoId, long? WorkOrderId, bool Replace, string? RefNo, string? Person, string? Note, List<DocLineIn>? Lines);
public record UserIn(long? Id, string? Username, string? Display, string? Password, bool Admin, bool Buy, bool Stock, bool Active = true);

public static class Check
{
    public static string Text(string? s, int max = 200)
    {
        s = (s ?? "").Trim();
        if (s.Length > max) throw new Oops($"文字太長（最多 {max} 個字）：{s[..20]}…");
        return s;
    }

    public static string Must(string? s, string what, int max = 100)
    {
        s = Text(s, max);
        return s.Length > 0 ? s : throw new Oops($"請填{what}。");
    }

    public static string? DateOrNull(string? s)
    {
        s = (s ?? "").Trim();
        if (s.Length == 0) return null;
        if (!DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) || d.Year is < 2000 or > 2100)
            throw new Oops($"日期不對：{s}");
        return s;
    }

    /// <summary>單據日期：沒填就是今天，不能是未來。</summary>
    public static string DocDate(string? s)
    {
        var d = DateOrNull(s) ?? Tx.Today;
        return string.CompareOrdinal(d, Tx.Today) <= 0 ? d : throw new Oops("單據日期不能是未來的日期。");
    }

    public static List<T> Lines<T>(List<T>? lines)
    {
        if (lines is null || lines.Count == 0) throw new Oops("請至少加入一項物料。");
        return lines.Count <= 500 ? lines : throw new Oops("一張單據最多 500 項。");
    }

    public static decimal Positive(decimal q, string what = "數量") => q > 0 ? q : throw new Oops($"{what}要大於 0。");
}
