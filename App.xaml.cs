using System.IO;
using System.Windows;
using System.Windows.Media.Animation;

namespace DesktopSearch;

public partial class App : Application
{
    private Mutex? instance;
    private EventWaitHandle? activate;
    private EventWaitHandle? exitSignal;
    private RegisteredWaitHandle? listener;
    private RegisteredWaitHandle? exitListener;

    protected override void OnStartup(StartupEventArgs e)
    {
        // 清理可能从 Electron 宿主终端继承的环境变量，避免通过 DesktopQuery 启动 Electron 类软件时静默退出。
        Environment.SetEnvironmentVariable("ELECTRON_RUN_AS_NODE", null);
        Timeline.DesiredFrameRateProperty.OverrideMetadata(typeof(Timeline), new FrameworkPropertyMetadata(120));
        base.OnStartup(e);
        var crashLogPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DesktopSearch", "crash.log");
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            WriteCrashLog(crashLogPath, "AppDomain", args.ExceptionObject as Exception);
        DispatcherUnhandledException += (_, args) =>
            WriteCrashLog(crashLogPath, "Dispatcher", args.Exception);
        // A named event is created first so a second launch can signal even during startup.
        var session = System.Diagnostics.Process.GetCurrentProcess().SessionId;
        var name = $"Local\\DesktopQuery.{Environment.UserName}.{session}";
        if (e.Args.Any(arg => arg.Equals("--exit", StringComparison.OrdinalIgnoreCase)))
        {
            if (EventWaitHandle.TryOpenExisting(name + ".Exit", out var runningExit))
            {
                runningExit.Set();
                runningExit.Dispose();
            }
            Shutdown();
            return;
        }
        activate = new EventWaitHandle(false, EventResetMode.AutoReset, name + ".Activate");
        exitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, name + ".Exit");
        instance = new Mutex(false, name, out var first);
        if (!first)
        {
            activate.Set();
            Shutdown();
            return;
        }

        var appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DesktopSearch");
        var index = new DesktopIndex([
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)
        ], useShellDesktop: true, Path.Combine(appData, "desktop-names-v2.db"));
        var fullDisk = new FileNameIndex(Path.Combine(appData, "disk-names-v2.db"), FileNameIndex.FixedDrives);
        var downloadsPath = DownloadsFolder.ResolvePath();
        var downloadsIndex = downloadsPath is null
            ? null
            : new FileNameIndex(Path.Combine(appData, "downloads-names-v2.db"), [downloadsPath], desktopOnly: true);
        var window = new MainWindow(index, new UserDataStore(Path.Combine(appData, "favorites.json")),
            fullDisk, downloadsIndex, downloadsPath);
        MainWindow = window;
        listener = ThreadPool.RegisterWaitForSingleObject(activate, (_, _) =>
            Dispatcher.BeginInvoke(window.BringForward), null, Timeout.Infinite, false);
        exitListener = ThreadPool.RegisterWaitForSingleObject(exitSignal, (_, _) =>
            Dispatcher.BeginInvoke(window.RequestExit), null, Timeout.Infinite, false);
        window.Show();
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, window.ShowFloatingSearch);
        _ = CleanLegacyStorageAsync(appData);
    }

    // 后台静默回收历史版本废弃的旧索引库与下线功能残留（绝不触碰 favorites/usage/Recordings 及在用 *-names-v2.db）。
    private static async Task CleanLegacyStorageAsync(string appData)
    {
        try
        {
            await Task.Delay(3000).ConfigureAwait(false);
            CleanLegacyStorage(appData);
        }
        catch { }
    }

    internal static long CleanLegacyStorage(string appData)
    {
        long freedBytes = 0;
        if (!Directory.Exists(appData))
            return 0;

        string[] legacyFiles =
        [
            "disk-index-v1.db",
            "disk-index-v1.db-wal",
            "disk-index-v1.db-shm",
            "disk-index-v1.db-journal",
            "desktop-names-v1.db",
            "desktop-names-v1.db-wal",
            "desktop-names-v1.db-shm",
            "desktop-names-v1.db-journal",
            "disk-names-v1.db",
            "disk-names-v1.db-wal",
            "disk-names-v1.db-shm",
            "disk-names-v1.db-journal",
            "downloads-names-v1.db",
            "downloads-names-v1.db-wal",
            "downloads-names-v1.db-shm",
            "downloads-names-v1.db-journal",
            "desktop-index.json.gz",
            "voice-history.json"
        ];
        foreach (var fileName in legacyFiles)
        {
            var fullPath = Path.Combine(appData, fileName);
            try
            {
                if (File.Exists(fullPath))
                {
                    var len = new FileInfo(fullPath).Length;
                    File.Delete(fullPath);
                    freedBytes += len;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        var legacyVoiceDir = Path.Combine(appData, "VoiceRecordings");
        try
        {
            if (Directory.Exists(legacyVoiceDir))
                Directory.Delete(legacyVoiceDir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        return freedBytes;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        listener?.Unregister(null);
        exitListener?.Unregister(null);
        instance?.Dispose();
        activate?.Dispose();
        exitSignal?.Dispose();
        base.OnExit(e);
    }

    private static void WriteCrashLog(string logPath, string source, Exception? ex)
    {
        if (ex is null)
            return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            var entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] ({source}) {ex}\r\n---\r\n";
            File.AppendAllText(logPath, entry);
        }
        catch { }
    }
}
