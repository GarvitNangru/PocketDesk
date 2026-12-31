using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using static PocketDesk.Native;

namespace PocketDesk;

/// <summary>One Pencil sample: position normalised to the mirrored screen (0..1), pressure 0..1, tilt in degrees.</summary>
readonly record struct PenPt(double X, double Y, double P, int Tx, int Ty);

/// <summary>One finger change for touchscreen mode. State: 0 down, 1 move, 2 up, 3 cancel.</summary>
readonly record struct TouchPt(int Id, int State, double X, double Y);

/// <summary>
/// Turns device input into Windows input. Pen goes through a synthetic Windows Ink pen (pressure + tilt),
/// fingers and toolbar buttons go through SendInput. Everything runs on one thread, in order.
/// </summary>
sealed class InputInjector : IDisposable
{
    readonly BlockingCollection<Action> queue = new();
    readonly Thread thread;
    readonly ManualResetEventSlim ready = new();
    IntPtr pen;
    bool inRange, inContact;
    int lastX, lastY;
    uint lastPenFlags;
    long lastPenTick;
    int errorCount;
    Rectangle target = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
    readonly Dictionary<ushort, KeyDef> keysDown = new();
    readonly HashSet<string> buttonsDown = new();
    readonly POINTER_TYPE_INFO[] pbuf = new POINTER_TYPE_INFO[1];
    readonly INPUT[] ibuf = new INPUT[1];

    // touchscreen mode: client finger id -> contact
    const int MaxContacts = 10;
    IntPtr touchDev;
    readonly Dictionary<int, Contact> contacts = new();
    readonly POINTER_TYPE_INFO[] tbuf = new POINTER_TYPE_INFO[MaxContacts];
    long lastTouchFrame;
    sealed class Contact { public int Slot; public int X, Y; public uint Flags; }

    public string? LastError { get; private set; }
    public int PenEvents { get; private set; }
    public int TouchFrames { get; private set; }

    public InputInjector()
    {
        thread = new Thread(Loop) { IsBackground = true, Name = "input", Priority = ThreadPriority.Highest };
        thread.Start();
        ready.Wait(2000);
    }

    void Post(Action a)
    {
        try { if (!queue.IsAddingCompleted) queue.Add(a); } catch (InvalidOperationException) { }
    }

    void Loop()
    {
        pen = CreateSyntheticPointerDevice(PT_PEN, 1, POINTER_FEEDBACK_DEFAULT);
        if (pen == IntPtr.Zero)
        {
            LastError = "CreateSyntheticPointerDevice failed, error " + Marshal.GetLastWin32Error();
            AppLog.Write(LastError);
        }
        ready.Set();
        while (!queue.IsCompleted)
        {
            try
            {
                if (queue.TryTake(out var a, contacts.Count > 0 ? 40 : 250)) a();
                // Pencil lifted out of hover range without telling us: let go of the pen after a while.
                if (inRange && !inContact && Environment.TickCount64 - lastPenTick > 2500) PenLeaveNow();
                // Fingers resting still: Windows cancels touch contacts that stop getting frames.
                if (contacts.Count > 0 && Environment.TickCount64 - lastTouchFrame > 80) InjectTouchFrame(null);
            }
            catch (InvalidOperationException) { break; }
            catch (Exception ex) { AppLog.Write("input: " + ex.Message); }
        }
        ReleaseAllNow();
        if (pen != IntPtr.Zero) DestroySyntheticPointerDevice(pen);
        if (touchDev != IntPtr.Zero) DestroySyntheticPointerDevice(touchDev);
    }

    public void Dispose()
    {
        queue.CompleteAdding();
        thread.Join(2000);
    }

    // ---- target screen -------------------------------------------------------------------------

    public void SetTarget(Rectangle r) => Post(() => target = r);

    (int X, int Y) Map(double u, double v) =>
        (target.X + (int)Math.Round(Math.Clamp(u, 0, 1) * (target.Width - 1)),
         target.Y + (int)Math.Round(Math.Clamp(v, 0, 1) * (target.Height - 1)));

