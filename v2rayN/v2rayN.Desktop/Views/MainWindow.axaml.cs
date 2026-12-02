using System.Runtime.InteropServices;
using Avalonia.Controls.Notifications;
using Avalonia.Threading;
using DialogHostAvalonia;
using v2rayN.Desktop.Base;
using v2rayN.Desktop.Common;
using v2rayN.Desktop.Manager;
using v2rayN.Desktop.Satra;
using v2rayN.Desktop.Satra.Services;

namespace v2rayN.Desktop.Views;

public partial class MainWindow : WindowBase<MainWindowViewModel>
{
    private static Config _config;
    private readonly WindowNotificationManager? _manager;
    private bool _blCloseByUser = false;
    private bool _booted;
    private string _lastPage = "home";

    public MainWindow()
    {
        InitializeComponent();

        _config = AppManager.Instance.Config;
        v2rayN.Desktop.Satra.Services.LogBuffer.Start();
        _manager = new WindowNotificationManager(TopLevel.GetTopLevel(this)) { MaxItems = 3, Position = NotificationPosition.TopRight };
        KeyDown += MainWindow_KeyDown;

        this.WhenActivated(disposables =>
        {
            if (!_booted && ViewModel != null)
            {
                _booted = true;
                SatraState.Load();
                Identity.Apply();
                _ = Hardening.ApplyAsync();
                _ = new SatraCore(ViewModel);
                host.Content = new SatraShell(this);
                if (!IsVisible) ReleaseShell(); // started hidden (start-to-tray): do not keep a UI nobody can see
                DevDriver.Start();
                AutoUpdater.Start();
                SatraTray.Attach();
                // Local/CI proof: Wayland often drops xdotool clicks; env starts VPN once after UI is up.
                if (Environment.GetEnvironmentVariable("SATRAN_AUTO_CONNECT") == "1")
                {
                    _ = Dispatcher.UIThread.InvokeAsync(async () =>
                    {
                        await Task.Delay(1500);
                        if (SatraCore.I.Phase == ConnPhase.Off)
                            await SatraCore.I.ConnectAsync();
                    });
                }
            }
            else if (_booted)
            {
                EnsureShell();
            }

            ViewModel.ReadTextFromClipboardInteraction.RegisterHandler(async interaction =>
            {
                var result = await AvaUtils.GetClipboardData(this);
                interaction.SetOutput(result);
            }).DisposeWith(disposables);

            ViewModel.ScanScreenInteraction.RegisterHandler(async interaction =>
            {
                ShowHideWindow(false);
                await Task.Delay(200);
                var result = QRCodeAvaloniaUtils.CaptureScreen();
                ShowHideWindow(true);
                interaction.SetOutput(result);
            }).DisposeWith(disposables);

            ViewModel.BrowseImageFileInteraction.RegisterHandler(async interaction =>
            {
                var result = await UI.OpenFileDialog(null);
                interaction.SetOutput(result);
            }).DisposeWith(disposables);

            if (!Utils.IsWindows())
            {
                // a second launch drops a marker file instead of starting; bring this window forward
                DispatcherTimer.Run(() =>
                {
                    if (File.Exists(Program.ShowPath)) { try { File.Delete(Program.ShowPath); } catch { } ShowHideWindow(true); Activate(); }
                    return true;
                }, TimeSpan.FromSeconds(1));
            }
            ViewModel.ShowHideWindowInteraction.RegisterHandler(interaction =>
            {
                ShowHideWindow(interaction.Input);
                interaction.SetOutput(RxVoid.Default);
            }).DisposeWith(disposables);

            AppEvents.SendSnackMsgRequested
              .AsObservable()
              .ObserveOn(RxSchedulers.MainThreadScheduler)
              .Subscribe(async content => await DelegateSnackMsg(content))
              .DisposeWith(disposables);

            AppEvents.AppExitRequested
              .AsObservable()
              .ObserveOn(RxSchedulers.MainThreadScheduler)
              .Subscribe(_ => StorageUI())
              .DisposeWith(disposables);

            AppEvents.ShutdownRequested
              .AsObservable()
              .ObserveOn(RxSchedulers.MainThreadScheduler)
              .Subscribe(Shutdown)
              .DisposeWith(disposables);
        });

        Title = "SatraN";
        if (Utils.IsWindows() && !Design.IsDesignMode)
        {
            ThreadPool.RegisterWaitForSingleObject(Program.ProgramStarted, OnProgramStarted, null, -1, false);
            HotkeyManager.Instance.Init(_config, OnHotkeyHandler);
        }

        if (_config.UiItem.AutoHideStartup && Utils.IsWindows())
        {
            WindowState = WindowState.Minimized;
        }
    }

    #region Event

    private void OnProgramStarted(object state, bool timeout)
    {
        Dispatcher.UIThread.Post(() =>
                ShowHideWindow(true),
            DispatcherPriority.Default);
    }

    private async Task DelegateSnackMsg(string content)
    {
        // Drop legacy v2rayN ping/speed spam; SatraN shows results in-row / Satra toasts.
        if (IsLegacySpeedSnack(content)) return;
        if (v2rayN.Desktop.Satra.SatraShell.I != null)
        {
            v2rayN.Desktop.Satra.SatraShell.I.Toast(content);
            return;
        }
        _manager?.Show(new Avalonia.Controls.Notifications.Notification(null, content, NotificationType.Information));
        await Task.CompletedTask;
    }

