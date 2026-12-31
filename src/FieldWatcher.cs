using System.Windows.Automation;

namespace PocketDesk;

/// <summary>
/// Watches which control has keyboard focus on the PC (Windows UI Automation) and reports whether it is a
/// text field, so the device can open its keyboard by itself. Works for normal Windows apps, browsers, Office,
/// File Explorer, etc. Apps that draw their own UI without accessibility (Blender's text boxes) are not seen.
/// </summary>
sealed class FieldWatcher : IDisposable
{
    readonly bool includeOwnProcess;
    readonly Thread thread;
    readonly ManualResetEventSlim stop = new();
    readonly object gate = new();
    AutomationFocusChangedEventHandler? handler;
    bool current;
    int serial;
    int[]? lastId;

    /// <summary>(is a text field, serial). The serial goes up every time a different text field gets focus.</summary>
    public event Action<bool, int>? Changed;

    public bool IsTextField { get { lock (gate) return current; } }
    public int Serial { get { lock (gate) return serial; } }

    public FieldWatcher(bool includeOwnProcess = false)
    {
        this.includeOwnProcess = includeOwnProcess;
        thread = new Thread(Run) { IsBackground = true, Name = "field-watch" };
        thread.SetApartmentState(ApartmentState.MTA); // UI Automation events want an MTA thread
        thread.Start();
    }

    void Run()
    {
        try
        {
            handler = (s, _) => Evaluate(s as AutomationElement);
            Automation.AddAutomationFocusChangedEventHandler(handler);
            Evaluate(Focused());
            // Also look every so often: a field can turn read-only, or an app can skip the focus event.
            while (!stop.Wait(700)) Evaluate(Focused());
        }
        catch (Exception ex) { AppLog.Write("field watcher: " + ex.Message); }
        finally
        {
            try { if (handler != null) Automation.RemoveAutomationFocusChangedEventHandler(handler); } catch { }
        }
    }

    static AutomationElement? Focused()
    {
        try { return AutomationElement.FocusedElement; } catch { return null; }
    }

    void Evaluate(AutomationElement? el)
    {
        bool on = false;
        int[]? id = null;
        try
        {
            if (el != null && IsTextInput(el)) { on = true; id = el.GetRuntimeId(); }
        }
        catch { on = false; }

        Action<bool, int>? notify = null;
        int s;
        lock (gate)
        {
            bool newField = on && (lastId == null || id == null || !id.SequenceEqual(lastId));
            if (on == current && !newField) return;
            if (newField) serial++;
            current = on;
            lastId = on ? id : null;
            s = serial;
            notify = Changed;
        }
        try { notify?.Invoke(on, s); } catch (Exception ex) { AppLog.Write("field notify: " + ex.Message); }
    }

    bool IsTextInput(AutomationElement el)
    {
        var c = el.Current;
        if (!includeOwnProcess && c.ProcessId == Environment.ProcessId) return false;
        if (!c.IsEnabled) return false;
        var type = c.ControlType;
        if (type == ControlType.Edit)
            return !(el.TryGetCurrentPattern(ValuePattern.Pattern, out var vp) && ((ValuePattern)vp).Current.IsReadOnly);
        // Documents (Notepad, Word, code editors) and editable combo boxes count only when they can be written to;
        // a web page body is a read-only document and must not pop the keyboard up.
        if (type == ControlType.Document || type == ControlType.ComboBox || type == ControlType.Custom)
            return el.TryGetCurrentPattern(ValuePattern.Pattern, out var vp2) && !((ValuePattern)vp2).Current.IsReadOnly;
        return false;
    }

    public void Dispose()
    {
        stop.Set();
        thread.Join(1500);
    }
}
