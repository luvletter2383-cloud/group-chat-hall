using System.IO;
using System.Windows;

namespace HallNative;

public partial class App : Application
{
    public static string[] StartArgs = Array.Empty<string>();

    public App()
    {
        DispatcherUnhandledException += (_, e) => LogCrash("dispatcher", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => LogCrash("appdomain", e.ExceptionObject as Exception);
    }

    // 界面线程里的异常也要留一份原文；只弹一句“未知软件异常”查不了。
    private static void LogCrash(string where, Exception? ex)
    {
        try
        {
            var file = Path.Combine(Path.GetTempPath(), "hall-native-crash.log");
            File.AppendAllText(file, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {where}\n{ex}\n\n", new System.Text.UTF8Encoding(false));
        }
        catch { }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        StartArgs = e.Args;
        if (e.Args.Contains("--self-test"))
        {
            var code = SelfTest.Run(e.Args);
            Environment.ExitCode = code;
            Shutdown(code);
            return;
        }
        if (e.Args.Contains("--migrate"))
        {
            try
            {
                var dir = Arg(e.Args, "--data-dir") ?? Path.Combine(AppContext.BaseDirectory, "data");
                var s = new HallStore(dir);
                s.Initialize();
                File.WriteAllText(Path.Combine(dir, "native-migration.txt"),
                    $"ok messages={s.GetMessages("hall", 500).Count} members={s.GetMembers(true).Count}\n");
                Shutdown(0);
            }
            catch (Exception ex)
            {
                File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "native-migrate-error.txt"), ex.ToString());
                Shutdown(1);
            }
            return;
        }
        try
        {
            var dir = Arg(e.Args, "--data-dir") ?? Path.Combine(AppContext.BaseDirectory, "data");
            var store = new HallStore(dir);
            store.Initialize();
            var (cfgHost, cfgPort) = ReadConfig(dir);
            var port = int.TryParse(Arg(e.Args, "--port"), out var pp) ? pp : cfgPort;
            var host = Arg(e.Args, "--host");
            if (string.IsNullOrWhiteSpace(host)) host = cfgHost;
            var api = new ApiServer(store, host, port);
            api.Start();
            var win = new MainWindow(store, api);
            MainWindow = win;
            win.Show();
        }
        catch (Exception ex)
        {
            LogCrash("startup", ex);
            DialogWindow.Info(null, "群聊大厅启动失败", "群聊大厅启动失败：\n" + ex.Message);
            Shutdown(1);
        }
    }

    public static string? Arg(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    public const int DefaultPort = 8765;

    // 监听地址和端口由使用者自己定：data/hall-config.txt 里写 host=... port=...；
    // 首次运行没有这个文件就生成一份默认模板。命令行 --host / --port 优先于文件。
    public static (string host, int port) ReadConfig(string dataDir)
    {
        var file = Path.Combine(dataDir, "hall-config.txt");
        if (!File.Exists(file))
            File.WriteAllText(file,
                "# 群聊大厅 接入配置：改成你自己的监听地址和端口，保存后重启软件生效。\n" +
                "# 只在本机用写 127.0.0.1；要让同局域网/组网里别的机器连进来，写这台电脑在网里的地址。\n" +
                "host=127.0.0.1\nport=8765\n", new System.Text.UTF8Encoding(false));
        var host = "127.0.0.1"; var port = DefaultPort;
        foreach (var raw in File.ReadLines(file))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#")) continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim().ToLowerInvariant();
            var val = line[(eq + 1)..].Trim();
            if (key == "host" && val.Length > 0) host = val;
            else if (key == "port" && int.TryParse(val, out var pv)) port = pv;
        }
        if (port < 1 || port > 65535) throw new InvalidDataException($"hall-config.txt 里的端口不合法：{port}");
        if (!Uri.TryCreate("http://" + host, UriKind.Absolute, out var uri) || uri == null || uri.Host != host || uri.Port <= 0)
            throw new InvalidDataException($"hall-config.txt 里的地址不合法：{host}");
        return (host, port);
    }
}