    private static bool IsLegacySpeedSnack(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return true;
        if (content.Contains("Test completed", StringComparison.OrdinalIgnoreCase)) return true;
        if (content.Contains("Speedtest", StringComparison.OrdinalIgnoreCase)) return true;
        if (content.StartsWith('[') && (content.Contains("ms") || content.Contains("VLESS") || content.Contains("VMess") || content.Contains("Trojan"))) return true;
        return false;
    }

    private void OnHotkeyHandler(EGlobalHotkey e)
    {
        switch (e)
        {
            case EGlobalHotkey.ShowForm:
                Dispatcher.UIThread.Post(() => ShowHideWindow(null));
                break;

            case EGlobalHotkey.SatraToggle:
                Dispatcher.UIThread.Post(() => _ = SatraCore.I.ToggleAsync());
                break;

            case EGlobalHotkey.SystemProxyClear:
            case EGlobalHotkey.SystemProxySet:
            case EGlobalHotkey.SystemProxyUnchanged:
            case EGlobalHotkey.SystemProxyPac:
                AppEvents.SysProxyChangeRequested.Publish((ESysProxyType)((int)e - 1));
                break;
        }
    }

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        if (_blCloseByUser)
        {
            return;
        }

        Logging.SaveLog("OnClosing -> " + e.CloseReason.ToString());

        switch (e.CloseReason)
        {
            case WindowCloseReason.OwnerWindowClosing or WindowCloseReason.WindowClosing:
                e.Cancel = true;
                ShowHideWindow(false);
                break;

            case WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown:
                await AppManager.Instance.AppExitAsync(false);
                break;
        }

        base.OnClosing(e);
    }

    private async void MainWindow_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Meta)
        {
            switch (e.Key)
            {
                case Key.V:
                    await AddServerViaClipboardAsync();
                    break;

                case Key.S:
                    await ScanScreenTaskAsync();
                    break;
            }
        }
        else
        {
            if (e.Key == Key.F5)
            {
                ViewModel?.Reload();
            }
        }
    }

    public async Task AddServerViaClipboardAsync()
    {
        var clipboardData = await AvaUtils.GetClipboardData(this);
        if (clipboardData.IsNotEmpty() && ViewModel != null)
        {
            await ViewModel.AddServerViaClipboardAsync(clipboardData);
        }
    }

    public async Task ScanScreenTaskAsync()
    {
        ShowHideWindow(false);

        await Task.Delay(200);

        var bytes = QRCodeAvaloniaUtils.CaptureScreen();
        if (bytes != null && ViewModel != null)
        {
            await ViewModel.ScanScreenResult(bytes);
        }

        ShowHideWindow(true);
    }

    private void Shutdown(bool obj)
    {
        if (obj is bool b && _blCloseByUser == false)
        {
            _blCloseByUser = b;
        }
        StorageUI();
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            HotkeyManager.Instance.Dispose();
            desktop.Shutdown();
        }
    }

    #endregion Event

    #region UI

    public void ShowHideWindow(bool? blShow)
    {
        var bl = blShow ??
                    (Utils.IsLinux() || Utils.IsMacOS()
                    ? (!AppManager.Instance.ShowInTaskbar ^ (WindowState == WindowState.Minimized))
                    : !AppManager.Instance.ShowInTaskbar);
        if (bl)
        {
            EnsureShell();
            Show();
            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }
            Activate();
            Focus();
        }
        else
        {
            if (Utils.IsLinux() && _config.UiItem.Hide2TrayWhenClose == false)
            {
                WindowState = WindowState.Minimized;
                return;
            }

            foreach (var ownedWindow in OwnedWindows)
            {
                ownedWindow.Close();
            }
            Hide();
            ReleaseShell();
        }

        AppManager.Instance.ShowInTaskbar = bl;
    }

    /// <summary>
    /// The window is only a view: closing/minimising to the tray keeps the core and the tunnel running, so the
    /// whole visual tree (pages, timers, Skia surfaces) is dropped and rebuilt when the window is opened again.
    /// That is what keeps a background VPN at a fraction of the memory of an open window.
    /// </summary>
    private void ReleaseShell()
    {
        if (host.Content is not SatraShell shell) return;
        try { _lastPage = shell.CurrentPage; } catch { }
        try { host.Content = null; } catch { }
        try { shell.Dispose(); } catch (Exception ex) { Logging.SaveLog("release ui", ex); }
        try { SatraState.Save(); } catch { }
        TrimMemory();
    }

    private void EnsureShell()
    {
        if (host.Content != null || ViewModel == null || !_booted) return;
        try { host.Content = new SatraShell(this, _lastPage); }
        catch (Exception ex) { Logging.SaveLog("build ui", ex); }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr min, IntPtr max);

    private static void TrimMemory() => Dispatcher.UIThread.Post(() =>
    {
        try
        {
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            if (OperatingSystem.IsWindows())
            {
                using var p = System.Diagnostics.Process.GetCurrentProcess();
                SetProcessWorkingSetSize(p.Handle, new IntPtr(-1), new IntPtr(-1));
            }
        }
        catch (Exception ex) { Logging.SaveLog("trim memory", ex); }
    }, DispatcherPriority.Background);

    protected override void OnLoaded(object? sender, RoutedEventArgs e)
    {
        base.OnLoaded(sender, e);
        if (_config.UiItem.AutoHideStartup)
        {
            ShowHideWindow(false);
        }
    }

    private void StorageUI()
    {
        ConfigHandler.SaveWindowSizeItem(_config, GetType().Name, Width, Height);
        SatraState.Save();
    }

    #endregion UI
}
