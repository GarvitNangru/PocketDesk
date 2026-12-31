using System.Diagnostics;
using Microsoft.Win32;

namespace PocketDesk;

sealed class TrayApp : ApplicationContext
{
    readonly AppConfig cfg;
    readonly Control ui = new();
    readonly NotifyIcon icon;
    readonly ToolStripMenuItem status;
    HostServer? host;

    public TrayApp(AppConfig cfg)
    {
        this.cfg = cfg;
        ui.CreateControl();
        _ = ui.Handle;

        var menu = new ContextMenuStrip();
        status = new ToolStripMenuItem("Starting…") { Enabled = false };
        menu.Items.Add(status);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Open setup page", null, (_, _) => OpenSetup());
        menu.Items.Add("Copy address for the device", null, (_, _) => { if (host != null) Clipboard.SetText(host.LanAddress); });

        var fit = new ToolStripMenuItem();
        fit.Click += (_, _) => ToggleFit();
        menu.Items.Add(fit);
        var removeScreen = new ToolStripMenuItem("Remove the screen driver");
        removeScreen.Click += (_, _) => RemoveScreen();

        var monitors = new ToolStripMenuItem("Screen to mirror");
        monitors.DropDownItems.Add("…");
        monitors.DropDownOpening += (_, _) =>
        {
            monitors.DropDownItems.Clear();
            foreach (var o in Displays.List())
            {
                var item = new ToolStripMenuItem($"Screen {o.Index + 1}  ({o.Bounds.Width}×{o.Bounds.Height})") { Checked = o.Index == cfg.Monitor };
                int idx = o.Index;
                item.Click += (_, _) => host?.SetMonitor(idx);
                monitors.DropDownItems.Add(item);
            }
        };
        menu.Items.Add(monitors);

        var startup = new ToolStripMenuItem("Start with Windows") { Checked = Startup.IsEnabled() };
        startup.Click += (_, _) => { Startup.Set(!Startup.IsEnabled()); startup.Checked = Startup.IsEnabled(); };
        menu.Items.Add(startup);
        menu.Items.Add("Disconnect the device", null, (_, _) => host?.DisconnectActive());
        menu.Items.Add("Forget allowed devices", null, (_, _) =>
        {
            host?.Devices.Clear();
            host?.DisconnectActive();
        });
        menu.Items.Add(removeScreen);
        menu.Items.Add("Open app folder", null, (_, _) => Process.Start(new ProcessStartInfo(Program.BaseDir) { UseShellExecute = true }));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => ExitThread());
        menu.Opening += (_, _) =>
        {
            bool installed = DriverInstalled;
            fit.Text = installed ? "Keep the monitor on" : "Fit the screen to the device";
            fit.Checked = installed && !cfg.FitDevice;
            monitors.Visible = !installed || !cfg.FitDevice;
            removeScreen.Visible = installed;
        };

        icon = new NotifyIcon { Icon = Icon.ExtractIcon(Environment.ProcessPath!, 0, SystemInformation.SmallIconSize.Width), Text = "PocketDesk", ContextMenuStrip = menu, Visible = true };
        icon.DoubleClick += (_, _) => OpenSetup();
    }

    public void Attach(HostServer h)
    {
        host = h;
        SetStatus("Waiting for a device");
        if (h.Devices.Count == 0)
            icon.ShowBalloonTip(8000, "PocketDesk is running",
                $"On your phone or tablet, open the browser and go to {h.LanAddress}", ToolTipIcon.Info);
    }

    static bool DriverInstalled => DisplayDriver.Sizes().Count > 0;

    void ToggleFit()
    {
        if (DriverInstalled) { host?.SetFitDevice(!cfg.FitDevice); return; }
        if (MessageBox.Show("This installs Virtual Display Driver, a free open-source driver, so a connected phone or tablet gets a screen " +
                            "of its own shape. Your monitors turn off while it is connected.\n\nWindows will ask for permission. Install it?",
                "PocketDesk", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        Task.Run(() =>
        {
            if (!DisplayDriver.RunElevated("--setup-screen")) return;
            Thread.Sleep(3000);
            DeviceScreen.EnsureOff();
            host?.SetFitDevice(true);
        });
    }

    void RemoveScreen()
    {
        if (MessageBox.Show("Remove Virtual Display Driver from this PC? Devices will mirror your monitor instead.",
                "PocketDesk", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        host?.DisconnectActive();
        Task.Run(() => { host?.HideDeviceScreen(); DisplayDriver.RunElevated("--remove-screen"); });
    }

    void OpenSetup()
    {
        try { Process.Start(new ProcessStartInfo($"http://localhost:{cfg.HttpPort}/setup") { UseShellExecute = true }); } catch { }
    }

    public void SetStatus(string s, bool connected = false)
    {
        void Apply()
        {
            Native.KeepAwake(connected);
            status.Text = s;
            var tip = "PocketDesk - " + s;
            icon.Text = tip.Length > 63 ? tip[..63] : tip;
        }
        if (ui.InvokeRequired) ui.BeginInvoke(Apply); else Apply();
    }

    /// <summary>A new device gets the screen and the mouse only after the person at the PC says yes.</summary>
    public Task<bool> AskApproval(string name, string ip, int code, CancellationToken gone)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.BeginInvoke(() =>
        {
            using var owner = new Form
            {
                TopMost = true, ShowInTaskbar = false, FormBorderStyle = FormBorderStyle.None,
                StartPosition = FormStartPosition.Manual, Location = new Point(-32000, -32000), Size = new Size(1, 1),
            };
            owner.Show();
            owner.Activate();
            var page = new TaskDialogPage
            {
                Caption = "PocketDesk",
                Heading = $"Does the device show the code {code}?",
                Text = $"\"{name}\" at {ip} wants to see this PC's screen and control its mouse, keyboard and pen.\n\n" +
                       "Click Yes only if you just opened PocketDesk on it and the codes match. It will be remembered.",
                Icon = TaskDialogIcon.ShieldWarningYellowBar,
                Buttons = { TaskDialogButton.Yes, TaskDialogButton.No },
                DefaultButton = TaskDialogButton.No,
                AllowCancel = true,
            };
            page.Created += (_, _) => { if (gone.IsCancellationRequested) page.BoundDialog?.Close(); };
            using var left = gone.Register(() => ui.BeginInvoke(() => page.BoundDialog?.Close()));
            var r = TaskDialog.ShowDialog(owner, page, TaskDialogStartupLocation.CenterScreen);
            tcs.TrySetResult(r == TaskDialogButton.Yes && !gone.IsCancellationRequested);
        });
        return tcs.Task;
    }

    protected override void ExitThreadCore()
    {
        icon.Visible = false;
        icon.Dispose();
        base.ExitThreadCore();
    }
}

static class Startup
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Name = "PocketDesk";

    public static bool IsEnabled()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue(Name) is string;
    }

    public static void Set(bool on)
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey, true) ?? Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) k.SetValue(Name, $"\"{Environment.ProcessPath}\"");
        else k.DeleteValue(Name, false);
    }
}
