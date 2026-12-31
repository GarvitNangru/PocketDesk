using System.Runtime.InteropServices;
using static PocketDesk.Native;

namespace PocketDesk;

/// <summary>
/// PocketDesk.exe --inputtest [logfile] [--touch | --keys] [--noinject] [--seconds N]
/// Opens a small always-on-top window in the middle of the main screen and logs every pen / touch
/// message Windows gives it. Unless --noinject it then sends test input into itself:
///   (default) one pen stroke with rising pressure and tilt
///   --touch   a two-finger pinch on the touchscreen device
///   --keys    types into its text box, but ONLY while the test window is the active window
/// Restores the mouse position afterwards. Exit code 0 = the input arrived.
/// </summary>
static class InputTest
{
    public static int Run(string[] args)
    {
        string log = args.FirstOrDefault(a => !a.StartsWith("--") && !int.TryParse(a, out _)) ?? Path.Combine(Program.DataDir, "inputtest.txt");
        bool inject = !args.Contains("--noinject");
        string mode = args.Contains("--touch") ? "touch" : args.Contains("--keys") ? "keys"
            : args.Contains("--field") ? "field" : args.Contains("--rel") ? "rel" : args.Contains("--mix") ? "mix" : "pen";
        int seconds = 3;
        int si = Array.IndexOf(args, "--seconds");
        if (si >= 0 && si + 1 < args.Length) int.TryParse(args[si + 1], out seconds);

        var lines = new List<string>
        {
            $"mode={mode} struct sizes POINTER_INFO={Marshal.SizeOf<POINTER_INFO>()} PEN={Marshal.SizeOf<POINTER_PEN_INFO>()} " +
            $"TOUCH={Marshal.SizeOf<POINTER_TOUCH_INFO>()} TYPE={Marshal.SizeOf<POINTER_TYPE_INFO>()} INPUT={Marshal.SizeOf<INPUT>()}"
        };
        var scr = Screen.PrimaryScreen!.Bounds;
        var form = new PenForm(lines, withTextBox: mode is "keys" or "field")
        {
            Bounds = new Rectangle(scr.X + scr.Width / 2 - 300, scr.Y + scr.Height / 2 - 200, 600, 400),
        };
        GetCursorPos(out var cursor);
        bool ok = false;
        form.Shown += async (_, _) =>
        {
            form.Activate();
            form.FocusText();
            if (inject)
            {
                await Task.Delay(500);
                var bounds = form.Bounds;
                IntPtr handle = form.Handle;
                if (mode == "pen") await Task.Run(() => PenStroke(bounds, scr, lines));
                else if (mode == "touch") await Task.Run(() => TouchPinch(bounds, scr, lines));
                else if (mode == "keys") await Task.Run(() => TypeKeys(handle, lines));
                else if (mode == "rel") await Task.Run(() => MouseNudge(lines));
                else if (mode == "mix") await Task.Run(() => PenThenTouch(bounds, scr, lines));
                else
                {
                    using var watch = new FieldWatcher(includeOwnProcess: true);
                    watch.Changed += (on, id) => { lock (lines) lines.Add($"field on={on} id={id}"); };
                    form.FocusButton(); await Task.Delay(900);
                    form.FocusText(); await Task.Delay(1200);
                    form.FocusButton(); await Task.Delay(1200);
                }
            }
            await Task.Delay(Math.Max(1, seconds) * 1000);
            if (mode == "keys") { lock (lines) lines.Add($"textbox=[{form.Text2}]"); }
            form.Close();
        };
        Application.Run(form);
        SetCursorPos(cursor.X, cursor.Y);

        string[] snapshot;
        lock (lines) snapshot = lines.ToArray();
        File.WriteAllLines(log, snapshot);
        ok = mode switch
        {
            "touch" => snapshot.Any(l => l.StartsWith("down touch")) && snapshot.Any(l => l.StartsWith("up touch")),
            "keys" => snapshot.Any(l => l.StartsWith("textbox=[") && l.Length > "textbox=[]".Length),
            "field" => snapshot.Any(l => l.StartsWith("field on=True")) && snapshot.Any(l => l.StartsWith("field on=False")),
            "rel" => snapshot.Any(l => l.StartsWith("moved dx=") && !l.StartsWith("moved dx=0 dy=0")),
            _ => snapshot.Any(l => l.StartsWith("down") || (l.StartsWith("update") && !l.Contains("pressure=0 "))),
        };
        return ok ? 0 : 3;
    }

