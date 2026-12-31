using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace PocketDesk;

/// <summary>One connected device. Receives input messages, sends video with a small, drop-on-congestion queue.</summary>
sealed class ClientSession
{
    readonly HostServer host;
    readonly WebSocket ws;
    public string Remote { get; }
    public string Name { get; private set; } = "device";
    /// <summary>The device's own screen in pixels, and how many pixels it packs into one layout unit.</summary>
    public Size Screen { get; private set; }
    public double Density { get; private set; } = 1;

    /// <summary>Left on purpose, so the PC's monitors can come back at once.</summary>
    public bool Leaving { get; private set; }

    volatile bool approved;
    JsonElement hello;
    string key = "", nonce = "";
    Task? login;
    readonly object qlock = new();
    readonly Queue<(byte[] Data, WebSocketMessageType Type, bool Frame)> queue = new();
    readonly SemaphoreSlim signal = new(0);
    int queuedFrames;
    bool needKey = true;
    int diagLogs;
    readonly CancellationTokenSource cts = new();

    // ~130 ms at 60 fps. Wi-Fi often stalls for a few frames and recovers on its own; only skip when it doesn't.
    const int MaxQueuedFrames = 8;
    const int MaxMessage = 64 * 1024;

    public ClientSession(HostServer host, WebSocket ws, string remote)
    {
        this.host = host;
        this.ws = ws;
        Remote = remote;
    }

