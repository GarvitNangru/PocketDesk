using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32;

namespace PocketDesk;

/// <summary>Installs, configures and removes the virtual screen driver. Everything that changes the PC needs administrator rights.</summary>
static class DisplayDriver
{
    public const int Hz = 60;
    const int MaxSizes = 60; // the driver stops loading somewhere above 96
    const string HardwareId = @"Root\MttVDD";
    const string FirewallRule = "PocketDesk";
    static readonly string ConfigDir = @"C:\VirtualDisplayDriver";
    static readonly string ConfigFile = System.IO.Path.Combine(ConfigDir, "vdd_settings.xml");
    static readonly string DriverDir = System.IO.Path.Combine(AppContext.BaseDirectory, "driver");

    static readonly Dictionary<string, string> Files = new()
    {
        ["MttVDD.inf"] = "2cb2bbf71a3174bc37e5e12be245eb8b767b6b3aac0ab2b36da55ccc61f943b9",
        ["MttVDD.cat"] = "ee3501e3120210e16cf198b57cac55b23f4ad41a58f597199d99c47d6a5f5ac8",
        ["MttVDD.dll"] = "b0e39e6ea01171f1dca7b047d09100400f40883ce6a4fe1b37eb80ac095d7828",
    };

    static readonly Size[] CommonSizes =
    {
        new(1920, 1080), new(2560, 1440), new(1920, 1200), new(2560, 1600),
        new(2340, 1080), new(3120, 1440), new(2400, 1080), new(3088, 1440), new(3200, 1440),
        new(2556, 1178), new(2796, 1290), new(2622, 1206), new(2868, 1320),
        new(2360, 1640), new(2388, 1668), new(2732, 2048), new(2420, 1668), new(2752, 2064), new(2160, 1620), new(2048, 1536),
        new(2800, 1752), new(2960, 1848),
    };

    // ---- reading -----------------------------------------------------------------------------

    public static List<Size> Sizes()
    {
        try
        {
            if (!File.Exists(ConfigFile)) return new();
            return XDocument.Load(ConfigFile).Descendants("resolution")
                .Select(r => new Size((int)r.Element("width")!, (int)r.Element("height")!)).Distinct().ToList();
        }
        catch (Exception ex) { AppLog.Write("screen sizes unreadable: " + ex.Message); return new(); }
    }

    /// <summary>The size to use for a device: landscape, even, and within what the video encoder takes.</summary>
    public static Size Fit(int w, int h)
    {
        if (h > w) (w, h) = (h, w);
        double k = Math.Min(1, 3840.0 / w);
        return new Size(Math.Max(1024, (int)Math.Round(w * k / 2) * 2), Math.Max(600, (int)Math.Round(h * k / 2) * 2));
    }

    /// <summary>The closest available size, and whether its shape is right for the device.</summary>
    public static (Size Size, bool Good) Closest(Size want)
    {
        double shape = (double)want.Width / want.Height;
        double Off(Size s) => Math.Abs((double)s.Width / s.Height / shape - 1);
        var all = Sizes();
        if (all.Count == 0) return (want, false);
        if (all.Contains(want)) return (want, true);
        var best = all.OrderBy(s => Math.Round(Off(s), 2)).ThenBy(s => Math.Abs(s.Width - want.Width)).First();
        return (best, Off(best) < 0.01 && best.Width >= want.Width * 0.75 && best.Width <= want.Width * 1.5);
    }

    // ---- asking for administrator rights -------------------------------------------------------

