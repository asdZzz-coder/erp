using System.Security.Cryptography;
using System.Text;
using System.Windows;
using Erp.Services;

namespace Erp;

public static class Program
{
    [STAThread]
    public static void Main()
    {
        // 同一份資料只能有一個主機程式在執行
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(System.IO.Path.GetFullPath(AppSettings.DataDirectory).ToUpperInvariant())))[..16];
        using var mutex = new Mutex(true, @"Local\ErpSystem." + id, out var first);
        if (!first) { MessageBox.Show("ERP 主機已經在執行中，請看工作列。", "ERP 主機"); return; }
        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}
