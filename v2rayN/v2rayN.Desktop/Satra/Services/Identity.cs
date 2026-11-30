using System.Reflection;
using System.Runtime.InteropServices;

namespace v2rayN.Desktop.Satra.Services;

/// <summary>Device identity headers (satra-spec v1) – a random install id, never a hardware id.</summary>
public static class Identity
{
    public static string Os => OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";

    /// <summary>Stamped at build time from SatraVersion (see Directory.Build.props / the CI tag), so an
    /// installed 1.9.1 does not keep claiming to be 1.9.0 and re-offering the same update forever.</summary>
    public static string Version { get; } = ResolveVersion();

    public static string App => $"SatraN/{Version}";

    private static string ResolveVersion()
    {
        var v = typeof(Identity).Assembly.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(v)) return "0.0.0";
        var plus = v.IndexOf('+');
        return (plus > 0 ? v[..plus] : v).Trim();
    }

    public static void Apply()
    {
        var s = SatraState.I;
        var h = SatraIdentity.Headers;
        h["X-HWID"] = s.Hwid;
        h["X-Device-OS"] = Os;
        h["X-Ver-OS"] = Environment.OSVersion.Version.ToString();
        h["X-Device-Model"] = s.DeviceName;
    }

    public static void AddTo(HttpRequestMessage req)
    {
        foreach (var kv in SatraIdentity.Headers)
        {
            req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        }
        req.Headers.TryAddWithoutValidation("User-Agent", $"{App} ({Os}; {RuntimeInformation.OSArchitecture})");
    }
}
