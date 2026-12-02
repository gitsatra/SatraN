using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace ServiceLib.Satra;

/// <summary>
/// Crash safety for the system proxy. A dead tunnel heals itself (the helper session ends, sing-box stops and the
/// routes come back); a dead app writing HKCU\…\Internet Settings does not: every app keeps being sent to
/// 127.0.0.1:port with nothing listening, which is "the network is broken" until SatraN is opened again.
/// The app arms a guard session on the privileged helper while system-proxy mode is on; when that session ends
/// without a clean disarm (the app was killed, crashed), the helper disables any loaded user profile whose proxy
/// still points at our port. Only the exact port this session armed is ever touched.
/// </summary>
public static class ProxyGuard
{
    private const string SettingsPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";

    /// <summary>Disables every loaded user's proxy that points at 127.0.0.1:<paramref name="port"/>. Returns how many profiles were fixed.</summary>
    public static int Clear(int port)
    {
        if (port <= 0) return 0;
        if (!OperatingSystem.IsWindows()) return 0; // Linux/macOS system proxy lives in the session's gsettings/network services
        try { return ClearWindows(port); }
        catch (Exception ex) { Log("proxy guard: " + ex.Message); return 0; }
    }

    /// <summary>Log sink, wired by the helper host.</summary>
    public static Action<string> Log = _ => { };

    [SupportedOSPlatform("windows")]
    private static int ClearWindows(int port)
    {
        // SYSTEM needs the restore privilege to open another user's hive writable
        EnablePrivilege("SeRestorePrivilege");
        EnablePrivilege("SeBackupPrivilege");
        var fixedProfiles = 0;
        using var users = Registry.Users;
        foreach (var sid in users.GetSubKeyNames())
        {
            if (!sid.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase)) continue; // real user profiles only
            try
            {
                using var key = users.OpenSubKey($"{sid}\\{SettingsPath}", writable: true);
                if (key == null) continue;
                if (key.GetValue("ProxyEnable") is not int enable || enable == 0) continue;
                if (!PointsAt(key.GetValue("ProxyServer") as string, port)) continue;
                key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
                Delete(key, "ProxyServer");
                Delete(key, "ProxyOverride");
                Delete(key, "AutoConfigURL");
                fixedProfiles++;
                Log($"proxy guard: cleared proxy 127.0.0.1:{port} for {sid}");
            }
            catch (Exception ex) { Log($"proxy guard: {sid}: {ex.Message}"); }
        }
        if (fixedProfiles > 0) Notify();
        return fixedProfiles;
    }

    private static void Delete(RegistryKey key, string name)
    {
        try { key.DeleteValue(name, false); } catch { }
    }

    /// <summary>True when a WinINet proxy string ("host:port" or "http=host:port;https=host:port") uses our loopback port.</summary>
    internal static bool PointsAt(string? proxyServer, int port)
    {
        if (string.IsNullOrWhiteSpace(proxyServer)) return false;
        foreach (var entry in proxyServer.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var hostPort = entry.Contains('=') ? entry[(entry.IndexOf('=') + 1)..] : entry;
            var idx = hostPort.LastIndexOf(':');
            if (idx <= 0) continue;
            var host = hostPort[..idx].Trim('[', ']');
            if (!int.TryParse(hostPort[(idx + 1)..], out var p) || p != port) continue;
            if (host is "127.0.0.1" or "localhost" or "::1" or "0.0.0.0") return true;
        }
        return false;
    }

    // ---- Win32 ----
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool LookupPrivilegeValue(string? system, string name, out long luid);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokenPrivileges state, int len, IntPtr previous, IntPtr returnLen);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct TokenPrivileges { public int Count; public long Luid; public int Attributes; }

    private static void EnablePrivilege(string name)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (!OpenProcessToken(GetCurrentProcess(), 0x0020 /* ADJUST_PRIVILEGES */ | 0x0008 /* QUERY */, out var token)) return;
        try
        {
            if (!LookupPrivilegeValue(null, name, out var luid)) return;
            var state = new TokenPrivileges { Count = 1, Luid = luid, Attributes = 0x0002 /* ENABLED */ };
            AdjustTokenPrivileges(token, false, ref state, 0, IntPtr.Zero, IntPtr.Zero);
        }
        finally { CloseHandle(token); }
    }

    /// <summary>Best effort: tell this session's WinINet the settings changed. The registry write above is the fix;
    /// browsers that watch the key (Chrome/Edge) pick it up themselves, and any app opened later reads it fresh.</summary>
    private static void Notify()
    {
        try
        {
            const uint WM_SETTINGCHANGE = 0x001A, SMTO_ABORTIFHUNG = 0x0002;
            var lParam = Marshal.StringToHGlobalUni("Software\\Microsoft\\Windows\\CurrentVersion\\Internet Settings");
            try { SendMessageTimeout(new IntPtr(0xFFFF), WM_SETTINGCHANGE, IntPtr.Zero, lParam, SMTO_ABORTIFHUNG, 1000, out _); }
            finally { Marshal.FreeHGlobal(lParam); }
        }
        catch { }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
}