    // ---- pen ---------------------------------------------------------------------------------

    /// <param name="e">hover | down | move | up | leave</param>
    public void Pen(string e, PenPt[] pts, bool eraser, bool barrel) => Post(() =>
    {
        lastPenTick = Environment.TickCount64;
        uint pf = (eraser ? PEN_FLAG_ERASER | PEN_FLAG_INVERTED : 0) | (barrel ? PEN_FLAG_BARREL : 0);

        // Changing eraser/barrel state needs the pen to leave and come back.
        if (inRange && !inContact && pf != lastPenFlags) PenLeaveNow();

        switch (e)
        {
            case "hover":
                if (inContact) InjectPen(POINTER_FLAG_INRANGE | POINTER_FLAG_UP, lastX, lastY, 0, 0, 0, pf);
                foreach (var p in pts) { var (x, y) = Map(p.X, p.Y); InjectPen(POINTER_FLAG_INRANGE | POINTER_FLAG_UPDATE, x, y, 0, p.Tx, p.Ty, pf); }
                break;
            case "down":
            case "move":
                foreach (var p in pts)
                {
                    var (x, y) = Map(p.X, p.Y);
                    uint pr = (uint)Math.Clamp(Math.Round(p.P * 1024), 1, 1024);
                    if (!inRange) InjectPen(POINTER_FLAG_INRANGE | POINTER_FLAG_UPDATE, x, y, 0, p.Tx, p.Ty, pf);
                    if (!inContact) InjectPen(POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT | POINTER_FLAG_DOWN, x, y, pr, p.Tx, p.Ty, pf);
                    else InjectPen(POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT | POINTER_FLAG_UPDATE, x, y, pr, p.Tx, p.Ty, pf);
                }
                break;
            case "up":
                if (inContact)
                {
                    var (x, y) = pts.Length > 0 ? Map(pts[0].X, pts[0].Y) : (lastX, lastY);
                    InjectPen(POINTER_FLAG_INRANGE | POINTER_FLAG_UP, x, y, 0, 0, 0, pf);
                }
                break;
            case "leave":
                PenLeaveNow();
                break;
        }
    });

    void PenLeaveNow()
    {
        if (inContact) InjectPen(POINTER_FLAG_INRANGE | POINTER_FLAG_UP, lastX, lastY, 0, 0, 0, lastPenFlags);
        if (inRange) InjectPen(POINTER_FLAG_UPDATE, lastX, lastY, 0, 0, 0, lastPenFlags);
    }

    void InjectPen(uint flags, int x, int y, uint pressure, int tiltX, int tiltY, uint penFlags)
    {
        if (pen == IntPtr.Zero) return;
        ref var info = ref pbuf[0];
        info = default;
        info.type = PT_PEN;
        info.penInfo.pointerInfo.pointerType = PT_PEN;
        info.penInfo.pointerInfo.pointerId = 0;
        info.penInfo.pointerInfo.pointerFlags = flags;
        info.penInfo.pointerInfo.ptPixelLocation = new POINT { X = x, Y = y };
        info.penInfo.penFlags = penFlags;
        info.penInfo.penMask = PEN_MASK_PRESSURE | PEN_MASK_TILT_X | PEN_MASK_TILT_Y;
        info.penInfo.pressure = pressure;
        info.penInfo.tiltX = Math.Clamp(tiltX, -90, 90);
        info.penInfo.tiltY = Math.Clamp(tiltY, -90, 90);
        bool ok = InjectSyntheticPointerInput(pen, pbuf, 1);
        if (!ok && (flags & POINTER_FLAG_INCONTACT) != 0 && (flags & POINTER_FLAG_UPDATE) != 0)
        {
            // Windows ends a pen stroke by itself when a finger touches down. Carry on as a new stroke.
            info.penInfo.pointerInfo.pointerFlags = POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT | POINTER_FLAG_DOWN;
            ok = InjectSyntheticPointerInput(pen, pbuf, 1);
            if (ok) { PenEvents++; inRange = inContact = true; lastX = x; lastY = y; lastPenFlags = penFlags; return; }
        }
        if (!ok)
        {
            int err = Marshal.GetLastWin32Error();
            LastError = $"pen injection failed, error {err}, flags 0x{flags:X}";
            if (errorCount++ < 30) AppLog.Write(LastError);
            // A rejected touch-down must not leave us believing the pen is on the screen.
            if ((flags & POINTER_FLAG_DOWN) != 0) { inRange = true; inContact = false; lastX = x; lastY = y; return; }
        }
        else PenEvents++;
        inRange = (flags & POINTER_FLAG_INRANGE) != 0;
        inContact = (flags & POINTER_FLAG_INCONTACT) != 0;
        lastX = x; lastY = y; lastPenFlags = penFlags;
    }