    /// <summary>Runs this program again as administrator. False if the person said no or it failed.</summary>
    public static bool RunElevated(string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, args) { UseShellExecute = true, Verb = "runas" });
            if (p == null) return false;
            p.WaitForExit();
            AppLog.Write($"elevated {args}: exit {p.ExitCode}");
            return p.ExitCode == 0;
        }
        catch (Win32Exception ex) { AppLog.Write($"elevated {args}: {ex.Message}"); return false; }
    }

    // ---- changing the PC (elevated) ------------------------------------------------------------

    public static void Install(Size? extra)
    {
        foreach (var (name, hash) in Files)
        {
            using var f = File.OpenRead(System.IO.Path.Combine(DriverDir, name));
            if (!Convert.ToHexString(SHA256.HashData(f)).Equals(hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"{name} is not the expected driver file");
        }
        WriteConfig(extra);
        var device = FindDevice();
        if (device != null) Run("pnputil.exe", "/restart-device", device);
        else CreateDevice(System.IO.Path.Combine(DriverDir, "MttVDD.inf"));
    }

    public static void AllowThroughFirewall(int httpPort, int httpsPort)
    {
        Run("netsh.exe", false, "advfirewall", "firewall", "delete", "rule", "name=" + FirewallRule);
        Run("netsh.exe", "advfirewall", "firewall", "add", "rule", "name=" + FirewallRule, "dir=in", "action=allow", "protocol=TCP",
            $"localport={httpPort},{httpsPort}", "remoteip=localsubnet", "profile=any", "program=" + Environment.ProcessPath);
    }

    public static void Remove()
    {
        var device = FindDevice();
        if (device != null)
        {
            string? inf = InfOf(device);
            Run("pnputil.exe", "/remove-device", device);
            if (inf != null) Run("pnputil.exe", "/delete-driver", inf, "/uninstall");
        }
        if (Directory.Exists(ConfigDir)) Directory.Delete(ConfigDir, true);
        Run("netsh.exe", false, "advfirewall", "firewall", "delete", "rule", "name=" + FirewallRule);
    }

    static void WriteConfig(Size? extra)
    {
        var sizes = Sizes().Concat(CommonSizes).Distinct().ToList();
        if (extra is { } e) { sizes.Remove(e); sizes.Insert(0, e); }

        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        void Allow(WellKnownSidType who, FileSystemRights rights) => acl.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(who, null), rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        Allow(WellKnownSidType.LocalSystemSid, FileSystemRights.FullControl);
        Allow(WellKnownSidType.BuiltinAdministratorsSid, FileSystemRights.FullControl);
        Allow(WellKnownSidType.LocalServiceSid, FileSystemRights.ReadAndExecute);
        Allow(WellKnownSidType.BuiltinUsersSid, FileSystemRights.ReadAndExecute);
        var dir = Directory.CreateDirectory(ConfigDir);
        dir.SetAccessControl(acl);

        if (File.Exists(ConfigFile)) File.Delete(ConfigFile);
        new XDocument(new XElement("vdd_settings",
            new XElement("monitors", new XElement("count", 1)),
            new XElement("gpu", new XElement("friendlyname", "default")),
            new XElement("resolutions", sizes.Take(MaxSizes).Select(s => new XElement("resolution",
                new XElement("width", s.Width), new XElement("height", s.Height), new XElement("refresh_rate", Hz)))),
            new XElement("logging", new XElement("SendLogsThroughPipe", false), new XElement("logging", false), new XElement("debuglogging", false)),
            new XElement("colour", new XElement("SDR10bit", false), new XElement("HDRPlus", false), new XElement("ColourFormat", "RGB")),
            new XElement("cursor", new XElement("HardwareCursor", true), new XElement("CursorMaxX", 128), new XElement("CursorMaxY", 128),
                new XElement("AlphaCursorSupport", true), new XElement("XorCursorSupportLevel", 2)),
            new XElement("edid", new XElement("CustomEdid", false), new XElement("PreventSpoof", false), new XElement("EdidCeaOverride", false))
        )).Save(ConfigFile);
    }

    static void Run(string exe, params string[] args) => Run(exe, true, args);

    static void Run(string exe, bool mustWork, params string[] args)
    {
        var psi = new ProcessStartInfo(System.IO.Path.Combine(Environment.SystemDirectory, exe))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        string output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        if (mustWork && p.ExitCode is not (0 or 3010))
            throw new InvalidOperationException($"{exe} {args[0]} failed ({p.ExitCode}): {output.Trim()}");
    }

    // ---- the device itself ---------------------------------------------------------------------

    static readonly Guid DisplayClass = new("4d36e968-e325-11ce-bfc1-08002be10318");

    static string? FindDevice()
    {
        using var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\ROOT\DISPLAY");
        foreach (var name in root?.GetSubKeyNames() ?? Array.Empty<string>())
        {
            using var k = root!.OpenSubKey(name);
            if (k?.GetValue("HardwareID") is string[] ids && ids.Contains(HardwareId, StringComparer.OrdinalIgnoreCase)) return @"ROOT\DISPLAY\" + name;
        }
        return null;
    }

    static string? InfOf(string device)
    {
        using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\" + device);
        if (k?.GetValue("Driver") is not string driver) return null;
        using var c = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\" + driver);
        return c?.GetValue("InfPath") as string;
    }

    static void CreateDevice(string inf)
    {
        var cls = DisplayClass;
        IntPtr set = SetupDiCreateDeviceInfoList(ref cls, IntPtr.Zero);
        if (set == new IntPtr(-1)) throw new Win32Exception();
        try
        {
            var dev = new DeviceInfo { Size = Marshal.SizeOf<DeviceInfo>() };
            if (!SetupDiCreateDeviceInfoW(set, "Display", ref cls, "PocketDesk screen", IntPtr.Zero, 1, ref dev)) throw new Win32Exception();
            var id = Encoding.Unicode.GetBytes(HardwareId + "\0\0");
            if (!SetupDiSetDeviceRegistryPropertyW(set, ref dev, 1, id, id.Length)) throw new Win32Exception();
            if (!SetupDiCallClassInstaller(0x19, set, ref dev)) throw new Win32Exception();
            if (!UpdateDriverForPlugAndPlayDevicesW(IntPtr.Zero, HardwareId, inf, 1, out _))
            {
                var error = new Win32Exception();
                SetupDiCallClassInstaller(5, set, ref dev);
                throw error;
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DeviceInfo { public int Size; public Guid Class; public int Instance; public IntPtr Reserved; }

    [DllImport("setupapi.dll", SetLastError = true)] static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid cls, IntPtr parent);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiCreateDeviceInfoW(IntPtr set, string name, ref Guid cls, string description, IntPtr parent, int flags, ref DeviceInfo dev);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiSetDeviceRegistryPropertyW(IntPtr set, ref DeviceInfo dev, int property, byte[] value, int size);
    [DllImport("setupapi.dll", SetLastError = true)] static extern bool SetupDiCallClassInstaller(int function, IntPtr set, ref DeviceInfo dev);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("newdev.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool UpdateDriverForPlugAndPlayDevicesW(IntPtr parent, string hardwareId, string inf, int flags, out bool reboot);
}