    static double U(int x, Rectangle scr) => (x - scr.X) / (double)(scr.Width - 1);
    static double V(int y, Rectangle scr) => (y - scr.Y) / (double)(scr.Height - 1);

    static void PenStroke(Rectangle b, Rectangle scr, List<string> lines)
    {
        using var inj = new InputInjector();
        inj.SetTarget(scr);
        int cy = b.Y + b.Height / 2, x0 = b.X + 100, x1 = b.Right - 100;

        inj.Pen("hover", new[] { new PenPt(U(x0, scr), V(cy, scr), 0, 0, 0) }, false, false);
        Thread.Sleep(60);
        for (int k = 0; k <= 40; k++)
        {
            double f = k / 40.0;
            int x = (int)(x0 + (x1 - x0) * f);
            int y = cy + (int)(Math.Sin(f * Math.PI * 2) * 60);
            var pt = new PenPt(U(x, scr), V(y, scr), 0.05 + 0.95 * f, (int)(-40 + 80 * f), 20);
            inj.Pen(k == 0 ? "down" : "move", new[] { pt }, false, false);
            Thread.Sleep(8);
        }
        inj.Pen("up", Array.Empty<PenPt>(), false, false);
        Thread.Sleep(40);
        inj.Pen("leave", Array.Empty<PenPt>(), false, false);
        Thread.Sleep(200);
        lock (lines) lines.Add($"injector: pen events={inj.PenEvents} error={inj.LastError ?? "none"}");
    }

    static void TouchPinch(Rectangle b, Rectangle scr, List<string> lines)
    {
        using var inj = new InputInjector();
        inj.SetTarget(scr);
        int cx = b.X + b.Width / 2, cy = b.Y + b.Height / 2 + 20;
        inj.Touch(new[] { new TouchPt(101, 0, U(cx - 60, scr), V(cy, scr)) });
        Thread.Sleep(30);
        inj.Touch(new[] { new TouchPt(102, 0, U(cx + 60, scr), V(cy, scr)) });
        for (int k = 1; k <= 20; k++)
        {
            int d = 60 + k * 8;
            inj.Touch(new[] { new TouchPt(101, 1, U(cx - d, scr), V(cy, scr)), new TouchPt(102, 1, U(cx + d, scr), V(cy, scr)) });
            Thread.Sleep(16);
        }
        Thread.Sleep(300); // fingers resting: keep-alive frames must keep them down
        inj.Touch(new[] { new TouchPt(101, 2, U(cx - 220, scr), V(cy, scr)) });
        Thread.Sleep(30);
        inj.Touch(new[] { new TouchPt(102, 2, U(cx + 220, scr), V(cy, scr)) });
        Thread.Sleep(200);
        lock (lines) lines.Add($"injector: touch frames={inj.TouchFrames} error={inj.LastError ?? "none"}");
    }

    /// <summary>Does Windows still take finger touches while the pen is near or on the screen?</summary>
    static void PenThenTouch(Rectangle b, Rectangle scr, List<string> lines)
    {
        using var inj = new InputInjector();
        inj.SetTarget(scr);
        int cx = b.X + b.Width / 2, cy = b.Y + b.Height / 2;
        var penAt = new[] { new PenPt(U(cx - 150, scr), V(cy, scr), 0.5, 0, 0) };
        void Mark(string s) { Thread.Sleep(150); lock (lines) lines.Add("## " + s); }
        void Tap(int id)
        {
            inj.Touch(new[] { new TouchPt(id, 0, U(cx + 120, scr), V(cy, scr)) });
            Thread.Sleep(60);
            inj.Touch(new[] { new TouchPt(id, 2, U(cx + 120, scr), V(cy, scr)) });
            Thread.Sleep(250);
        }
        Mark("1 finger tap, no pen"); Tap(1);
        Mark("2 pen hovering"); inj.Pen("hover", penAt, false, false);
        Mark("3 finger tap while pen hovers"); Tap(2);
        Mark("4 pen down"); inj.Pen("down", penAt, false, false);
        Mark("5 finger tap while pen touches"); Tap(3);
        Mark("6 pen up (still in range)"); inj.Pen("up", penAt, false, false);
        Mark("7 finger tap after pen up"); Tap(4);
        Mark("8 pen leaves range"); inj.Pen("leave", Array.Empty<PenPt>(), false, false);
        Mark("9 finger tap after pen left"); Tap(5);
        Mark($"end: touch frames={inj.TouchFrames} pen events={inj.PenEvents} error={inj.LastError ?? "none"}");
    }

