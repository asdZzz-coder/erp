namespace Erp.Client;

public static class Program
{
    [STAThread]
    public static void Main()
    {
        // 已經開著就把原本的視窗叫到前面，不再開第二個
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\ErpClient.Show");
        using var mutex = new Mutex(true, @"Local\ErpClient", out var first);
        if (!first) { show.Set(); return; }
        var app = new App();
        app.InitializeComponent();
        var wait = ThreadPool.RegisterWaitForSingleObject(show, (_, _) => app.Dispatcher.BeginInvoke(() => (app.MainWindow as MainWindow)?.BringUp()), null, Timeout.Infinite, false);
        app.Run();
        wait.Unregister(null);
    }
}
