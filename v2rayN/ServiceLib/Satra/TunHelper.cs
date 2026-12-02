using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace ServiceLib.Satra;

/// <summary>
/// Privileged TUN helper (like OpenVPN's service): installed once as root (Linux systemd) or LocalSystem (Windows service).
/// The unprivileged app sends only a sing-box TUN config; the helper validates/sanitizes it, runs the packaged sing-box
/// from a fixed path, checks connectivity (auto-rollback within ~10 s), and tears down routes/DNS on stop, on client
/// disconnect/crash and on helper exit. No arbitrary commands are accepted.
/// Protocol: one JSON line per request: {"op":"ping"} | {"op":"start","config":"..."} | {"op":"stop"}; reply one JSON line.
/// </summary>
public static class TunHelper
{
    public const int ProtocolVersion = 1;
    public const string SocketPath = "/run/satran/helper.sock";
    public const string PipeName = "satran-helper";
    public const string AllowFile = "/etc/satran/helper.allow";
    /// <summary>
    /// Connectivity probes, IP literals first: the tunnel must be proven by traffic that needs no DNS.
    /// On networks where the TUN's own resolver (DoH through the proxy) is slow or blocked, the former
    /// domain-only probes failed and every TUN start rolled back ("no connectivity within 10 s").
    /// </summary>
    public static readonly string[] CheckUrls =
    [
        "http://1.1.1.1/",                  // IPv4 literal: no DNS involved
        "http://104.16.132.229/",           // Cloudflare anycast IPv4 literal
        "http://cp.cloudflare.com/generate_204",
        "http://www.gstatic.com/generate_204",
    ];
    public static readonly string[] PrivateRanges = ["10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "169.254.0.0/16", "100.64.0.0/10", "fe80::/10", "fd00::/8"];

    // ---------------- validation (pure, unit-testable) ----------------
    private static readonly HashSet<string> AllowedOutbounds = ["socks", "http", "direct", "block", "dns", "selector", "urltest"];

    /// <summary>Returns the sanitized config to run as root, or throws <see cref="InvalidDataException"/>.</summary>
    public static string Sanitize(string json, string runDir)
    {
        if (json.Length > 4 * 1024 * 1024) throw new InvalidDataException("config too large");
        var root = JsonNode.Parse(json) as JsonObject ?? throw new InvalidDataException("not an object");

        var inbounds = root["inbounds"] as JsonArray ?? throw new InvalidDataException("no inbounds");
        var tunCount = 0;
        foreach (var ib in inbounds)
        {
            var t = (string?)ib?["type"];
            if (t != "tun") throw new InvalidDataException($"inbound '{t}' not allowed");
            tunCount++;
            var tun = (JsonObject)ib!;
            var ex = tun["route_exclude_address"] as JsonArray ?? new JsonArray();
            var have = ex.Select(x => (string?)x).ToHashSet();
            foreach (var r in PrivateRanges) if (!have.Contains(r)) ex.Add(r);
            tun["route_exclude_address"] = ex;
            var name = (string?)tun["interface_name"];
            if (name != null && !System.Text.RegularExpressions.Regex.IsMatch(name, "^[A-Za-z0-9_\\-]{1,15}$")) throw new InvalidDataException("bad interface_name");
        }
        if (tunCount != 1) throw new InvalidDataException("exactly one tun inbound required");

        foreach (var ob in root["outbounds"] as JsonArray ?? [])
        {
            var t = (string?)ob?["type"];
            if (t == null || !AllowedOutbounds.Contains(t)) throw new InvalidDataException($"outbound '{t}' not allowed");
            if (t is "socks" or "http")
            {
                var s = (string?)ob!["server"];
                if (s is not ("127.0.0.1" or "::1" or "localhost")) throw new InvalidDataException("proxy outbound must be loopback");
            }
        }
        if (root["endpoints"] is JsonArray eps && eps.Count > 0) throw new InvalidDataException("endpoints not allowed");

        if (root["log"] is JsonObject log) log.Remove("output");

        if (root["experimental"] is JsonObject exp)
        {
            foreach (var k in exp.Select(p => p.Key).ToList())
                if (k is not ("cache_file" or "clash_api")) exp.Remove(k);
            if (exp["cache_file"] is JsonObject cf) { cf["path"] = Path.Combine(runDir, "cache.db"); }
            if (exp["clash_api"] is JsonObject ca)
            {
                var ctl = (string?)ca["external_controller"];
                var keep = new JsonObject();
                if (ctl != null && (ctl.StartsWith("127.0.0.1:") || ctl.StartsWith("[::1]:"))) keep["external_controller"] = ctl;
                if (ca["secret"] is JsonNode sec) keep["secret"] = sec.DeepClone();
                exp["clash_api"] = keep;
            }
        }

        if (root["route"] is JsonObject route && route["rule_set"] is JsonArray rs)
        {
            foreach (var r in rs)
            {
                if ((string?)r?["type"] != "local") continue;
                var p = (string?)r!["path"] ?? "";
                if (!(p.EndsWith(".srs") || p.EndsWith(".json")) || p.Contains("..") || !Path.IsPathRooted(p)) throw new InvalidDataException("bad rule_set path");
            }
        }
        return root.ToJsonString();
    }

    // ---------------- client (unprivileged app) ----------------
    private static Stream? _session;
    private static StreamReader? _rd;

    private static Stream? Connect(int timeoutMs)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var p = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous); // async: a pending read must never block the stop write (Windows sync-handle I/O is serialized)
                p.Connect(timeoutMs);
                return p;
            }
            if (!File.Exists(SocketPath)) return null;
            var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            s.Connect(new UnixDomainSocketEndPoint(SocketPath));
            return new NetworkStream(s, true);
        }
        catch { return null; }
    }

    private static async Task<JsonObject?> Call(Stream s, StreamReader rd, JsonObject req, int timeoutMs)
    {
        var line = System.Text.Encoding.UTF8.GetBytes(req.ToJsonString() + "\n");
        await s.WriteAsync(line);
        await s.FlushAsync();
        using var cts = new CancellationTokenSource(timeoutMs);
        var resp = await rd.ReadLineAsync(cts.Token);
        return resp == null ? null : JsonNode.Parse(resp) as JsonObject;
    }

    /// <summary>True when an installed helper answers and accepts this user.</summary>
    public static async Task<bool> AvailableAsync()
    {
        if (Environment.GetEnvironmentVariable("SATRA_NO_HELPER") == "1") return false;
        using var s = Connect(400);
        if (s == null) return false;
        try
        {
            using var rd = new StreamReader(s, leaveOpen: true);
            var r = await Call(s, rd, new JsonObject { ["op"] = "ping" }, 2000);
            return (bool?)r?["ok"] == true;
        }
        catch { return false; }
    }

    /// <summary>Starts TUN via the helper. The session stays open; closing it (or the app dying) tears TUN down.</summary>
    public static async Task<(bool ok, string? err)> StartAsync(string config)
    {
        await StopAsync();
        var gen = Volatile.Read(ref _gen);
        Logging.SaveLog($"TunHelper: start requested (gen {gen})");
        var s = Connect(1000);
        if (s == null) return (false, "helper unavailable");
        var rd = new StreamReader(s, leaveOpen: true);
        try
        {
            var r = await Call(s, rd, new JsonObject { ["op"] = "start", ["config"] = config }, 25000);
            if ((bool?)r?["ok"] == true)
            {
                if (Volatile.Read(ref _gen) != gen)
                {
                    // user disconnected (or another start began) while the helper was bringing TUN up:
                    // never leave a tunnel running with no core behind it.
                    try { await s.WriteAsync(System.Text.Encoding.UTF8.GetBytes("{\"op\":\"stop\"}\n")); await s.FlushAsync(); await rd.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(6)); } catch { }
                    s.Dispose();
                    Logging.SaveLog("TunHelper: start came up after cancel -> stopped");
                    return (false, "cancelled");
                }
                _session = s; _rd = rd;
                Logging.SaveLog("TunHelper: session open");
                _monitor = Task.Run(async () =>
                {
                    try { while (await rd.ReadLineAsync() is { } l && !l.Contains("\"ok\"")) { } } catch { }
                    if (ReferenceEquals(_session, s)) { _session = null; _rd = null; s.Dispose(); SessionLost?.Invoke(); }
                });
                return (true, null);
            }
            s.Dispose();
            return (false, (string?)r?["err"] ?? "no reply");
        }
        catch (Exception ex) { s.Dispose(); return (false, ex.Message); }
    }

    // ---------------- system-proxy crash guard ----------------
    private static Stream? _guard;

    /// <summary>
    /// Ask the helper to watch a system-proxy session: the guard pipe stays open while the OS proxy is on, and if
    /// this process dies the helper clears any loaded user's proxy pointing at <paramref name="port"/>. Best effort —
    /// without the helper (or on non-Windows) the proxy is still cleared at the next start-up.
    /// </summary>
    public static async Task<bool> ArmProxyGuardAsync(int port)
    {
        await DisarmProxyGuardAsync();
        if (port <= 0) return false;
        var s = Connect(800);
        if (s == null) return false;
        try
        {
            var rd = new StreamReader(s, leaveOpen: true);
            var r = await Call(s, rd, new JsonObject { ["op"] = "proxyguard", ["port"] = port }, 2000);
            if ((bool?)r?["ok"] != true) { s.Dispose(); return false; }
            _guard = s;
            // hold the session open; a null read means the helper let go (restart), nothing to do here
            _ = Task.Run(async () => { try { while (await rd.ReadLineAsync() != null) { } } catch { } });
            return true;
        }
        catch { try { s.Dispose(); } catch { } return false; }
    }

    /// <summary>Clean release: the OS proxy is already cleared, so the helper must not clear anything on exit.</summary>
    public static async Task DisarmProxyGuardAsync()
    {
        var s = Interlocked.Exchange(ref _guard, null);
        if (s == null) return;
        try
        {
            using var cts = new CancellationTokenSource(1000);
            await s.WriteAsync(System.Text.Encoding.UTF8.GetBytes("{\"op\":\"proxyguard\",\"port\":0}\n"), cts.Token);
            await s.FlushAsync(cts.Token);
            await Task.Delay(50);
        }
        catch { }
        try { s.Dispose(); } catch { }
    }

    public static bool Active => _session != null;
    private static Task? _monitor;
    /// <summary>Raised when the helper ended the session on its own (helper restarted, core died); TUN is already torn down.</summary>
    public static Action? SessionLost;

    private static int _gen;
    /// <summary>Invalidates any start still in flight (its tunnel is stopped as soon as it comes up).</summary>
    public static void CancelPending() => Interlocked.Increment(ref _gen);

    public static async Task StopAsync()
    {
        CancelPending();
        var s = _session; var m = _monitor;
        _session = null; _rd = null;
        if (s == null) return;
        Logging.SaveLog("TunHelper: stop");
        try
        {
            // bounded: if the stop cannot be delivered, closing the pipe below makes the helper tear down anyway
            using var cts = new CancellationTokenSource(3000);
            await s.WriteAsync(System.Text.Encoding.UTF8.GetBytes("{\"op\":\"stop\"}\n"), cts.Token);
            await s.FlushAsync(cts.Token);
            if (m != null) await Task.WhenAny(m, Task.Delay(6000));
        }
        catch (Exception ex) { Logging.SaveLog("TunHelper: stop not delivered, closing session: " + ex.Message); }
        try { s.Dispose(); } catch { }
    }

    /// <summary>
    /// Connectivity check used for auto-rollback: any HTTP answer at all means the tunnel carries traffic.
    /// Only IPv4 is probed (an IPv6-only failure must not tear down a working tunnel) and any status below
    /// 500 counts, because an IP literal answers with 301/400 instead of 204.
    /// </summary>
    public static async Task<bool> ConnectivityOkAsync(TimeSpan deadline)
    {
        using var h = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(3),
            ConnectCallback = async (ctx, ct) =>
            {
                // IPv4 only: the exit often has no IPv6, and HttpClient would otherwise prefer the AAAA answer.
                var addrs = await System.Net.Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, System.Net.Sockets.AddressFamily.InterNetwork, ct);
                var s = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await s.ConnectAsync(new System.Net.IPEndPoint(addrs[0], ctx.DnsEndPoint.Port), ct);
                    return new System.Net.Sockets.NetworkStream(s, ownsSocket: true);
                }
                catch { s.Dispose(); throw; }
            },
        })
        { Timeout = TimeSpan.FromSeconds(3) };
        var end = DateTime.UtcNow + deadline;
        while (DateTime.UtcNow < end)
        {
            // Probe every target at once: the first HTTP answer wins, so a working tunnel is confirmed in a
            // second instead of walking a list that may hold a dead host for 3 s each.
            using var cts = new CancellationTokenSource(end - DateTime.UtcNow);
            var probes = CheckUrls.Select(async u =>
            {
                try { using var r = await h.GetAsync(u, cts.Token); return (int)r.StatusCode < 500; }
                catch { return false; }
            }).ToList();
            var answers = await Task.WhenAll(probes);
            if (answers.Any(ok => ok)) return true;
            await Task.Delay(500);
        }
        return false;
    }

    // ---------------- server (root / LocalSystem) ----------------
    private static Process? _core;
    private static Stream? _owner;
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static string RunDir => OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SatraN", "helper") : "/run/satran";
    private static string CoreExe => OperatingSystem.IsWindows() ? Path.Combine(AppContext.BaseDirectory, "bin", "sing_box", "sing-box.exe") : "/opt/satran/bin/sing_box/sing-box";
    private static string LogPath => Path.Combine(RunDir, "core.log");
    public static Action<string> Log = m => Console.Error.WriteLine($"{DateTime.Now:HH:mm:ss} {m}");

    public static int RunServer(CancellationToken stop)
    {
        Directory.CreateDirectory(RunDir);
        ProxyGuard.Log = Log;
        Cleanup();
        stop.Register(() => { StopCore().Wait(); });
        try
        {
            if (OperatingSystem.IsWindows()) ServeWindows(stop).Wait();
            else ServeUnix(stop).Wait();
        }
        catch (AggregateException) when (stop.IsCancellationRequested) { }
        StopCore().Wait();
        return 0;
    }

    private static async Task ServeUnix(CancellationToken stop)
    {
        File.Delete(SocketPath);
        using var ls = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        ls.Bind(new UnixDomainSocketEndPoint(SocketPath));
        File.SetUnixFileMode(SocketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite);
        ls.Listen(8);
        Log("listening on " + SocketPath);
        while (!stop.IsCancellationRequested)
        {
            var c = await ls.AcceptAsync(stop);
            var uid = PeerUid(c);
            if (!UidAllowed(uid)) { Log($"rejected uid {uid}"); c.Dispose(); continue; }
            _ = Task.Run(() => Session(new NetworkStream(c, true), $"uid {uid}"));
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static async Task ServeWindows(CancellationToken stop)
    {
        var sec = new PipeSecurity();
        sec.AddAccessRule(new PipeAccessRule(new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
        sec.AddAccessRule(new PipeAccessRule(new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
        sec.AddAccessRule(new PipeAccessRule(new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, System.Security.AccessControl.AccessControlType.Allow));
        sec.AddAccessRule(new PipeAccessRule(new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, System.Security.AccessControl.AccessControlType.Deny));
        while (!stop.IsCancellationRequested)
        {
            var p = NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, sec);
            await p.WaitForConnectionAsync(stop);
            _ = Task.Run(() => Session(p, "pipe client"));
        }
    }

    private static Stream? _guardOwner;

    private static async Task Session(Stream s, string who)
    {
        var owns = false;
        var guardPort = 0;
        try
        {
            using var rd = new StreamReader(s, leaveOpen: true);
            while (true)
            {
                var line = await rd.ReadLineAsync();
                if (line == null) break;
                JsonObject resp;
                try
                {
                    var req = JsonNode.Parse(line) as JsonObject;
                    switch ((string?)req?["op"])
                    {
                        case "ping": resp = new JsonObject { ["ok"] = true, ["v"] = ProtocolVersion }; break;
                        case "start":
                            var (ok, err) = await StartCore((string?)req!["config"] ?? "");
                            owns = ok;
                            if (ok) _owner = s;
                            resp = new JsonObject { ["ok"] = ok, ["err"] = err };
                            Log($"{who} start -> {(ok ? "ok" : err)}");
                            break;
                        case "stop":
                            await StopCore(); owns = false;
                            resp = new JsonObject { ["ok"] = true };
                            Log($"{who} stop");
                            break;
                        case "proxyguard":
                            // system proxy armed on this session: if this pipe dies with the app, clear the OS proxy
                            var gp = (int?)req?["port"] ?? 0;
                            guardPort = gp > 0 ? gp : 0;
                            if (guardPort > 0) _guardOwner = s;
                            resp = new JsonObject { ["ok"] = true };
                            Log($"{who} proxy guard -> {(guardPort > 0 ? "armed on " + guardPort : "disarmed")}");
                            break;
                        default: resp = new JsonObject { ["ok"] = false, ["err"] = "unknown op" }; break;
                    }
                }
                catch (Exception ex) { resp = new JsonObject { ["ok"] = false, ["err"] = ex.Message }; }
                await s.WriteAsync(System.Text.Encoding.UTF8.GetBytes(resp.ToJsonString() + "\n"));
                await s.FlushAsync();
            }
        }
        catch { }
        finally
        {
            // client went away (disconnect, crash, kill): never leave the network broken
            if (owns && ReferenceEquals(_owner, s)) { _owner = null; Log($"{who} gone -> teardown"); await StopCore(); }
            // system proxy left on by a dead app: point the users back to a direct connection (TUN has its own teardown)
            if (guardPort > 0 && ReferenceEquals(_guardOwner, s))
            {
                _guardOwner = null;
                var n = ProxyGuard.Clear(guardPort);
                Log($"{who} gone with system proxy on -> cleared {n} profile(s)");
            }
            s.Dispose();
        }
    }

    private static async Task<(bool, string?)> StartCore(string config)
    {
        await Gate.WaitAsync();
        try
        {
            await StopCoreLocked();
            var clean = Sanitize(config, RunDir);
            var cfg = Path.Combine(RunDir, "tun.json");
            File.WriteAllText(cfg, clean);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(cfg, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var psi = new ProcessStartInfo(CoreExe) { WorkingDirectory = RunDir, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var a in new[] { "run", "-c", cfg, "-D", RunDir, "--disable-color" }) psi.ArgumentList.Add(a);
            try { _log?.Dispose(); } catch { }
            // shared + owned: a previous session's writer must never block the next start (Windows sharing violation)
            var log = new StreamWriter(new FileStream(LogPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { AutoFlush = true };
            _log = log;
            var p = Process.Start(psi)!;
            p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) { try { log.WriteLine(e.Data); } catch { } } };
            p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) { try { log.WriteLine(e.Data); } catch { } } };
            p.BeginOutputReadLine(); p.BeginErrorReadLine();
            _core = p;
            p.EnableRaisingEvents = true;
            p.Exited += (_, _) =>
            {
                if (!ReferenceEquals(_core, p)) return;
                Log("core exited unexpectedly -> teardown");
                var own = _owner;
                _ = Task.Run(async () =>
                {
                    await Gate.WaitAsync();
                    try { if (ReferenceEquals(_core, p)) await StopCoreLocked(); } finally { Gate.Release(); }
                    if (ReferenceEquals(_owner, own)) { _owner = null; try { own?.Dispose(); } catch { } }
                });
            };
            await Task.Delay(1200);
            if (p.HasExited) { var tail = Tail(); await StopCoreLocked(); return (false, "core exited: " + tail); }
            if (!await ConnectivityOkAsync(ServiceLib.Manager.CoreManager.TunProbeBudget))
            {
                var tail = Tail();
                await StopCoreLocked();
                return (false, "rollback: no connectivity within " + (int)ServiceLib.Manager.CoreManager.TunProbeBudget.TotalSeconds + " s (" + tail + ")");
            }
            return (true, null);
        }
        catch (InvalidDataException ex) { return (false, "rejected: " + ex.Message); }
        finally { Gate.Release(); }
    }

    private static string Tail()
    {
        try
        {
            using var fs = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var r = new StreamReader(fs);
            var l = r.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            return string.Join(" | ", l.TakeLast(3)).Trim();
        }
        catch { return ""; }
    }

    private static StreamWriter? _log;

    private static async Task StopCore() { await Gate.WaitAsync(); try { await StopCoreLocked(); } finally { Gate.Release(); } }

    [DllImport("libc", EntryPoint = "kill")] private static extern int SysKill(int pid, int sig);

    private static async Task StopCoreLocked()
    {
        var p = _core; _core = null;
        if (p != null)
        {
            try
            {
                if (!p.HasExited)
                {
                    if (!OperatingSystem.IsWindows()) SysKill(p.Id, 15);
                    else p.Kill(true);
                    for (var i = 0; i < 30 && !p.HasExited; i++) await Task.Delay(100);
                    if (!p.HasExited) p.Kill(true);
                }
            }
            catch { }
            p.Dispose();
        }
        var lg = _log; _log = null;
        if (lg != null) { try { lock (lg) lg.Dispose(); } catch { } }
        Cleanup();
    }

    /// <summary>Removes anything a crashed core could have left behind (Linux: sing-box auto_route rules, tun link, resolved DNS).</summary>
    private static void Cleanup()
    {
        if (OperatingSystem.IsWindows())
        {
            // A crashed/killed session can leave a sing-box behind that still holds cache.db; every later start
            // then dies with "initialize cache-file: timeout" and the app reconnects in a loop. Only our own
            // binary (same path as CoreExe) is touched.
            try
            {
                foreach (var p in Process.GetProcessesByName("sing-box"))
                {
                    try
                    {
                        if (!string.Equals(p.MainModule?.FileName, CoreExe, StringComparison.OrdinalIgnoreCase)) continue;
                        if (p.Id == _core?.Id) continue;
                        p.Kill(true);
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
            }
            catch { }
            return;
        }
        var ip = File.Exists("/usr/sbin/ip") ? "/usr/sbin/ip" : "/sbin/ip";
        foreach (var fam in new[] { "-4", "-6" })
            for (var pref = 9000; pref <= 9010; pref++)
                for (var k = 0; k < 4 && Run(ip, fam, "rule", "del", "pref", pref.ToString()) == 0; k++) { }
        if (Directory.Exists("/sys/class/net/singbox_tun")) Run(ip, "link", "del", "singbox_tun");
    }

    private static int Run(string exe, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            p.WaitForExit(3000);
            return p.ExitCode;
        }
        catch { return -1; }
    }

    // ---- Linux peer credentials / ACL ----
    private static int PeerUid(Socket s)
    {
        try
        {
            var buf = new byte[12]; // struct ucred { pid_t pid; uid_t uid; gid_t gid; }
            s.GetRawSocketOption(1 /*SOL_SOCKET*/, 17 /*SO_PEERCRED*/, buf);
            return BitConverter.ToInt32(buf, 4);
        }
        catch { return -1; }
    }

    public static bool UidAllowed(int uid, string allowFile = AllowFile, string passwd = "/etc/passwd", string group = "/etc/group")
    {
        if (uid == 0) return true;
        if (uid < 0) return false;
        string? name = null;
        try { name = File.ReadLines(passwd).Select(l => l.Split(':')).FirstOrDefault(f => f.Length > 2 && f[2] == uid.ToString())?[0]; } catch { }
        try
        {
            foreach (var raw in File.ReadLines(allowFile))
            {
                var l = raw.Trim();
                if (l.Length == 0 || l.StartsWith('#')) continue;
                if (l == uid.ToString() || (name != null && l == name)) return true;
            }
        }
        catch { }
        try
        {
            var g = File.ReadLines(group).Select(l => l.Split(':')).FirstOrDefault(f => f.Length > 3 && f[0] == "satran");
            if (g != null && name != null && g[3].Split(',').Contains(name)) return true;
        }
        catch { }
        return false;
    }
}