    // ---- touchscreen -------------------------------------------------------------------------

    /// <summary>Fingers as a real Windows touchscreen: Windows itself turns them into taps, swipes, pinches.</summary>
    public void Touch(TouchPt[] changes) => Post(() =>
    {
        if (touchDev == IntPtr.Zero)
        {
            touchDev = CreateSyntheticPointerDevice(PT_TOUCH, MaxContacts, POINTER_FEEDBACK_DEFAULT);
            if (touchDev == IntPtr.Zero)
            {
                LastError = "touch device failed, error " + Marshal.GetLastWin32Error();
                AppLog.Write(LastError);
                return;
            }
            AppLog.Write("touch device ready");
        }
        if (contacts.Count > 0 && contacts.Keys.All(id => changes.Any(c => c.Id == id && c.State == 3))) { LiftAllTouchesNow(); return; }
        foreach (var c in changes)
        {
            var (x, y) = Map(c.X, c.Y);
            contacts.TryGetValue(c.Id, out var ct);
            switch (c.State)
            {
                case 0:
                    if (ct != null) { ct.X = x; ct.Y = y; ct.Flags = POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT | POINTER_FLAG_UPDATE; break; }
                    int slot = Enumerable.Range(0, MaxContacts).FirstOrDefault(s => contacts.Values.All(v => v.Slot != s), -1);
                    if (slot < 0) continue;
                    contacts[c.Id] = new Contact { Slot = slot, X = x, Y = y, Flags = POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT | POINTER_FLAG_DOWN };
                    break;
                case 1:
                    if (ct == null) continue;
                    ct.X = x; ct.Y = y; ct.Flags = POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT | POINTER_FLAG_UPDATE;
                    break;
                default:
                    if (ct == null) continue;
                    ct.X = x; ct.Y = y; ct.Flags = POINTER_FLAG_UP | (c.State == 3 ? POINTER_FLAG_CANCELED : 0);
                    break;
            }
            InjectTouchFrame(c.Id);
        }
    });

