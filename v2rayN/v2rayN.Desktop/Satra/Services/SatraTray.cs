using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using ServiceLib.Satra;

namespace v2rayN.Desktop.Satra.Services;

/// <summary>Live tray menu: status line (state · mode · live speed), Connect/Disconnect, quick server switch,
/// localized labels. The tray icon is recoloured by what the VPN is doing: orange off, purple ports/proxy,
/// green whole device. Menu structure is rebuilt only when something visible changed; the status text and the
/// icon are painted in place, so a 1 Hz speed update costs no allocations.</summary>
public static class SatraTray
{
    private static NativeMenu? _menu;
    private static TrayIcon? _icon;
    private static NativeMenuItem? _status, _toggle, _servers, _show, _add, _subs, _quit, _modes, _conn;
    private static string _sig = "";
    private static string _iconKey = "";
    private static double _up, _down;
    private static WindowIcon? _icOff, _icProxy, _icTun;

    public static void Attach()
    {
        if (Application.Current is not { } app || TrayIcon.GetIcons(app) is not { Count: > 0 } icons) return;
        _icon = icons[0];
        _menu = _icon.Menu;
        if (_menu == null) return;
        var items = _menu.Items.Where(i => i is NativeMenuItem and not NativeMenuItemSeparator).Cast<NativeMenuItem>().ToList();
        if (items.Count < 5) return;
        _show = items[0]; _toggle = items[1]; _add = items[2]; _subs = items[3]; _quit = items[4];
        _modes = new NativeMenuItem { Menu = new NativeMenu() };
        _conn = new NativeMenuItem { Menu = new NativeMenu() };
        _status = new NativeMenuItem { IsEnabled = false };
        _servers = new NativeMenuItem { Header = L.S("servers"), Menu = new NativeMenu() };
        _menu.Items.Insert(0, _status);
        _menu.Items.Insert(1, new NativeMenuItemSeparator());
        _menu.Items.Insert(4, _servers);
        _menu.Items.Insert(5, _modes);
        _menu.Items.Insert(6, _conn);
        SatraCore.I.Changed += Refresh;
        SatraCore.I.Profiles.ProfileItems.CollectionChanged += (_, _) => Refresh();
        SatraCore.I.Speed += OnSpeed;
        Refresh();
    }

    /// <summary>Re-label after a language switch.</summary>
    public static void Relocalize() { _sig = ""; Refresh(); }

    private static void OnSpeed(double up, double down)
    {
        _up = up;
        _down = down;
        Dispatcher.UIThread.Post(PaintStatus);
    }

    private static void Refresh() => Dispatcher.UIThread.Post(() =>
    {
        if (_status == null || _toggle == null || _servers?.Menu == null || _icon == null) return;
        var c = SatraCore.I;
        var act = c.Active;
        var list = c.Profiles.ProfileItems.Take(15).ToList();
        var sig = $"{L.Lang}|{SatraState.I.Mode}|{SatraState.I.Profile}|{c.Phase}|{act?.IndexId}|{act?.Remarks}|{string.Join(',', list.Select(p => p.IndexId + p.Remarks))}";
        if (sig == _sig) return;
        _sig = sig;
        // every label follows the current app language (they used to be set once at start-up)
        if (_show != null) _show.Header = L.S("tray_show");
        if (_add != null) _add.Header = L.S("add_clip");
        if (_subs != null) _subs.Header = L.S("tray_subs");
        if (_quit != null) _quit.Header = L.S("tray_quit");
        _servers.Header = L.S("servers");
        var tun = SatraState.I.Mode == ConnModes.Tun;
        var prof = ServiceLib.Satra.ProfileModes.Normalize(SatraState.I.Profile);
        if (_modes?.Menu != null)
        {
            _modes.Header = $"{L.S("mode_title")}: {L.S("mode_" + prof)}";
            _modes.Menu.Items.Clear();
            foreach (var id in ServiceLib.Satra.ProfileModes.All)
            {
                var ok = ServiceLib.Satra.ProfileModes.Available(id, tun);
                var mi = new NativeMenuItem { Header = L.S("mode_" + id) + (ok ? "" : $"  ({L.S("gate_tun")})"), ToggleType = MenuItemToggleType.Radio, IsChecked = id == prof, IsEnabled = ok };
                var mid = id;
                mi.Click += async (_, _) => { try { await c.SetProfileAsync(mid); } catch (Exception ex) { Logging.SaveLog("tray", ex); } };
                _modes.Menu.Items.Add(mi);
            }
        }
        if (_conn?.Menu != null)
        {
            _conn.Header = $"{L.S("route_title")}: {L.S(ConnModes.Label(SatraState.I.Mode))}";
            _conn.Menu.Items.Clear();
            foreach (var m in ConnModes.All)
            {
                var mi = new NativeMenuItem { Header = L.S(ConnModes.Label(m)), ToggleType = MenuItemToggleType.Radio, IsChecked = m == SatraState.I.Mode };
                var mm = m;
                mi.Click += async (_, _) => { try { await c.SetModeAsync(mm); } catch (Exception ex) { Logging.SaveLog("tray", ex); } };
                _conn.Menu.Items.Add(mi);
            }
        }
        _toggle.Header = c.Phase == ConnPhase.On ? L.S("tray_disconnect") : L.S("tray_connect");
        _servers.Menu.Items.Clear();
        foreach (var p in list)
        {
            var mi = new NativeMenuItem { Header = p.Remarks, ToggleType = MenuItemToggleType.Radio, IsChecked = p.IndexId == act?.IndexId };
            var pp = p;
            mi.Click += async (_, _) =>
            {
                try
                {
                    await c.UseAsync(pp);
                    if (c.Phase == ConnPhase.Off) await c.ConnectAsync();
                }
                catch (Exception ex) { Logging.SaveLog("tray", ex); }
            };
            _servers.Menu.Items.Add(mi);
        }
        _up = c.UpRate;
        _down = c.DownRate;
        ApplyIcon();
        PaintStatus();
    });

