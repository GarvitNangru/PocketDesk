using System.Diagnostics;
using System.Text.Json;

namespace PocketDesk;

/// <summary>Gives the connected device a picture it can read, and puts the PC's screens back afterwards.</summary>
sealed class DeviceScreen
{
    sealed record KeptScale(string Monitor, int Relative);

    static readonly string ScaleFile = Path.Combine(Program.DataDir, "scale-before.json");

    readonly object gate = new();
    Topology.Saved? before;
    Process? guard;
    System.Threading.Timer? retry;
    bool wanted;

    /// <summary>Turns the device's own screen on as the only one. Null if there is none.</summary>
    public Displays.Output? Show(Size size, double density)
    {
        lock (gate)
        {
            Want();
            try
            {
                if (Topology.FindVirtual() is not { } found) return null;
                RestoreScale();
                guard ??= StartGuard();
                before ??= Topology.CaptureMonitors();
                bool change = !Topology.OnlyVirtualActive() || Find(found.Path)?.Bounds.Size != size;
                if (change) Topology.ShowOnlyVirtual(size.Width, size.Height, DisplayDriver.Hz);
                var (path, output) = WaitForActive();
                int scale = Topology.SetScale(path, Percent(density));
                if (change) AppLog.Write($"device screen on: {output.Bounds.Width}x{output.Bounds.Height} at {scale}%");
                return output;
            }
            catch (Exception ex)
            {
                AppLog.Write("device screen failed: " + ex.Message);
                return null;
            }
        }
    }

    /// <summary>Leaves the PC's monitors on and enlarges the shown one so it is readable on the device.</summary>
    public Displays.Output Mirror(int monitor, double density)
    {
        lock (gate)
        {
            Want();
            if (before != null) { PutBack(before); before = null; }
            var outputs = Displays.List();
            var output = outputs[Math.Clamp(monitor, 0, outputs.Count - 1)];
            try { Enlarge(output.DeviceName, Percent(density)); }
            catch (Exception ex) { AppLog.Write("enlarging the monitor failed: " + ex.Message); }
            return output;
        }
    }

    public void Hide() { lock (gate) { wanted = false; HideLocked(); } }

    static int Percent(double density) => (int)Math.Round(density * 100);

    void Want()
    {
        wanted = true;
        retry?.Dispose();
        retry = null;
    }

    void HideLocked()
    {
        if (before == null && guard == null) return;
        try
        {
            if (before != null) PutBack(before);
            RestoreScale();
        }
        catch (Exception ex)
        {
            // Windows refuses while a permission prompt or the lock screen is up.
            if (retry == null) AppLog.Write("monitors not back yet, trying again: " + ex.Message);
            retry ??= new(_ => { lock (gate) if (!wanted) HideLocked(); }, null, 1000, 1000);
            return;
        }
        retry?.Dispose();
        retry = null;
        before = null;
        try { guard?.Kill(); } catch (InvalidOperationException) { }
        guard?.Dispose();
        guard = null;
        AppLog.Write("device gone, screens as before");
    }

    /// <summary>After a crash or an update the device's screen or scale can still be in place without a device.</summary>
    public static void EnsureOff()
    {
        try
        {
            if (Topology.FindVirtual() is { Active: true }) PutBack(Topology.CaptureMonitors());
            RestoreScale();
        }
        catch (Exception ex) { AppLog.Write("screen check failed: " + ex.Message); }
    }

    static void PutBack(Topology.Saved saved)
    {
        try { if (saved.Paths.Length > 0) { Topology.Restore(saved); return; } }
        catch (Exception ex) { AppLog.Write("exact restore failed, using defaults: " + ex.Message); }
        Topology.ShowPhysical();
    }

    static (Topology.Path, Displays.Output) WaitForActive()
    {
        for (int i = 0; i < 50; i++)
        {
            if (Topology.FindVirtual() is { Active: true } v && Find(v.Path) is { } output) return (v.Path, output);
            Thread.Sleep(100);
        }
        throw new InvalidOperationException("the screen did not turn on");
    }

    static Displays.Output? Find(Topology.Path p)
    {
        string name = Topology.SourceDevice(p);
        return Displays.List().FirstOrDefault(o => o.DeviceName == name && !o.Bounds.IsEmpty);
    }

    // ---- scale of a mirrored monitor: Windows remembers it, so the old value is kept on disk -------

    void Enlarge(string device, int percent)
    {
        if (Topology.FindActive(p => Topology.SourceDevice(p) == device) is not { } path) return;
        string monitor = Topology.MonitorId(path);
        var kept = ReadScale();
        if (kept != null && kept.Monitor != monitor) { RestoreScale(); kept = null; }
        int normal = kept?.Relative ?? Topology.RelativeScale(path);
        if (kept == null) File.WriteAllText(ScaleFile, JsonSerializer.Serialize(new KeptScale(monitor, normal)));
        guard ??= StartGuard();
        Topology.SetScale(path, percent, normal);
    }

    static KeptScale? ReadScale()
    {
        try { return File.Exists(ScaleFile) ? JsonSerializer.Deserialize<KeptScale>(File.ReadAllText(ScaleFile)) : null; }
        catch (JsonException) { return null; }
    }

    static void RestoreScale()
    {
        if (ReadScale() is not { } kept || Topology.FindActive(p => Topology.MonitorId(p) == kept.Monitor) is not { } path) return;
        Topology.SetRelativeScale(path, kept.Relative);
        File.Delete(ScaleFile);
    }

    // ---- guard: a second process that puts everything back if this one dies ------------------------

    static Process StartGuard()
    {
        var p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--guard " + Environment.ProcessId)
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        if (p.StandardOutput.ReadLine() != "ready") throw new InvalidOperationException("the monitor guard did not start");
        return p;
    }

    public static int RunGuard(int parentId)
    {
        using var parent = Process.GetProcessById(parentId);
        var saved = Topology.CaptureMonitors();
        Console.Out.WriteLine("ready");
        Console.Out.Flush();
        parent.WaitForExit();
        while (true)
        {
            try
            {
                if (Topology.FindVirtual() is { Active: true }) PutBack(saved);
                RestoreScale();
                return 0;
            }
            catch (InvalidOperationException) { Thread.Sleep(1000); }
        }
    }
}