    /// <summary>One frame holding every finger currently down; the changed one carries its own flags.</summary>
    void InjectTouchFrame(int? changedId)
    {
        if (touchDev == IntPtr.Zero || contacts.Count == 0) return;
        int n = 0;
        foreach (var (id, ct) in contacts)
        {
            uint flags = id == changedId ? ct.Flags : POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT | POINTER_FLAG_UPDATE;
            ref var info = ref tbuf[n++];
            info = default;
            info.type = PT_TOUCH;
            info.touchInfo.pointerInfo.pointerType = PT_TOUCH;
            info.touchInfo.pointerInfo.pointerId = (uint)ct.Slot;
            info.touchInfo.pointerInfo.pointerFlags = flags;
            info.touchInfo.pointerInfo.ptPixelLocation = new POINT { X = ct.X, Y = ct.Y };
            info.touchInfo.touchMask = TOUCH_MASK_CONTACTAREA | TOUCH_MASK_PRESSURE;
            info.touchInfo.rcContact = new RECT { Left = ct.X - 4, Top = ct.Y - 4, Right = ct.X + 4, Bottom = ct.Y + 4 };
            info.touchInfo.pressure = 512;
        }
        if (!InjectSyntheticPointerInput(touchDev, tbuf, (uint)n))
        {
            LastError = $"touch injection failed, error {Marshal.GetLastWin32Error()}";
            if (errorCount++ < 30) AppLog.Write(LastError);
        }
        else TouchFrames++;
        lastTouchFrame = Environment.TickCount64;
        // Fingers that went up are gone now; the others keep plain "still down" updates.
        foreach (var id in contacts.Where(kv => (kv.Value.Flags & POINTER_FLAG_UP) != 0).Select(kv => kv.Key).ToList()) contacts.Remove(id);
        foreach (var ct in contacts.Values) ct.Flags = POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT | POINTER_FLAG_UPDATE;
    }

    void LiftAllTouchesNow()
    {
        if (contacts.Count == 0) return;
        if (contacts.Count == 1)
        {
            // Windows clicks when a lone finger is cancelled, but not when two are cancelled together.
            var only = contacts.Values.First();
            contacts[int.MinValue] = new Contact { Slot = only.Slot == 0 ? 1 : 0, X = only.X, Y = only.Y, Flags = POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT | POINTER_FLAG_DOWN };
            InjectTouchFrame(int.MinValue);
        }
        foreach (var ct in contacts.Values) ct.Flags = POINTER_FLAG_UP | POINTER_FLAG_CANCELED;
        int n = 0;
        foreach (var ct in contacts.Values)
        {
            ref var info = ref tbuf[n++];
            info = default;
            info.type = PT_TOUCH;
            info.touchInfo.pointerInfo.pointerType = PT_TOUCH;
            info.touchInfo.pointerInfo.pointerId = (uint)ct.Slot;
            info.touchInfo.pointerInfo.pointerFlags = ct.Flags;
            info.touchInfo.pointerInfo.ptPixelLocation = new POINT { X = ct.X, Y = ct.Y };
        }
        if (touchDev != IntPtr.Zero) InjectSyntheticPointerInput(touchDev, tbuf, (uint)n);
        contacts.Clear();
    }

    // ---- mouse -------------------------------------------------------------------------------

    public void MouseMove(double u, double v) => Post(() => MoveAbs(u, v));

    public void MouseButton(string b, bool down, double? u, double? v) => Post(() =>
    {
        if (u.HasValue && v.HasValue) MoveAbs(u.Value, v.Value);
        uint f = b switch
        {
            "left" => down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP,
            "right" => down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP,
            "middle" => down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP,
            _ => 0
        };
        if (f == 0) return;
        if (!down && !buttonsDown.Contains(b)) return;
        SendMouse(f, 0, 0, 0);
        if (down) buttonsDown.Add(b); else buttonsDown.Remove(b);
    });

    /// <summary>Relative mouse movement (game joystick). Games read these as real mouse motion.</summary>
    public void MouseRel(int dx, int dy) => Post(() =>
    {
        dx = Math.Clamp(dx, -400, 400);
        dy = Math.Clamp(dy, -400, 400);
        if (dx != 0 || dy != 0) SendMouse(MOUSEEVENTF_MOVE, dx, dy, 0);
    });

    /// <param name="delta">120 is one notch of a real wheel.</param>
    public void Wheel(int delta, bool horizontal, double? u, double? v) => Post(() =>
    {
        if (u.HasValue && v.HasValue) MoveAbs(u.Value, v.Value);
        delta = Math.Clamp(delta, -2400, 2400);
        if (delta != 0) SendMouse(horizontal ? MOUSEEVENTF_HWHEEL : MOUSEEVENTF_WHEEL, 0, 0, delta);
    });

