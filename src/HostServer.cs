using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.Logging;

namespace PocketDesk;

sealed class HostServer
{
    static readonly Stopwatch Clock = Stopwatch.StartNew();
    public static double NowMs => Clock.Elapsed.TotalMilliseconds;

    public readonly AppConfig Cfg;
    public readonly TrayApp Tray;
    public readonly Streamer Streamer;
    public readonly InputInjector Input = new();
    public readonly Devices Devices = new(Path.Combine(Program.DataDir, "devices.json"));

    WebApplication? app;
    readonly object gate = new();
    ClientSession? active;
    long lastRestartTick;
    int quickFailures;
    CancellationTokenSource? idleStop;
    FieldWatcher? fields;
    readonly DeviceScreen screen = new();
    readonly SemaphoreSlim asking = new(1);
    readonly ConcurrentDictionary<string, (long Until, bool Refused)> askAgain = new();
    readonly object stage = new();
    readonly System.Threading.Timer desktopWatch;
    bool stopping;
    volatile bool blocked;
    readonly HashSet<Size> offeredSizes = new();

    // Long enough for a Wi-Fi drop or a quick look at another app, so the PC's monitors don't switch back and forth.
    const int KeepScreenMs = 10_000;

    public HostServer(AppConfig cfg, TrayApp tray)
    {
        Cfg = cfg;
        Tray = tray;
        Streamer = new Streamer(cfg);
        Streamer.OnConfig += m => Active?.EnqueueConfig(m);
        Streamer.OnFrame += (m, key) => { if (key) quickFailures = 0; Active?.EnqueueFrame(m, key); };
        Streamer.OnEnded += OnStreamEnded;
        desktopWatch = new(_ => WatchDesktop(), null, 1000, 1000);
    }

    public ClientSession? Active { get { lock (gate) return active; } }

    public string LanAddress => $"http://{Certs.Ips.FirstOrDefault() ?? "localhost"}:{Cfg.HttpPort}";

