namespace PocketDesk;

static class Program
{
    public static readonly string BaseDir = AppContext.BaseDirectory;
    public static readonly string DataDir = Path.Combine(AppContext.BaseDirectory, "data");
    public static readonly string WebDir = Path.Combine(AppContext.BaseDirectory, "web");

    static readonly string ConfigPath = Path.Combine(DataDir, "settings.json");

    [STAThread]
    static int Main(string[] args)
    {
        Directory.CreateDirectory(DataDir);
        ApplicationConfiguration.Initialize();

        switch (args.FirstOrDefault())
        {
            case "--inputtest": return InputTest.Run(args.Skip(1).ToArray());
            case "--guard": return DeviceScreen.RunGuard(int.Parse(args[1]));
            case "--setup-screen": return Elevated(() =>
            {
                Size? size = args.Length == 3 ? DisplayDriver.Fit(int.Parse(args[1]), int.Parse(args[2])) : null;
                DisplayDriver.Install(size);
                var ports = AppConfig.Load(ConfigPath);
                DisplayDriver.AllowThroughFirewall(ports.HttpPort, ports.HttpsPort);
            });
            case "--remove-screen": return Elevated(DisplayDriver.Remove);
        }

        using var mutex = new Mutex(true, "PocketDesk.SingleInstance", out bool first);
        if (!first)
        {
            MessageBox.Show("PocketDesk is already running. Look for its icon in the system tray.",
                "PocketDesk", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 1;
        }

        AppLog.Init(Path.Combine(DataDir, "log.txt"));
        AppLog.Write($"struct sizes: POINTER_INFO={System.Runtime.InteropServices.Marshal.SizeOf<Native.POINTER_INFO>()} " +
                     $"POINTER_PEN_INFO={System.Runtime.InteropServices.Marshal.SizeOf<Native.POINTER_PEN_INFO>()} " +
                     $"POINTER_TYPE_INFO={System.Runtime.InteropServices.Marshal.SizeOf<Native.POINTER_TYPE_INFO>()} " +
                     $"INPUT={System.Runtime.InteropServices.Marshal.SizeOf<Native.INPUT>()}");

        var cfg = AppConfig.Load(ConfigPath);
        cfg.Ffmpeg = Streamer.ResolveFfmpeg(cfg.Ffmpeg);
        if (!File.Exists(cfg.Ffmpeg))
        {
            MessageBox.Show("ffmpeg was not found. Install it (winget install Gyan.FFmpeg) or put its full path in\n" +
                            ConfigPath, "PocketDesk", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 2;
        }
        cfg.Save();
        DeviceScreen.EnsureOff();

        var tray = new TrayApp(cfg);
        var host = new HostServer(cfg, tray);
        try
        {
            host.Start();
        }
        catch (Exception ex)
        {
            AppLog.Write("start failed: " + ex);
            MessageBox.Show("Could not start the server:\n" + ex.Message, "PocketDesk", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 3;
        }
        tray.Attach(host);
        Application.Run(tray);
        host.Stop();
        return 0;
    }

    static int Elevated(Action action)
    {
        try { action(); return 0; }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "PocketDesk", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }
}

static class AppLog
{
    static readonly object Gate = new();
    static string? path;

    public static void Init(string p)
    {
        path = p;
        Write("==== start " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
    }

    public static void Write(string s)
    {
        lock (Gate)
        {
            try
            {
                if (path == null) return;
                if (new FileInfo(path) is { Exists: true, Length: > 2_000_000 }) File.Delete(path);
                File.AppendAllText(path, $"{DateTime.Now:HH:mm:ss.fff} {s}\r\n");
            }
            catch { }
        }
    }
}
