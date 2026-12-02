using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Layout;
using v2rayN.Desktop.Satra.Pages;
using v2rayN.Desktop.Satra.Services;

namespace v2rayN.Desktop.Satra;

public interface IPage
{
    Control View { get; }
    void Refresh();
    /// <summary>Drops subscriptions/timers so a shell (and its pages) can be released while the window is hidden.</summary>
    void Dispose() { }
}

/// <summary>Root of the SatraN UI: sidebar navigation, animated page host, toasts and sheets.
/// Pages are built on first visit and dropped (with their subscriptions) by <see cref="Dispose"/>, so the whole
/// UI can be released while the window is hidden and the VPN keeps running in the tray.</summary>
public class SatraShell : Grid, IDisposable
{
    public static SatraShell I { get; private set; } = null!;
    private readonly ContentControl _host = new();
    private readonly Panel _overlay = new() { IsHitTestVisible = false };
    private readonly StackPanel _nav = new() { Spacing = 4 };
    private readonly Border _connectGlow = new() { IsHitTestVisible = false, Opacity = 0 };
    private readonly Dictionary<string, IPage> _pages = [];
    private readonly Dictionary<string, Func<IPage>> _factories = [];
    public IPage? Page(string key) => _pages.GetValueOrDefault(key);
    public string CurrentPage => _current;
    private readonly Dictionary<string, Border> _navItems = [];
    private string _current = "";
    private readonly List<Action> _sheets = [];
    private readonly Action _onCoreChanged;
    private readonly Action<string> _onToast;
    private bool _disposed;
    public Window Window { get; }

    public SatraShell(Window window, string start = "home")
    {
        _onCoreChanged = () => Dispatcher.UIThread.Post(OnCoreChanged);
        _onToast = m => Dispatcher.UIThread.Post(() => Toast(m));
        I = this;
        Logos.Clear();
        Window = window;
        FlowDirection = L.Rtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        Background = P.B(P.Bg);
        ColumnDefinitions = new ColumnDefinitions("232,*");

        // sidebar
        var side = new Border { Background = P.B(Color.Parse("#0E0E11")), Padding = new Thickness(14, 22, 14, 16), BorderBrush = P.B(P.Separator), BorderThickness = new Thickness(0, 0, 1, 0) };
        var logoDot = Logo(34);
        var top = new StackPanel { Spacing = 22 };
        top.Children.Add(Ui.H(10, logoDot, Ui.T("SatraN", 20, FontWeight.Bold)));
        top.Children.Add(_nav);
        var sideGrid = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        sideGrid.Children.Add(top);
        var foot = Ui.Caption($"v{Identity.Version} · {Identity.Os}", P.Text3);
        Grid.SetRow(foot, 1);
        sideGrid.Children.Add(foot);
        side.Child = sideGrid;
        Children.Add(side);

        // content
        var content = new Grid();
        _connectGlow.Background = new RadialGradientBrush
        {
            Center = new RelativePoint(0.5, 0.0, RelativeUnit.Relative),
            GradientOrigin = new RelativePoint(0.5, 0.0, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(0.9, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(0.9, RelativeUnit.Relative),
            GradientStops = { new GradientStop(Color.Parse("#4032D768"), 0), new GradientStop(Color.Parse("#0032D768"), 1) },
        };
        _connectGlow.Transitions = new Transitions { new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(700), Easing = new CubicEaseInOut() } };
        content.Children.Add(_connectGlow);
        content.Children.Add(_host);
        content.Children.Add(_overlay);
        Grid.SetColumn(content, 1);
        Children.Add(content);

        AddNav("home", "◉", () => new HomePage());
        AddNav("servers", "≡", () => new ServersPage());
        AddNav("subs", "▣", () => new SubsPage());
        AddNav("usage", "▥", () => new UsagePage());
        AddNav("security", "🔒", () => new SecurityPage());
        AddNav("logs", "☰", () => new LogsPage());
        AddNav("settings", "⚙\uFE0E", () => new SettingsPage());
        Go(start);

        SatraCore.I.Changed += _onCoreChanged;
        SatraCore.I.Toast += _onToast;
        WireInteractions();
        OnCoreChanged();
    }

    /// <summary>Releases subscriptions and page visual trees. The window must drop its content reference too.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { SatraCore.I.Changed -= _onCoreChanged; } catch { }
        try { SatraCore.I.Toast -= _onToast; } catch { }
        foreach (var close in _sheets.ToList()) { try { close(); } catch { } }
        _sheets.Clear();
        foreach (var p in _pages.Values) { try { p.Dispose(); } catch (Exception ex) { Logging.SaveLog("shell dispose", ex); } }
        _pages.Clear();
        _host.Content = null;
        _overlay.Children.Clear();
        Logos.Clear();
        if (ReferenceEquals(I, this)) I = null!;
    }