    /// <summary>Status line + tooltip only — no menu rebuild (runs on every stats tick).</summary>
    private static void PaintStatus()
    {
        if (_status == null || _icon == null) return;
        var c = SatraCore.I;
        if (c == null) return;
        var phase = c.Phase switch
        {
            ConnPhase.On => L.S("connected"),
            ConnPhase.Connecting => L.S("connecting"),
            ConnPhase.Disconnecting => L.S("disconnecting"),
            ConnPhase.Failed => L.S("failed"),
            _ => L.S("disconnected"),
        };
        var mode = L.S(ConnModes.Label(ConnModes.Normalize(SatraState.I.Mode)));
        var act = c.Active;
        var on = c.Phase == ConnPhase.On;
        var head = on
            ? $"● {phase} · {mode} · ↓ {Ui.Speed(_down)} ↑ {Ui.Speed(_up)}"
            : act != null ? $"{statusMark(c.Phase)} {phase} · {mode}" : $"{statusMark(c.Phase)} {phase}";
        if (_status.Header != head) _status.Header = head;
        var tip = on
            ? $"SatraN · {phase} · {mode} · ↓ {Ui.Speed(_down)} ↑ {Ui.Speed(_up)}" + (act != null ? $" · {act.Remarks}" : "")
            : act != null ? $"SatraN · {phase} · {mode} · {act.Remarks}" : $"SatraN · {phase}";
        if (_icon.ToolTipText != tip) _icon.ToolTipText = tip;
        ApplyIcon();
    }

    private static string statusMark(ConnPhase p) => p is ConnPhase.Connecting or ConnPhase.Disconnecting ? "◌" : "○";

    /// <summary>Off = orange, connected via ports/system proxy = purple, whole device = green.</summary>
    private static void ApplyIcon()
    {
        if (_icon == null) return;
        var key = SatraCore.I?.Phase == ConnPhase.On
            ? (ConnModes.Normalize(SatraState.I.Mode) == ConnModes.Tun ? "tun" : "proxy")
            : "off";
        if (key == _iconKey) return;
        var icon = key switch
        {
            "tun" => _icTun ??= Load("NotifyIconTun.ico"),
            "proxy" => _icProxy ??= Load("NotifyIconProxy.ico"),
            _ => _icOff ??= Load("NotifyIcon1.ico"),
        };
        if (icon == null) return;
        _iconKey = key;
        _icon.Icon = icon;
    }

    private static WindowIcon? Load(string name)
    {
        try
        {
            var file = Utils.GetPath(name);
            if (File.Exists(file)) return new WindowIcon(file);
        }
        catch { }
        try
        {
            using var bmp = new Bitmap(AssetLoader.Open(new Uri($"avares://SatraN/Assets/{name}")));
            return new WindowIcon(bmp);
        }
        catch (Exception ex) { Logging.SaveLog("tray icon", ex); return null; }
    }

    /// <summary>Headers for QA (DevDriver "tray").</summary>
    public static IEnumerable<string> Dump() => _menu?.Items.Select(i => i is NativeMenuItem m and not NativeMenuItemSeparator ? (m.Header ?? "") + (m.Menu != null ? $" [{m.Menu.Items.Count}]" : "") : "---") ?? [];

    /// <summary>QA: which colour the tray icon currently has.</summary>
    public static string IconKey => _iconKey;

    /// <summary>QA: load every recoloured icon once and report which ones decoded.</summary>
    public static string DevIcons()
    {
        var a = _icOff ??= Load("NotifyIcon1.ico");
        var b = _icProxy ??= Load("NotifyIconProxy.ico");
        var c = _icTun ??= Load("NotifyIconTun.ico");
        return $"off={(a != null)} proxy={(b != null)} tun={(c != null)}";
    }
}
