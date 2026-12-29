using System.Windows;

namespace TaskbarInfo;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        // 同一个 exe 两种角色：--sensor 由计划任务以管理员权限运行，只读 CPU 和主板传感器；
        // 不带参数是普通权限的任务栏界面。
        if (args.Contains("--sensor")) return SensorHost.Run();

        using var mutex = new Mutex(true, @"Local\TaskbarInfo", out var first);
        if (!first) return 0;

        return RunApp(() => new BarWindow(Config.Load()).Show());
    }

    internal static int RunApp(Action startup)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        // 必须在消息循环启动后再建窗口，否则 await 之后不会回到界面线程
        app.Startup += (_, _) => startup();
        return app.Run();
    }
}