    /// <summary>
    /// v2rayN's view models talk to the UI through ReactiveUI interactions that the stock Views register.
    /// The Satra UI replaces those views, so without handlers every HandleSafe() threw
    /// "Failed to find a registration for an Interaction" and aborted the rest of the calling method —
    /// e.g. ChangeSystemProxyAsync never reached SaveConfig after applying the system proxy.
    /// </summary>
    private void WireInteractions()
    {
        if (SatraCore.I is not { } core || core.Main is not { } main) return;
        var profiles = main.ProfilesViewModel;
        var status = main.StatusBarViewModel;

        main.ReadTextFromClipboardInteraction.RegisterHandler(async ctx =>
        {
            ctx.SetOutput(await AvaUtils.GetClipboardData(Window));
        });
        if (profiles == null) return;

        profiles.SetClipboardDataInteraction.RegisterHandler(async ctx =>
        {
            await AvaUtils.SetClipboardData(Window, ctx.Input ?? "");
            ctx.SetOutput(ReactiveUI.Primitives.RxVoid.Default);
        });
        // Pure "redraw these controls" hooks: the Satra pages rebuild themselves from SatraCore.Changed.
        profiles.DispatcherRefreshServersBizInteraction.RegisterHandler(ctx => ctx.SetOutput(ReactiveUI.Primitives.RxVoid.Default));
        profiles.AdjustMainLvColWidthInteraction.RegisterHandler(ctx => ctx.SetOutput(ReactiveUI.Primitives.RxVoid.Default));
        profiles.ProfilesFocusInteraction.RegisterHandler(ctx => ctx.SetOutput(ReactiveUI.Primitives.RxVoid.Default));
        status?.DispatcherRefreshIconInteraction.RegisterHandler(ctx => ctx.SetOutput(ReactiveUI.Primitives.RxVoid.Default));
    }

    private static readonly List<Border> Logos = [];

    private const string Shield = "F0 M54,26 C61,31 68,34 76,35 L76,50 C76,65 67,75 54,82 C41,75 32,65 32,50 L32,35 C40,34 47,31 54,26 Z M54,41 L71,55.5 L67.6,59.3 L54,47.6 L40.4,59.3 L37,55.5 Z M50.4,57 A3.6,3.6 0 1 1 56.9,59.1 L54,73 L51.1,59.1 A3.6,3.6 0 0 1 50.4,57 Z";

