using System.Runtime.InteropServices;

namespace PocketDesk;

/// <summary>Which monitors are on, through the Windows display configuration API.</summary>
static class Topology
{
    public sealed record Saved(Path[] Paths, Mode[] Modes);
    public sealed record VirtualTarget(Path Path, bool Active);

    const string VirtualName = "VDD by MTT";
    const uint InvalidMode = 0xFFFFFFFF;
    const uint PathActive = 1;
    const uint QdcAllPaths = 1, QdcActivePaths = 2;
    const uint SdcApply = 0x80, SdcSupplied = 0x20, SdcSave = 0x200, SdcAllowChanges = 0x400;
    static readonly int[] Scales = { 100, 125, 150, 175, 200, 225, 250, 300, 350, 400, 450, 500 };

    /// <summary>The real monitors as they are now, without the virtual screen.</summary>
    public static Saved CaptureMonitors()
    {
        var (paths, modes) = Query(QdcActivePaths);
        var kept = new List<Mode>();
        var moved = new Dictionary<uint, uint>();
        uint Keep(uint i)
        {
            if (i >= modes.Length) return InvalidMode;
            if (!moved.TryGetValue(i, out uint at)) { moved[i] = at = (uint)kept.Count; kept.Add(modes[i]); }
            return at;
        }
        var real = paths.Where(p => TargetName(p.Target) != VirtualName).ToArray();
        for (int i = 0; i < real.Length; i++)
        {
            real[i].Source.ModeIndex = Keep(real[i].Source.ModeIndex);
            real[i].Target.ModeIndex = Keep(real[i].Target.ModeIndex);
        }
        return new Saved(real, kept.ToArray());
    }

    public static VirtualTarget? FindVirtual()
    {
        VirtualTarget? found = null;
        foreach (var p in Query(QdcAllPaths).Paths)
        {
            if (p.Target.Available == 0 || TargetName(p.Target) != VirtualName) continue;
            bool active = (p.Flags & PathActive) != 0;
            if (active) return new VirtualTarget(p, true);
            found ??= new VirtualTarget(p, false);
        }
        return found;
    }

    public static bool OnlyVirtualActive()
    {
        var active = Query(QdcActivePaths).Paths;
        return active.Length > 0 && active.All(p => TargetName(p.Target) == VirtualName);
    }

    /// <summary>Makes the virtual screen the only active one, at the given size.</summary>
    public static void ShowOnlyVirtual(int width, int height, int hz)
    {
        var target = FindVirtual() ?? throw new InvalidOperationException("the virtual screen is not available");
        var path = target.Path;
        path.Flags = PathActive;
        path.Source.ModeIndex = 0;
        path.Target.ModeIndex = InvalidMode;
        path.Target.RefreshNum = (uint)hz;
        path.Target.RefreshDen = 1;
        path.Target.ScanLine = 1;
        var mode = new Mode { Type = 1, Id = path.Source.Id, Adapter = path.Source.Adapter, Width = (uint)width, Height = (uint)height, PixelFormat = 4 };
        Apply(new[] { path }, new[] { mode }, 0);
    }

    public static void Restore(Saved saved) => Apply(saved.Paths, saved.Modes, SdcSave);

    /// <summary>Turns every real monitor on and the virtual screen off, letting Windows choose the modes.</summary>
    public static void ShowPhysical()
    {
        var chosen = new List<Path>();
        var sources = new HashSet<(Luid, uint)>();
        var targets = new HashSet<(Luid, uint)>();
        foreach (var p in Query(QdcAllPaths).Paths.OrderByDescending(p => p.Flags & PathActive))
        {
            if (p.Target.Available == 0 || TargetName(p.Target) == VirtualName) continue;
            if (targets.Contains((p.Target.Adapter, p.Target.Id)) || !sources.Add((p.Source.Adapter, p.Source.Id))) continue;
            targets.Add((p.Target.Adapter, p.Target.Id));
            var q = p;
            q.Flags = PathActive;
            q.Source.ModeIndex = q.Target.ModeIndex = InvalidMode;
            chosen.Add(q);
        }
        if (chosen.Count > 0) Apply(chosen.ToArray(), Array.Empty<Mode>(), SdcSave);
    }

    public static string SourceDevice(Path p)
    {
        var n = new SourceName { Header = Header(1, Marshal.SizeOf<SourceName>(), p.Source.Adapter, p.Source.Id) };
        return DisplayConfigGetDeviceInfo(ref n) == 0 ? n.Device : "";
    }

    public static Path? FindActive(Func<Path, bool> match)
    {
        foreach (var p in Query(QdcActivePaths).Paths) if (match(p)) return p;
        return null;
    }

    /// <summary>Stays the same across restarts, unlike the ids in a path.</summary>
    public static string MonitorId(Path p) => TargetInfo(p.Target).DevicePath ?? "";

    /// <summary>The scale as steps away from what Windows recommends, which is how Windows stores it.</summary>
    public static int RelativeScale(Path p) => ReadScale(p).Current;