    static void MouseNudge(List<string> lines)
    {
        using var inj = new InputInjector();
        GetCursorPos(out var a);
        inj.MouseRel(40, 25);
        Thread.Sleep(150);
        GetCursorPos(out var b);
        lock (lines) lines.Add($"moved dx={b.X - a.X} dy={b.Y - a.Y} (asked 40, 25)");
    }

    static void TypeKeys(IntPtr testWindow, List<string> lines)
    {
        // Never type into whatever else the person has open.
        if (GetForegroundWindow() != testWindow) { lock (lines) lines.Add("skipped: test window is not the active window"); return; }
        using var inj = new InputInjector();
        inj.TypeText("Hello World 123 !?@ €");
        inj.Key("backspace", true);
        inj.Key("backspace", false);
        inj.TypeText("ok");
        inj.Combo("shift+left");
        inj.TypeText("OK");
        Thread.Sleep(300);
        bool still = GetForegroundWindow() == testWindow;
        lock (lines) lines.Add($"injector: error={inj.LastError ?? "none"} stillActive={still}");
    }
}

sealed class PenForm : Form
{
    readonly List<string> lines;
    readonly List<(Point P, uint Pressure)> stroke = new();
    readonly TextBox? box;

    public PenForm(List<string> lines, bool withTextBox)
    {
        this.lines = lines;
        Text = "PocketDesk - input test (closes by itself)";
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        ShowInTaskbar = false;
        BackColor = Color.White;
        DoubleBuffered = true;
        if (withTextBox)
        {
            box = new TextBox { Dock = DockStyle.Top, Font = new Font("Segoe UI", 16f) };
            button = new Button { Text = "A button", Dock = DockStyle.Bottom, Height = 40 };
            Controls.Add(box);
            Controls.Add(button);
        }
    }

    readonly Button? button;

    public void FocusText() { if (box != null) { ActiveControl = box; box.Focus(); } }
    public void FocusButton() { if (button != null) { ActiveControl = button; button.Focus(); } }
    public string Text2 => box?.Text ?? "";

    protected override void WndProc(ref Message m)
    {
        string? kind = m.Msg switch
        {
            0x0245 => "update", 0x0246 => "down", 0x0247 => "up", 0x0249 => "enter", 0x024A => "leave", _ => null,
        };
        if (kind != null) Record(kind, (uint)(m.WParam.ToInt64() & 0xFFFF));
        base.WndProc(ref m);
    }

    void Record(string kind, uint id)
    {
        if (!GetPointerType(id, out int type)) return;
        if (type == PT_TOUCH)
        {
            if (GetPointerInfo(id, out var ti))
                lock (lines) lines.Add($"{kind} touch id={id} x={ti.ptPixelLocation.X} y={ti.ptPixelLocation.Y} flags=0x{ti.pointerFlags:X}");
            return;
        }
        if (type != PT_PEN) { lock (lines) lines.Add($"{kind} type={type}"); return; }
        if (!GetPointerPenInfo(id, out var pi)) { lock (lines) lines.Add($"{kind} pen (no info, err {Marshal.GetLastWin32Error()})"); return; }
        var loc = pi.pointerInfo.ptPixelLocation;
        lock (lines)
            lines.Add($"{kind} pen x={loc.X} y={loc.Y} flags=0x{pi.pointerInfo.pointerFlags:X} pressure={pi.pressure} " +
                      $"tiltX={pi.tiltX} tiltY={pi.tiltY} penFlags={pi.penFlags}");
        if ((pi.pointerInfo.pointerFlags & POINTER_FLAG_INCONTACT) != 0)
        {
            stroke.Add((PointToClient(new Point(loc.X, loc.Y)), pi.pressure));
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var b = new SolidBrush(Color.FromArgb(0x4C, 0x9E, 0xFF));
        foreach (var (p, pr) in stroke)
        {
            float r = 1 + pr / 1024f * 12;
            e.Graphics.FillEllipse(b, p.X - r, p.Y - r, r * 2, r * 2);
        }
    }
}
