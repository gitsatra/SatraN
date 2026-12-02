using v2rayN.Desktop.Common;
using v2rayN.Desktop.Manager;

namespace v2rayN.Desktop;

internal class Program
{
    public static EventWaitHandle ProgramStarted;

    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Any(a => a.StartsWith("--helper")))
        {
            Environment.Exit(v2rayN.Desktop.Satra.Services.HelperHost.Run(args));
            return;
        }
        WindowsUserData();
        if (OnStartup(args) == false)
        {
            Environment.Exit(0);
            return;
        }

        BuildAvaloniaApp()
            .StartWithClassicDesktopLifetime(args);
    }

    /// <summary>Installed under Program Files (read-only for users): keep configs in %LOCALAPPDATA%\SatraN, migrating once from the old in-place data.</summary>
    private static void WindowsUserData()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var baseDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
            var pf = new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) };
            if (!pf.Any(p => p.Length > 0 && baseDir.StartsWith(p, StringComparison.OrdinalIgnoreCase))) return;
            Environment.SetEnvironmentVariable(Global.LocalAppData, "1");
            var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SatraN");
            if (Directory.Exists(Path.Combine(data, "guiConfigs"))) return;
            foreach (var d in new[] { "guiConfigs", "guiBackups", "binConfigs", "rollback" })
            {
                var from = Path.Combine(baseDir, d);
                foreach (var legacy in new[] { from, Path.Combine(baseDir, "legacy-data", d) })
                    if (Directory.Exists(legacy)) { CopyDir(legacy, Path.Combine(data, d)); break; }
            }
        }
        catch { }
    }

    private static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
        foreach (var d in Directory.GetDirectories(from)) CopyDir(d, Path.Combine(to, Path.GetFileName(d)));
    }

    public static FileStream? SingleLock;
    private static string Uid => Environment.UserName;
    public static string LockPath => Path.Combine(Path.GetTempPath(), $"satran-{Uid}.lock");
    public static string ShowPath => Path.Combine(Path.GetTempPath(), $"satran-{Uid}.show");

    private static bool OnStartup(string[]? Args)
    {
        if (Utils.IsWindows())
        {
            var exePathKey = Utils.GetMd5(Utils.GetExePath());
            var rebootas = (Args ?? []).Any(t => t == Global.RebootAs);
            ProgramStarted = new EventWaitHandle(false, EventResetMode.AutoReset, exePathKey, out var bCreatedNew);
            if (!rebootas && !bCreatedNew)
            {
                ProgramStarted.Set();
                return false;
            }
        }
        else
        {
            // A file lock is reliable across processes on Linux/macOS (a named Mutex is not, and gets GC'd).
            try
            {
                SingleLock = new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                try { File.WriteAllText(ShowPath, "show"); } catch { }
                return false;
            }
        }

        if (!AppManager.Instance.InitApp())
        {
            return false;
        }

        // SatraN: start disconnected. Drop any stale system proxy / TUN state left by a crash or an older version.
        var cfg = AppManager.Instance.Config;
        var stale = cfg.SystemProxyItem.SysProxyType == ESysProxyType.ForcedChange;
        cfg.SystemProxyItem.SysProxyType = ESysProxyType.ForcedClear;
        cfg.TunModeItem.EnableTun = false;
        if (stale) { try { ServiceLib.Handler.SysProxy.SysProxyHandler.UpdateSysProxy(cfg, true).Wait(5000); } catch { } }

        AppManager.Instance.WindowDialog = new WindowDialog();
        return true;
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>()
           .UsePlatformDetect()
           .WithInterFont() // Semi theme asks for fonts:Inter; bundle it so systems without Inter/Segoe/Helvetica do not crash
           .WithFontByDefault()
#if DEBUG
           .WithDeveloperTools()
#endif
           .LogToTrace()
           .UseReactiveUI(_ => { });

        if (OperatingSystem.IsMacOS())
        {
            var showInDock = Design.IsDesignMode || AppManager.Instance.Config.UiItem.MacOSShowInDock;
            builder = builder.With(new MacOSPlatformOptions { ShowInDock = showInDock });
        }

        // Windows: rasterise in-process. The picture is identical, but there is no ANGLE/D3D context:
        // ~45% less RAM, ~20 fewer threads, and a hidden window drops to ~50 MB. SATRA_RENDER=gpu
        // restores the old GPU path (higher memory) for machines where that is preferred.
        if (OperatingSystem.IsWindows())
        {
            var gpu = string.Equals(Environment.GetEnvironmentVariable("SATRA_RENDER"), "gpu", StringComparison.OrdinalIgnoreCase);
            builder = builder.With(new Win32PlatformOptions
            {
                RenderingMode = gpu
                    ? [Win32RenderingMode.AngleEgl, Win32RenderingMode.Software]
                    : [Win32RenderingMode.Software],
            });
        }

        return builder;
    }
}