    /// The Satra shield mark (same vector as the Android icon): orange gradient on near-black, green when connected.
    public static Border Logo(double size)
    {
        var path = new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse(Shield) };
        path.Transitions = new Transitions { new BrushTransition { Property = Avalonia.Controls.Shapes.Shape.FillProperty, Duration = TimeSpan.FromMilliseconds(600) } };
        var canvas = new Canvas { Width = 108, Height = 108, Children = { path } };
        var b = new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(size * 24 / 108), ClipToBounds = true, FlowDirection = FlowDirection.LeftToRight,
            Background = new LinearGradientBrush { StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative), GradientStops = { new GradientStop(Color.Parse("#1E1E21"), 0), new GradientStop(Color.Parse("#121214"), 1) } },
            Child = new Viewbox { Child = canvas },
        };
        PaintLogo(b, SatraCore.I?.Phase == ConnPhase.On, SatraState.I.Mode == ServiceLib.Satra.ConnModes.Tun);
        Logos.Add(b);
        return b;
    }

    /// <summary>Orange when off; green when the whole device is tunnelled; purple for ports/system proxy.</summary>
    private static void PaintLogo(Border b, bool on, bool tun)
    {
        if (b.Child is not Viewbox { Child: Canvas { Children: [Avalonia.Controls.Shapes.Path p] } }) return;
        var (from, to) = !on ? ("#FF9A1A", "#FF4D00") : tun ? ("#4ADE80", "#16A34A") : ("#A855F7", "#7C3AED");
        p.Fill = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops = { new GradientStop(Color.Parse(from), 0), new GradientStop(Color.Parse(to), 1) },
        };
    }

    private void OnCoreChanged()
    {
        if (_disposed) return;
        _connectGlow.Opacity = SatraCore.I.Phase == ConnPhase.On ? 1 : 0;
        var on = SatraCore.I.Phase == ConnPhase.On;
        var tun = SatraState.I.Mode == ServiceLib.Satra.ConnModes.Tun;
        foreach (var l in Logos) PaintLogo(l, on, tun);
        if (_pages.TryGetValue(_current, out var p)) p.Refresh();
    }

    private void AddNav(string key, string glyph, Func<IPage> factory)
    {
        _factories[key] = factory;
        var label = Ui.T(L.S(key), 14.5, FontWeight.Medium, P.Text2);
        var ic = Icons.Make(glyph, 18, P.Text3);
        ic.Width = 18; ic.Margin = new Thickness(2, 0);
        var item = new Border { CornerRadius = Ui.RCtl, Padding = new Thickness(12, 10), Child = Ui.H(10, ic, label), Cursor = new Cursor(StandardCursorType.Hand), Background = Brushes.Transparent };
        item.Transitions = new Transitions { new BrushTransition { Property = Border.BackgroundProperty, Duration = TimeSpan.FromMilliseconds(180) } };
        item.PointerEntered += (_, _) => { if (_current != key) item.Background = P.B(P.Fill, 0.5); };
        item.PointerExited += (_, _) => { if (_current != key) item.Background = Brushes.Transparent; };
        item.PointerReleased += (_, _) => Go(key);
        _navItems[key] = Ui.Pressable(item);
        _nav.Children.Add(item);
    }

    public void Go(string key)
    {
        if (_disposed) return;
        if (!_factories.ContainsKey(key)) key = "home";
        foreach (var close in _sheets.ToList()) close(); // never leave a sheet over another page
        foreach (var (k, b) in _navItems)
        {
            var on = k == key;
            b.Background = on ? P.B(P.AccentSoft) : Brushes.Transparent;
            var sp = (StackPanel)b.Child!;
            Icons.SetFg(sp.Children[0], P.B(on ? P.Accent : P.Text3));
            ((TextBlock)sp.Children[1]).Foreground = P.B(on ? P.Text : P.Text2);
            ((TextBlock)sp.Children[1]).FontWeight = on ? FontWeight.SemiBold : FontWeight.Medium;
        }
        _current = key;
        // pages are built on first visit: startup (and every reopen) only pays for what is shown
        if (!_pages.TryGetValue(key, out var page))
        {
            page = _factories[key]();
            _pages[key] = page;
        }
        page.Refresh();
        _host.Content = Ui.Enter(page.View);
    }

    /// <summary>Toast with an action button (e.g. Undo).</summary>
    public void Toast(string msg, string action, Action onAction, double secs = 5)
    {
        if (_disposed) return;
        Border? t = null;
        var btn = Ui.Btn(action, Ui.Kind.Tinted, () => { onAction(); if (t != null) _overlay.Children.Remove(t); }, size: 12.5);
        t = new Border
        {
            Background = P.B(P.Raised), CornerRadius = Ui.RPill, Padding = new Thickness(18, 6, 6, 6),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 28),
            BoxShadow = BoxShadows.Parse("0 10 30 0 #66000000"), Child = Ui.H(14, Ui.T(msg, 13.5, FontWeight.Medium), btn),
        };
        _overlay.Children.Add(Ui.Enter(t));
        _overlay.IsHitTestVisible = true;
        DispatcherTimer.RunOnce(() => { t.Opacity = 0; DispatcherTimer.RunOnce(() => { _overlay.Children.Remove(t); _overlay.IsHitTestVisible = _sheets.Count > 0; }, TimeSpan.FromMilliseconds(400)); }, TimeSpan.FromSeconds(secs));
    }

    public void Toast(string msg)
    {
        if (_disposed) return;
        var t = new Border
        {
            Background = P.B(P.Raised), CornerRadius = Ui.RPill, Padding = new Thickness(18, 10),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 28),
            BoxShadow = BoxShadows.Parse("0 10 30 0 #66000000"), Child = Ui.T(msg, 13.5, FontWeight.Medium),
        };
        _overlay.Children.Add(Ui.Enter(t));
        DispatcherTimer.RunOnce(() => { t.Opacity = 0; DispatcherTimer.RunOnce(() => _overlay.Children.Remove(t), TimeSpan.FromMilliseconds(400)); }, TimeSpan.FromSeconds(2.6));
    }

    /// <summary>Modal sheet with a scrim; returns a close action.</summary>
    public Action Sheet(string title, Control body, double width = 560)
    {
        if (_disposed) return () => { };
        var scrim = new Border { Background = P.B(Colors.Black, 0.55) };
        var panel = new Border
        {
            Background = P.B(P.Surface), CornerRadius = new CornerRadius(22), Padding = new Thickness(22, 18), Width = width, MaxHeight = 660,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, BoxShadow = BoxShadows.Parse("0 24 70 0 #99000000"),
        };
        var host = new Grid();
        void Close()
        {
            _sheets.Remove(Close);
            host.Opacity = 0;
            _overlay.IsHitTestVisible = _sheets.Count > 0;
            DispatcherTimer.RunOnce(() => _overlay.Children.Remove(host), TimeSpan.FromMilliseconds(250));
        }
        var head = Ui.Row(Ui.T(title, 19, FontWeight.Bold), Ui.IconBtn("✕", Close, size: 13));
        panel.Child = new DockPanel { Children = { WithDock(head, Dock.Top), new ScrollViewer { Content = body, Margin = new Thickness(0, 12, 0, 0) } } };
        scrim.PointerReleased += (_, _) => Close();
        host.Children.Add(scrim);
        host.Children.Add(panel);
        _overlay.IsHitTestVisible = true;
        _overlay.Children.Add(Ui.Enter(host));
        _sheets.Add(Close);
        return Close;
    }

    private static Control WithDock(Control c, Dock d)
    {
        DockPanel.SetDock(c, d);
        return c;
    }

    public async Task<string?> Prompt(string title, string watermark, bool secret = false)
    {
        var tcs = new TaskCompletionSource<string?>();
        var box = Ui.Input(watermark);
        if (secret) box.PasswordChar = '•';
        Action close = () => { };
        var ok = Ui.Btn(L.S("save"), Ui.Kind.Primary, () => { tcs.TrySetResult(box.Text); close(); });
        var cancel = Ui.Btn(L.S("cancel"), Ui.Kind.Ghost, () => { tcs.TrySetResult(null); close(); });
        close = Sheet(title, Ui.V(14, box, Ui.H(10, ok, cancel)), 420);
        box.AttachedToVisualTree += (_, _) => box.Focus();
        return await tcs.Task;
    }

    public async Task Copy(string text)
    {
        await AvaUtils.SetClipboardData(Window, text);
        Toast(L.S("copied"));
    }

    public async Task<string?> ClipboardText() => await AvaUtils.GetClipboardData(Window);
}
