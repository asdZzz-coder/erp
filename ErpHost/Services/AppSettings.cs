using System.IO;
using System.Text.Json;

namespace Erp.Services;

/// <summary>主機本身的設定（settings.json）；公司資料、帳號等都在資料庫裡。</summary>
public class AppSettings
{
    public int Port { get; set; } = 5080;

    /// <summary>第二個備份位置（隨身碟、NAS、另一顆硬碟）；空白 = 不另外備份。</summary>
    public string ExtraBackupDir { get; set; } = "";

    // 環境變數 ERP_DATA_DIR 可指定其他資料夾（測試用）；平常存在 %AppData%\ErpSystem
    public static readonly string DataDirectory = Environment.GetEnvironmentVariable("ERP_DATA_DIR")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ErpSystem");

    private static string FilePath => Path.Combine(DataDirectory, "settings.json");

    public static AppSettings Load()
    {
        try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new() : new(); }
        catch (Exception e) when (e is JsonException or IOException) { return new(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(DataDirectory);
        File.WriteAllText(FilePath + ".tmp", JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(FilePath + ".tmp", FilePath, overwrite: true);
    }
}