    public async Task RunAsync(CancellationToken aborted)
    {
        using var link = CancellationTokenSource.CreateLinkedTokenSource(aborted, cts.Token);
        var ct = link.Token;
        var sender = Task.Run(() => SendLoop(ct));
        _ = Task.Delay(TimeSpan.FromMinutes(3), ct).ContinueWith(_ => { if (!approved) cts.Cancel(); }, TaskContinuationOptions.OnlyOnRanToCompletion);
        var buf = new byte[16 * 1024];
        using var ms = new MemoryStream();
        try
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var r = await ws.ReceiveAsync(buf, ct);
                if (r.MessageType == WebSocketMessageType.Close) break;
                if (ms.Length + r.Count > MaxMessage) { AppLog.Write($"message too large from {Remote}, disconnecting"); break; }
                ms.Write(buf, 0, r.Count);
                if (!r.EndOfMessage) continue;
                if (r.MessageType == WebSocketMessageType.Text && ms.Length > 0)
                {
                    try { Handle(ms.GetBuffer().AsMemory(0, (int)ms.Length)); }
                    catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
                    { AppLog.Write("bad message: " + ex.Message); }
                }
                ms.SetLength(0);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        finally
        {
            cts.Cancel();
            try { await sender; } catch { }
            try { if (login != null) await login; }
            catch (OperationCanceledException) { }
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); } catch { }
        }
    }

    void Handle(ReadOnlyMemory<byte> json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        string t = Str(r, "t");
        if (t == "ping") { SendText(new { t = "pong", c = r.GetProperty("c").GetDouble(), s = HostServer.NowMs }); return; }
        if (t == "hello") { Hello(r); return; }
        if (t == "proof" && nonce != "" && login == null) { login = LoginAsync(Str(r, "sig")); return; }
        if (t == "bye") { Leaving = true; cts.Cancel(); return; }
        if (!approved) return;

        var inp = host.Input;
        switch (t)
        {
            case "pen": inp.Pen(Str(r, "e"), ReadPts(r), Bool(r, "er"), Bool(r, "bb")); break;
            case "mm": inp.MouseMove(r.GetProperty("x").GetDouble(), r.GetProperty("y").GetDouble()); break;
            case "mr": inp.MouseRel((int)r.GetProperty("dx").GetDouble(), (int)r.GetProperty("dy").GetDouble()); break;
            case "mb":
                inp.MouseButton(Str(r, "b"), Bool(r, "d"),
                    r.TryGetProperty("x", out var x) ? x.GetDouble() : null,
                    r.TryGetProperty("y", out var y) ? y.GetDouble() : null);
                break;
            case "wh":
                inp.Wheel(r.GetProperty("d").GetInt32(), Bool(r, "h"),
                    r.TryGetProperty("x", out var wx) ? wx.GetDouble() : null,
                    r.TryGetProperty("y", out var wy) ? wy.GetDouble() : null);
                break;
            case "k": inp.Key(Str(r, "k"), Bool(r, "d")); break;
            case "kc": inp.Combo(Str(r, "k")); break;
            case "txt": inp.TypeText(Str(r, "s")); break;
            case "touch":
                inp.Touch(ReadTouches(r));
                break;
            case "diag":
                if (diagLogs++ < 200) AppLog.Write($"{Name}: {Clean(Str(r, "msg"), "?", 160)}");
                break;
            case "rel": inp.ReleaseAll(); break;
            case "kf": host.RequestKeyframe(); break;
            case "cfg": host.ApplyClientConfig(r); break;
        }
    }

    void Hello(JsonElement r)
    {
        if (nonce != "") return;
        key = Str(r, "key");
        if (!Devices.IsValidKey(key))
        {
            SendText(new { t = "error", msg = "PocketDesk was updated. Reload this page." });
            cts.CancelAfter(500);
            return;
        }
        hello = r.Clone();
        Name = Clean(Str(r, "name"), "device");
        if (r.TryGetProperty("w", out var w) && r.TryGetProperty("h", out var h) && w.TryGetInt32(out int sw) && h.TryGetInt32(out int sh)
            && sw is > 0 and < 20000 && sh is > 0 and < 20000) Screen = DisplayDriver.Fit(sw, sh);
        if (r.TryGetProperty("d", out var d) && d.TryGetDouble(out double density)) Density = Math.Clamp(density, 1, 5);
        nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        SendText(new { t = "prove", nonce });
    }

    async Task LoginAsync(string signature)
    {
        if (!Devices.Proves(key, nonce, signature))
        {
            AppLog.Write($"refused {Name} ({Remote}): it could not prove who it is");
            cts.Cancel();
            return;
        }
        if (!host.Devices.IsKnown(key))
        {
            int code = RandomNumberGenerator.GetInt32(1000, 10000);
            SendText(new { t = "pending", code });
            if (!await host.AskApproval(Name, Remote, code, cts.Token))
            {
                if (cts.IsCancellationRequested) return;
                AppLog.Write($"denied {Name} ({Remote})");
                SendText(new { t = "denied" });
                cts.CancelAfter(500);
                return;
            }
            host.Devices.Add(key, Name, Remote);
        }
        if (cts.IsCancellationRequested) return;
        await host.OfferScreenSize(this);
        if (cts.IsCancellationRequested) return;
        approved = true;
        host.ApplyClientConfig(hello, restart: false); // Attach restarts the stream anyway
        SendScreenInfo();
        host.Attach(this);
    }

    public void SendScreenInfo()
    {
        var b = host.Streamer.Bounds;
        SendText(new
        {
            t = "hello",
            pc = Environment.MachineName,
            w = b.Width,
            h = b.Height,
            fps = host.Cfg.Fps,
            br = host.Cfg.BitrateMbps,
            fit = host.Cfg.FitDevice,
            canFit = DisplayDriver.Sizes().Count > 0,
        });
    }

    public void Kick()
    {
        approved = false;
        Leaving = true;
        SendText(new { t = "kicked" });
        cts.CancelAfter(300);
    }

    // ---- outgoing ----------------------------------------------------------------------------

    public void SendText(object o)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(o);
        lock (qlock) queue.Enqueue((bytes, WebSocketMessageType.Text, false));
        signal.Release();
    }

    public void EnqueueConfig(byte[] msg)
    {
        if (!approved) return;
        lock (qlock)
        {
            DropQueuedFrames();
            queue.Enqueue((msg, WebSocketMessageType.Binary, false));
            needKey = true;
        }
        signal.Release();
    }

    public void EnqueueFrame(byte[] msg, bool key)
    {
        if (!approved) return;
        bool askKey = false, queued = false;
        lock (qlock)
        {
            if (key) { DropQueuedFrames(); needKey = false; }
            else if (needKey) return;
            else if (queuedFrames >= MaxQueuedFrames)
            {
                // Wi-Fi hiccup: throw away the backlog instead of drifting behind, and ask for a fresh keyframe.
                DropQueuedFrames();
                needKey = true;
                askKey = true;
            }
            if (!needKey)
            {
                queue.Enqueue((msg, WebSocketMessageType.Binary, true));
                queuedFrames++;
                queued = true;
            }
        }
        if (askKey) { AppLog.Write("network backlog, skipping to a new keyframe"); host.RequestKeyframe(); }
        if (queued) signal.Release();
    }

    void DropQueuedFrames()
    {
        if (queuedFrames == 0) return;
        int n = queue.Count;
        for (int i = 0; i < n; i++)
        {
            var item = queue.Dequeue();
            if (!item.Frame) queue.Enqueue(item);
        }
        queuedFrames = 0;
    }

    async Task SendLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await signal.WaitAsync(ct);
            (byte[] Data, WebSocketMessageType Type, bool Frame) item;
            lock (qlock)
            {
                if (!queue.TryDequeue(out item)) continue;
                if (item.Frame) queuedFrames--;
            }
            await ws.SendAsync(item.Data, item.Type, true, ct);
        }
    }

    // ---- helpers -----------------------------------------------------------------------------

    static PenPt[] ReadPts(JsonElement r)
    {
        if (r.TryGetProperty("pts", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            var list = new PenPt[arr.GetArrayLength()];
            int i = 0;
            foreach (var p in arr.EnumerateArray())
            {
                int n = p.GetArrayLength();
                list[i++] = new PenPt(p[0].GetDouble(), p[1].GetDouble(),
                    n > 2 ? p[2].GetDouble() : 0, n > 3 ? (int)p[3].GetDouble() : 0, n > 4 ? (int)p[4].GetDouble() : 0);
            }
            return list;
        }
        if (r.TryGetProperty("x", out var x) && r.TryGetProperty("y", out var y))
            return new[] { new PenPt(x.GetDouble(), y.GetDouble(), r.TryGetProperty("p", out var p0) ? p0.GetDouble() : 0, 0, 0) };
        return Array.Empty<PenPt>();
    }

    /// <summary>"pts": [[id, state, x, y], ...]</summary>
    static TouchPt[] ReadTouches(JsonElement r)
    {
        if (!r.TryGetProperty("pts", out var arr) || arr.ValueKind != JsonValueKind.Array) return Array.Empty<TouchPt>();
        var list = new List<TouchPt>();
        foreach (var p in arr.EnumerateArray())
        {
            if (p.ValueKind != JsonValueKind.Array || p.GetArrayLength() < 4) continue;
            list.Add(new TouchPt((int)p[0].GetDouble(), (int)p[1].GetDouble(), p[2].GetDouble(), p[3].GetDouble()));
        }
        return list.ToArray();
    }

    static string Str(JsonElement r, string name) =>
        r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    static bool Bool(JsonElement r, string name) =>
        r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    public static string Clean(string s, string fallback, int max = 40)
    {
        s = new string(s.Where(c => !char.IsControl(c)).Take(max).ToArray()).Trim();
        return s.Length == 0 ? fallback : s;
    }
}
