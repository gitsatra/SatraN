using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;

namespace v2rayN.Desktop.Satra.Services;

/// <summary>
/// Measures the REAL exit country of every config without connecting to it: one throw-away core exposes a
/// local port per config, and each port is asked "what is my IP" (4 at a time, with fallback services).
/// Runs when a subscription is added/updated, on launch for configs never measured, and for the active config
/// on connect. Never during ping. Unknown stays blank; the entry (server) country is never shown as the exit.
/// </summary>
public static class ExitProbe
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    public static bool Running { get; private set; }

    /// <summary>
    /// One fixed order for every lookup (active config, all configs, security check) so the same exit is
    /// labelled the same everywhere: ipwho.is first, then ip.sb, country.is and ip-api. The providers
    /// disagree for hosting IPs (the same address is US on ip.sb, FI on ipwho.is, DE on country.is), so
    /// whatever answers first must be the one every config is measured with - mixing them made rows flip
    /// between countries.
    /// </summary>
    private static readonly (string url, Func<JsonNode, (string? ip, string? cc)> parse)[] Services =
    [
        ("https://ipwho.is/", j => (j["ip"]?.ToString(), j["country_code"]?.ToString())),
        ("https://api.ip.sb/geoip", j => (j["ip"]?.ToString(), j["country_code"]?.ToString())),
        ("https://api.country.is/", j => (j["ip"]?.ToString(), j["country"]?.ToString())),
        ("http://ip-api.com/json/?fields=status,countryCode,query", j => (j["query"]?.ToString(), j["countryCode"]?.ToString())),
    ];

    /// <summary>A measured exit older than this is re-probed (flags follow server moves).</summary>
    private const int MaxAgeHours = 12;

    /// <summary>Ask the fallback chain through a given local proxy port.</summary>
    public static async Task<(string ip, string cc)?> LookupAsync(int port, CancellationToken ct = default)
    {
        using var h = new SocketsHttpHandler { Proxy = new WebProxy($"socks5://{Global.Loopback}:{port}"), UseProxy = true, ConnectTimeout = TimeSpan.FromSeconds(10) };
        using var c = new HttpClient(h) { Timeout = TimeSpan.FromSeconds(14) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("curl/8.5");
        foreach (var (url, parse) in Services)
        {
            try
            {
                var s = await c.GetStringAsync(url, ct);
                var (ip, cc) = parse(JsonNode.Parse(s)!);
                if (cc is { Length: 2 } && !string.IsNullOrEmpty(ip)) return (ip!, cc.ToUpperInvariant());
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
        }
        return null;
    }

    public static IEnumerable<ProfileItemModel> Missing() =>
        SatraCore.I.Profiles.ProfileItems.Where(p => !SatraState.I.Geo.ContainsKey(NetBadges.GeoKey(p)));

    /// <summary>Configs with no measured exit, or a measurement older than <see cref="MaxAgeHours"/>.</summary>
    private static IEnumerable<ProfileItemModel> Stale()
    {
        var cutoff = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - MaxAgeHours * 3600;
        foreach (var p in SatraCore.I.Profiles.ProfileItems)
        {
            if (p.ConfigType == EConfigType.Custom) continue;
            if (!SatraState.I.Geo.TryGetValue(NetBadges.GeoKey(p), out var g) || g.Cc.Length != 2 || g.At < cutoff) yield return p;
        }
    }

    /// <summary>Re-measure the given configs; without arguments only missing or stale (&gt;12 h) exits.</summary>
    public static async Task ProbeAsync(bool force = false)
    {
        if (!await Gate.WaitAsync(0)) return;
        Running = true;
        try
        {
            var list = (force ? SatraCore.I.Profiles.ProfileItems : Stale())
                .Where(p => p.ConfigType != EConfigType.Custom).ToList();
            var ids = list.Select(p => p.IndexId).ToList();
            if (ids.Count == 0) return;
            var map = await AppManager.Instance.GetProfileItemsByIndexIdsAsMap(ids);
            var keys = list.ToDictionary(p => p.IndexId, NetBadges.GeoKey);
            foreach (var chunk in list.Chunk(24))
            {
                var items = new List<ServerTestItem>();
                var i = 0;
                foreach (var p in chunk)
                {
                    if (!map.TryGetValue(p.IndexId, out var prof)) continue;
                    if (!prof.ConfigType.IsComplexType() && prof.Port <= 0) continue;
                    items.Add(new ServerTestItem
                    {
                        IndexId = p.IndexId, Address = prof.Address, Port = prof.Port, ConfigType = prof.ConfigType, QueueNum = i++,
                        Profile = prof, CoreType = AppManager.Instance.GetCoreType(prof, prof.ConfigType),
                    });
                }
                if (items.Count == 0) continue;
                ServiceLib.Services.ProcessService? proc = null;
                try
                {
                    proc = await CoreManager.Instance.LoadCoreConfigSpeedtest(items);
                    if (proc == null) { Logging.SaveLog($"satra exit probe: test core did not start for {items.Count} config(s)"); continue; }
                    await Task.Delay(1200);
                    await Parallel.ForEachAsync(items.Where(x => x.AllowTest), new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (it, ct) =>
                    {
                        var r = await LookupAsync(it.Port, ct);
                        if (r is { } v)
                        {
                            lock (SatraState.I.Geo) SatraState.I.Geo[keys[it.IndexId!]] = new ExitGeo { Cc = v.cc, Ip = v.ip, At = DateTimeOffset.UtcNow.ToUnixTimeSeconds() };
                            Dispatcher.UIThread.Post(() => SatraCore.I.RaiseChanged());
                        }
                    });
                }
                catch (Exception ex) { Logging.SaveLog("satra exit probe", ex); }
                finally { if (proc != null) await proc.StopAsync(); }
            }
            Dispatcher.UIThread.Post(SatraState.Save);
        }
        finally
        {
            Running = false;
            Gate.Release();
        }
    }
}