    void MoveAbs(double u, double v)
    {
        var (x, y) = Map(u, v);
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN), vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = Math.Max(2, GetSystemMetrics(SM_CXVIRTUALSCREEN)), vh = Math.Max(2, GetSystemMetrics(SM_CYVIRTUALSCREEN));
        int nx = (int)Math.Round((x - vx) * 65535.0 / (vw - 1));
        int ny = (int)Math.Round((y - vy) * 65535.0 / (vh - 1));
        SendMouse(MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, nx, ny, 0);
    }

    void SendMouse(uint flags, int dx, int dy, int data)
    {
        ibuf[0] = default;
        ibuf[0].type = INPUT_MOUSE;
        ibuf[0].mi.dx = dx; ibuf[0].mi.dy = dy; ibuf[0].mi.mouseData = data; ibuf[0].mi.dwFlags = flags;
        SendInput(1, ibuf, Marshal.SizeOf<INPUT>());
    }

    // ---- keyboard ----------------------------------------------------------------------------

    public void Key(string name, bool down) => Post(() =>
    {
        if (KeyDef.TryParse(name, out var k)) SendKey(k, down);
    });

    /// <summary>"ctrl+shift+z": presses the modifiers (unless already held), taps the key, releases.</summary>
    public void Combo(string combo) => Post(() =>
    {
        var parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var keys = new List<KeyDef>();
        foreach (var p in parts) { if (KeyDef.TryParse(p, out var k)) keys.Add(k); else return; }
        if (keys.Count == 0) return;
        var pressed = new List<KeyDef>();
        foreach (var m in keys.Take(keys.Count - 1))
            if (!keysDown.ContainsKey(m.Vk)) { SendKey(m, true); pressed.Add(m); }
        SendKey(keys[^1], true);
        SendKey(keys[^1], false);
        for (int i = pressed.Count - 1; i >= 0; i--) SendKey(pressed[i], false);
    });

    /// <summary>
    /// Types text from the device's keyboard. Characters that exist on the PC's keyboard layout are sent as real
    /// key presses (so Blender shortcuts like G / R / S work); anything else (emoji, accents) as Unicode.
    /// </summary>
    public void TypeText(string text) => Post(() =>
    {
        if (text.Length > 4000) text = text[..4000];
        var shift = new KeyDef(0x10, false);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\r') { if (i + 1 < text.Length && text[i + 1] == '\n') continue; c = '\n'; }
            if (c == '\n') { TapKey(new KeyDef(0x0D, false)); continue; }
            if (c == '\t') { TapKey(new KeyDef(0x09, false)); continue; }
            short scan = char.IsSurrogate(c) ? (short)-1 : VkKeyScanW(c);
            int vk = scan & 0xFF, mods = (scan >> 8) & 0xFF;
            if (scan == -1 || vk == 0xFF || (mods & 6) != 0)
            {
                SendUnicode(c);
                continue;
            }
            bool needShift = (mods & 1) != 0 && !keysDown.ContainsKey(0x10);
            if (needShift) SendKey(shift, true);
            TapKey(new KeyDef((ushort)vk, false));
            if (needShift) SendKey(shift, false);
        }
    });

    void TapKey(KeyDef k) { SendKey(k, true); SendKey(k, false); }

    void SendUnicode(char c)
    {
        foreach (bool down in new[] { true, false })
        {
            ibuf[0] = default;
            ibuf[0].type = INPUT_KEYBOARD;
            ibuf[0].ki.wVk = 0;
            ibuf[0].ki.wScan = c;
            ibuf[0].ki.dwFlags = KEYEVENTF_UNICODE | (down ? 0 : KEYEVENTF_KEYUP);
            SendInput(1, ibuf, Marshal.SizeOf<INPUT>());
        }
    }

    void SendKey(KeyDef k, bool down)
    {
        if (!down && !keysDown.ContainsKey(k.Vk) && !k.Transient) return;
        ibuf[0] = default;
        ibuf[0].type = INPUT_KEYBOARD;
        ushort scan = (ushort)MapVirtualKey(k.Vk, 0);
        uint flags = (down ? 0 : KEYEVENTF_KEYUP) | (k.Extended ? KEYEVENTF_EXTENDEDKEY : 0);
        if (scan != 0)
        {
            // Hardware scan code: games (DirectInput / raw input) only react to these; normal apps get the same key.
            ibuf[0].ki.wScan = scan;
            ibuf[0].ki.dwFlags = flags | KEYEVENTF_SCANCODE;
        }
        else
        {
            ibuf[0].ki.wVk = k.Vk;
            ibuf[0].ki.dwFlags = flags;
        }
        SendInput(1, ibuf, Marshal.SizeOf<INPUT>());
        if (down) keysDown[k.Vk] = k; else keysDown.Remove(k.Vk);
    }

    // ---- reset -------------------------------------------------------------------------------

    public void ReleaseAll() => Post(ReleaseAllNow);

    void ReleaseAllNow()
    {
        PenLeaveNow();
        LiftAllTouchesNow();
        foreach (var b in buttonsDown.ToList())
            SendMouse(b switch { "left" => MOUSEEVENTF_LEFTUP, "right" => MOUSEEVENTF_RIGHTUP, _ => MOUSEEVENTF_MIDDLEUP }, 0, 0, 0);
        buttonsDown.Clear();
        foreach (var k in keysDown.Values.ToList()) SendKey(k, false);
    }
}