    public void Start()
    {
        Certs.Ensure();
        if (Input.LastError != null) AppLog.Write("input: " + Input.LastError);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = Program.BaseDir,
            WebRootPath = Program.WebDir,
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxConcurrentUpgradedConnections = 20;
            k.ListenAnyIP(Cfg.HttpPort);
            k.ListenAnyIP(Cfg.HttpsPort, o => o.UseHttps(Certs.Server));
        });
        var a = builder.Build();

        a.Use((ctx, next) =>
        {
            if (!Certs.IsOwnHost(ctx.Request.Host.Host)) { ctx.Response.StatusCode = 421; return Task.CompletedTask; }
            var h = ctx.Response.Headers;
            h.ContentSecurityPolicy = "default-src 'self'; style-src 'self' 'unsafe-inline'; object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
            h.XContentTypeOptions = "nosniff";
            h["Referrer-Policy"] = "no-referrer";
            return next(ctx);
        });
        a.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(5), KeepAliveTimeout = TimeSpan.FromSeconds(10) });
        var types = new FileExtensionContentTypeProvider();
        types.Mappings[".webmanifest"] = "application/manifest+json";
        a.UseStaticFiles(new StaticFileOptions
        {
            ContentTypeProvider = types,
            OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "no-cache",
        });

        a.MapGet("/", (HttpContext ctx) => SendPage(ctx, ctx.Request.IsHttps || IsLocal(ctx) ? "index.html" : "setup.html"));
        a.MapGet("/setup", (HttpContext ctx) => SendPage(ctx, "setup.html"));
        a.MapGet("/info", (HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            return ctx.Response.WriteAsJsonAsync(new
            {
                ips = IsLocal(ctx) ? Certs.Ips : Array.Empty<string>(),
                httpPort = Cfg.HttpPort,
                httpsPort = Cfg.HttpsPort,
            });
        });
        a.Map("/ws", HandleWs);

        a.StartAsync().GetAwaiter().GetResult();
        app = a;
        AppLog.Write($"listening: http {Cfg.HttpPort}, https {Cfg.HttpsPort}; LAN {string.Join(", ", Certs.Ips)}");
    }

    public void Stop()
    {
        desktopWatch.Dispose();
        lock (stage)
        {
            stopping = true;
            Streamer.Stop();
            screen.Hide();
        }
        try { fields?.Dispose(); } catch { }
        Input.ReleaseAll();
        try { app?.StopAsync().Wait(2000); } catch { }
        Input.Dispose();
    }

    static Task SendPage(HttpContext ctx, string file)
    {
        ctx.Response.ContentType = "text/html; charset=utf-8";
        ctx.Response.Headers.CacheControl = "no-store";
        // A Home Screen web app on iPadOS can keep running an old app.js after an update, even with no-cache.
        string html = File.ReadAllText(Path.Combine(Program.WebDir, file));
        html = html.Replace("src=\"/app.js\"", $"src=\"/app.js?v={Stamp("app.js")}\"")
                   .Replace("href=\"/style.css\"", $"href=\"/style.css?v={Stamp("style.css")}\"");
        return ctx.Response.WriteAsync(html);
    }

    static string Stamp(string file)
    {
        try { return File.GetLastWriteTimeUtc(Path.Combine(Program.WebDir, file)).Ticks.ToString("x"); }
        catch { return "0"; }
    }

    public static bool IsLocal(HttpContext ctx)
    {
        var ip = ctx.Connection.RemoteIpAddress;
        if (ip == null) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        return IPAddress.IsLoopback(ip);
    }

    static string RemoteText(HttpContext ctx)
    {
        var ip = ctx.Connection.RemoteIpAddress;
        if (ip == null) return "?";
        return (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();
    }

    async Task HandleWs(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
        // Browsers let any website open a WebSocket to this PC; only our own page, over https, may control it.
        bool secure = ctx.Request.IsHttps || IsLocal(ctx);
        if (!secure || ctx.Request.Headers.Origin != $"{ctx.Request.Scheme}://{ctx.Request.Host}")
        {
            AppLog.Write($"refused a connection from {RemoteText(ctx)}, page {ClientSession.Clean(ctx.Request.Headers.Origin.ToString(), "none", 100)}");
            ctx.Response.StatusCode = 403;
            return;
        }
        using WebSocket ws = await ctx.WebSockets.AcceptWebSocketAsync();
        var s = new ClientSession(this, ws, RemoteText(ctx));
        try { await s.RunAsync(ctx.RequestAborted); }
        catch (Exception ex) { AppLog.Write("session error: " + ex.Message); }
        finally { Detach(s); }
    }

    // ---- sessions ----------------------------------------------------------------------------

    /// <summary>One question at a time, and a device that was refused has to wait before it can ask again.</summary>
    public async Task<bool> AskApproval(string name, string remote, int code, CancellationToken gone)
    {
        if (askAgain.TryGetValue(remote, out var again) && again.Until - Environment.TickCount64 is > 0 and var wait)
        {
            if (again.Refused) return false;
            await Task.Delay((int)wait, gone);
        }
        if (!await asking.WaitAsync(3000, gone)) return false;
        try
        {
            bool ok = await Tray.AskApproval(name, remote, code, gone);
            bool left = gone.IsCancellationRequested;
            if (!ok) askAgain[remote] = (Environment.TickCount64 + (left ? 3_000 : 30_000), !left);
            return ok;
        }
        finally { asking.Release(); }
    }

    /// <summary>A device shape the driver does not offer yet is added once, with the administrator's permission.</summary>
    public async Task OfferScreenSize(ClientSession s)
    {
        if (!Cfg.FitDevice || s.Screen.IsEmpty || DisplayDriver.Sizes().Count == 0 || DisplayDriver.Closest(s.Screen).Good) return;
        lock (offeredSizes) if (!offeredSizes.Add(s.Screen)) return;
        s.SendText(new { t = "newsize" });
        await Task.Run(() =>
        {
            screen.Hide();
            if (!DisplayDriver.RunElevated($"--setup-screen {s.Screen.Width} {s.Screen.Height}")) return;
            for (int i = 0; i < 50 && Topology.FindVirtual() == null; i++) Thread.Sleep(200);
            Thread.Sleep(1000);
            DeviceScreen.EnsureOff();
        });
    }

    public void Attach(ClientSession s)
    {
        ClientSession? old;
        lock (gate) { old = active; active = s; idleStop?.Cancel(); idleStop = null; }
        if (old != null && old != s) old.Kick();
        AppLog.Write($"attached {s.Name} ({s.Remote})");
        Tray.SetStatus($"Connected: {s.Name} ({s.Remote})", connected: true);
        Input.MouseRel(1, 0); // wakes the display if Windows had turned it off
        Input.MouseRel(-1, 0);
        RestartStream(force: true);

        // Tell the device whenever a text field gets focus on the PC (it opens its keyboard).
        FieldWatcher? existing;
        lock (gate)
        {
            existing = fields;
            if (fields == null)
            {
                fields = new FieldWatcher();
                fields.Changed += (on, id) => Active?.SendText(new { t = "field", on, id });
            }
        }
        if (existing != null && existing.IsTextField) s.SendText(new { t = "field", on = true, id = existing.Serial });
    }

    void Detach(ClientSession s)
    {
        CancellationTokenSource cts;
        lock (gate)
        {
            if (active != s) return;
            active = null;
            idleStop?.Cancel();
            idleStop = cts = new CancellationTokenSource();
        }
        Input.ReleaseAll();
        AppLog.Write($"detached {s.Name}");
        Tray.SetStatus("Waiting for a device");
        _ = Task.Delay(s.Leaving ? 0 : 3000, cts.Token).ContinueWith(t =>
        {
            if (t.IsCanceled) return;
            lock (stage) if (Active == null) Streamer.Stop();
            FieldWatcher? f;
            lock (gate) { f = active == null ? fields : null; if (f != null) fields = null; }
            f?.Dispose();
        }, TaskScheduler.Default);
        _ = Task.Delay(s.Leaving ? 0 : KeepScreenMs, cts.Token).ContinueWith(t =>
        {
            if (t.IsCanceled) return;
            lock (stage)
            {
                if (Active != null) return;
                Streamer.Stop();
                screen.Hide();
            }
        }, TaskScheduler.Default);
    }

    public void DisconnectActive() => Active?.Kick();

    /// <summary>Restarting ffmpeg is the fastest way to get a fresh keyframe (~0.3 s).</summary>
    public void RequestKeyframe() => RestartStream(force: false);

    public void RestartStream(bool force)
    {
        long now = Environment.TickCount64;
        if (!force && now - Interlocked.Read(ref lastRestartTick) < 1000) return;
        Interlocked.Exchange(ref lastRestartTick, now);
        Task.Run(() =>
        {
            lock (stage)
            try
            {
                var s = Active;
                if (s == null || stopping) return;
                if (!Native.DesktopReachable()) { SetBlocked(true); return; }
                blocked = false;
                var own = Cfg.FitDevice && !s.Screen.IsEmpty ? screen.Show(DisplayDriver.Closest(s.Screen).Size, s.Density) : null;
                Streamer.Start(own ?? screen.Mirror(Cfg.Monitor, s.Density));
                Input.SetTarget(Streamer.Bounds);
                Active?.SendScreenInfo();
            }
            catch (Exception ex)
            {
                AppLog.Write("stream start failed: " + ex.Message);
                Active?.SendText(new { t = "error", msg = "Could not start screen capture: " + ex.Message });
            }
        });
    }

    /// <summary>While Windows asks for permission or is locked there is nothing to show, so say so and carry on afterwards.</summary>
    void WatchDesktop()
    {
        if (Active == null || Native.DesktopReachable() != blocked) return;
        SetBlocked(!blocked);
        if (!blocked) RestartStream(true);
    }

    void SetBlocked(bool on)
    {
        if (on != blocked) AppLog.Write(on ? "Windows is locked or asking for permission" : "the desktop is back");
        blocked = on;
        if (on) Active?.SendText(new { t = "blocked", fit = Cfg.FitDevice });
    }

    void OnStreamEnded(bool quick)
    {
        if (Active == null || blocked) return;
        int delay = quick ? Math.Min(10000, 1000 * (1 << Math.Min(4, quickFailures++))) : 500;
        _ = Task.Delay(delay).ContinueWith(_ => { if (Active != null && !Streamer.Running) RestartStream(true); }, TaskScheduler.Default);
    }

    public void ApplyClientConfig(JsonElement r, bool restart = true)
    {
        bool changed = false;
        if (r.TryGetProperty("br", out var br) && br.TryGetInt32(out int b) && b != Cfg.BitrateMbps) { Cfg.BitrateMbps = Math.Clamp(b, 2, 100); changed = true; }
        if (r.TryGetProperty("fps", out var fp) && fp.TryGetInt32(out int f) && f != Cfg.Fps) { Cfg.Fps = Math.Clamp(f, 15, 120); changed = true; }
        if (r.TryGetProperty("mon", out var mo) && mo.TryGetInt32(out int m) && m != Cfg.Monitor) { Cfg.Monitor = Math.Max(0, m); changed = true; }
        if (r.TryGetProperty("fit", out var ft) && ft.ValueKind is JsonValueKind.True or JsonValueKind.False && ft.GetBoolean() != Cfg.FitDevice) { Cfg.FitDevice = ft.GetBoolean(); changed = true; }
        if (changed) { Cfg.Save(); if (restart) RestartStream(true); }
    }

    public void HideDeviceScreen() => screen.Hide();

    public void SetFitDevice(bool on)
    {
        Cfg.FitDevice = on;
        Cfg.Save();
        if (Active != null) RestartStream(true);
    }

    public void SetMonitor(int index)
    {
        if (index == Cfg.Monitor) return;
        Cfg.Monitor = index;
        Cfg.Save();
        if (Active != null) RestartStream(true);
    }
}