    static ScaleGet ReadScale(Path p)
    {
        var get = new ScaleGet { Header = Header(-3, Marshal.SizeOf<ScaleGet>(), p.Source.Adapter, p.Source.Id) };
        int err = DisplayConfigGetDeviceInfo(ref get);
        if (err != 0) throw new InvalidOperationException("reading the scale failed, error " + err);
        return get;
    }

    public static void SetRelativeScale(Path p, int relative)
    {
        if (ReadScale(p).Current == relative) return;
        var set = new ScaleSet { Header = Header(-4, Marshal.SizeOf<ScaleSet>(), p.Source.Adapter, p.Source.Id), Relative = relative };
        int err = DisplayConfigSetDeviceInfo(ref set);
        if (err != 0) throw new InvalidOperationException("setting the scale failed, error " + err);
    }

    /// <summary>Sets the text and button scale, up to what Windows allows at this size. Returns the scale in use.</summary>
    public static int SetScale(Path p, int wanted, int atLeast = int.MinValue)
    {
        var get = ReadScale(p);
        int recommended = -get.Min;
        int max = Math.Min(Scales.Length - 1, recommended + get.Max);
        int index = 0;
        for (int i = 1; i <= max; i++) if (Math.Abs(Scales[i] - wanted) <= Math.Abs(Scales[index] - wanted)) index = i;
        int relative = Math.Max(index - recommended, atLeast);
        SetRelativeScale(p, relative);
        return Scales[recommended + relative];
    }

    static void Apply(Path[] paths, Mode[] modes, uint extra)
    {
        int err = SetDisplayConfig((uint)paths.Length, paths, (uint)modes.Length, modes.Length == 0 ? null : modes,
            SdcApply | SdcSupplied | SdcAllowChanges | extra);
        if (err != 0) throw new InvalidOperationException("changing the active screens failed, error " + err);
    }

    static (Path[] Paths, Mode[] Modes) Query(uint flags)
    {
        for (int attempt = 0; ; attempt++)
        {
            int err = GetDisplayConfigBufferSizes(flags, out uint np, out uint nm);
            if (err != 0) throw new InvalidOperationException("reading the screens failed, error " + err);
            var paths = new Path[np];
            var modes = new Mode[nm];
            err = QueryDisplayConfig(flags, ref np, paths, ref nm, modes, IntPtr.Zero);
            if (err == 0) return (paths[..(int)np], modes[..(int)nm]);
            if (err != 122 || attempt == 4) throw new InvalidOperationException("reading the screens failed, error " + err);
        }
    }

    static string TargetName(PathTarget t) => TargetInfo(t).Friendly ?? "";

    static TargetNameInfo TargetInfo(PathTarget t)
    {
        var n = new TargetNameInfo { Header = Header(2, Marshal.SizeOf<TargetNameInfo>(), t.Adapter, t.Id) };
        return DisplayConfigGetDeviceInfo(ref n) == 0 ? n : default;
    }

    static InfoHeader Header(int type, int size, Luid adapter, uint id) => new() { Type = type, Size = (uint)size, Adapter = adapter, Id = id };

    public readonly record struct Luid(uint Low, int High);

    [StructLayout(LayoutKind.Sequential)]
    public struct PathSource { public Luid Adapter; public uint Id, ModeIndex, Status; }

    [StructLayout(LayoutKind.Sequential)]
    public struct PathTarget
    {
        public Luid Adapter;
        public uint Id, ModeIndex, Technology, Rotation, Scaling, RefreshNum, RefreshDen, ScanLine;
        public int Available;
        public uint Status;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Path { public PathSource Source; public PathTarget Target; public uint Flags; }

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    public struct Mode
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(4)] public uint Id;
        [FieldOffset(8)] public Luid Adapter;
        [FieldOffset(16)] public uint Width;
        [FieldOffset(20)] public uint Height;
        [FieldOffset(24)] public uint PixelFormat;
        [FieldOffset(28)] public int X;
        [FieldOffset(32)] public int Y;
        [FieldOffset(16)] ulong raw0;
        [FieldOffset(24)] ulong raw1;
        [FieldOffset(32)] ulong raw2;
        [FieldOffset(40)] ulong raw3;
        [FieldOffset(48)] ulong raw4;
        [FieldOffset(56)] ulong raw5;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct InfoHeader { public int Type; public uint Size; public Luid Adapter; public uint Id; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SourceName
    {
        public InfoHeader Header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct TargetNameInfo
    {
        public InfoHeader Header;
        public uint Flags, Technology;
        public ushort Manufacturer, Product;
        public uint Connector;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Friendly;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DevicePath;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ScaleGet { public InfoHeader Header; public int Min, Current, Max; }

    [StructLayout(LayoutKind.Sequential)]
    struct ScaleSet { public InfoHeader Header; public int Relative; }

    [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref uint np, [Out] Path[] paths, ref uint nm, [Out] Mode[] modes, IntPtr topology);
    [DllImport("user32.dll")] static extern int SetDisplayConfig(uint np, [In] Path[] paths, uint nm, [In] Mode[]? modes, uint flags);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref TargetNameInfo info);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref SourceName info);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref ScaleGet info);
    [DllImport("user32.dll")] static extern int DisplayConfigSetDeviceInfo(ref ScaleSet info);
}