readonly record struct KeyDef(ushort Vk, bool Extended)
{
    /// <summary>Release is always sent (used for the tapped key of a combo).</summary>
    public bool Transient => true;

    static readonly Dictionary<string, KeyDef> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = new(0x11, false), ["control"] = new(0x11, false), ["shift"] = new(0x10, false),
        ["alt"] = new(0x12, false), ["win"] = new(0x5B, true),
        ["space"] = new(0x20, false), ["tab"] = new(0x09, false), ["esc"] = new(0x1B, false), ["escape"] = new(0x1B, false),
        ["enter"] = new(0x0D, false), ["backspace"] = new(0x08, false), ["delete"] = new(0x2E, true), ["del"] = new(0x2E, true),
        ["insert"] = new(0x2D, true), ["home"] = new(0x24, true), ["end"] = new(0x23, true),
        ["pageup"] = new(0x21, true), ["pagedown"] = new(0x22, true),
        ["left"] = new(0x25, true), ["up"] = new(0x26, true), ["right"] = new(0x27, true), ["down"] = new(0x28, true),
        ["["] = new(0xDB, false), ["]"] = new(0xDD, false), ["-"] = new(0xBD, false), ["="] = new(0xBB, false),
        ["`"] = new(0xC0, false), [";"] = new(0xBA, false), ["'"] = new(0xDE, false), [","] = new(0xBC, false),
        ["."] = new(0xBE, false), ["/"] = new(0xBF, false), ["\\"] = new(0xDC, false),
        ["numplus"] = new(0x6B, false), ["numminus"] = new(0x6D, false), ["numdot"] = new(0x6E, false),
        ["numstar"] = new(0x6A, false), ["numslash"] = new(0x6F, true),
    };

    public static bool TryParse(string name, out KeyDef k)
    {
        name = name.Trim();
        if (Named.TryGetValue(name, out k)) return true;
        if (name.Length == 1)
        {
            char c = char.ToUpperInvariant(name[0]);
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9') { k = new(c, false); return true; }
        }
        var lower = name.ToLowerInvariant();
        if (lower.StartsWith("num") && lower.Length == 4 && char.IsDigit(lower[3])) { k = new((ushort)(0x60 + lower[3] - '0'), false); return true; }
        if (lower.StartsWith('f') && int.TryParse(lower[1..], out int f) && f is >= 1 and <= 12) { k = new((ushort)(0x6F + f), false); return true; }
        k = default;
        return false;
    }
}
