using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace TaskbarWidget;

/// <summary>Options for a <see cref="Widget"/>.</summary>
public sealed class WidgetOptions
{
    /// <summary>Allow dragging the widget to reorder it among other taskbar widgets. Default true.</summary>
    public bool AllowReorder { get; init; } = true;

    /// <summary>Exit the process if another instance of this widget is already running. Default true.</summary>
    public bool SingleInstance { get; init; } = true;

    /// <summary>
    /// Extra drawing room above the taskbar, in DIPs (default 0). Elements may draw into it (negative Y);
    /// it stays click-through except where something is drawn. Useful for pop-out hover effects.
    /// </summary>
    public float OverflowTop { get; init; }

    /// <summary>Modifier that makes right-click open the menu even when a right-click handler exists. Default Shift.</summary>
    public MenuModifier MenuModifier { get; init; } = MenuModifier.Shift;

    /// <summary>Items for the widget's context menu. "Exit" is always appended.</summary>
    public Action<MenuBuilder>? Menu { get; init; }

    /// <summary>
    /// Drag the widget up off the taskbar to pick it up as a bubble, then drop it onto any taskbar,
    /// including another monitor's. Releasing the bubble above a monitor drops it onto that monitor's
    /// taskbar. Default true. Needs <see cref="AllowReorder"/>.
    /// </summary>
    public bool AllowDetach { get; init; } = true;

    /// <summary>
    /// Icon shown in the drag bubble. Defaults to the widget's first <see cref="Ui.Image"/>, or the
    /// first letter of its name.
    /// </summary>
    public WidgetImage? Icon { get; init; }

    /// <summary>
    /// Draws the drag bubble's icon yourself: <c>(g, size)</c> draws into a <c>size</c>×<c>size</c> DIP
    /// box at (0, 0). Takes precedence over <see cref="Icon"/>.
    /// </summary>
    public Action<Graphics, float>? DrawIcon { get; init; }
}

/// <summary>Which modifier + right-click always opens the widget menu.</summary>
public enum MenuModifier { Shift, Ctrl, Alt, None }

/// <summary>Current keyboard modifier state (useful inside click handlers).</summary>
public static class Input
{
    public static bool Shift => Native.GetKeyState(Native.VK_SHIFT) < 0;
    public static bool Ctrl => Native.GetKeyState(Native.VK_CONTROL) < 0;
    public static bool Alt => Native.GetKeyState(Native.VK_MENU) < 0;
}

/// <summary>
/// A widget living on the Windows 11 taskbar, rendered with Direct2D into a per-pixel-alpha layered window.
/// </summary>
/// <example>
/// <code>
/// var w = new Widget("Hello", ui => ui.Text("Hello!"));
/// w.Show();
/// Widget.Run();
/// </code>
/// </example>
public sealed unsafe class Widget : IDisposable
{
    // Layout of the widget box (DIPs). The hover pill is inset like native taskbar buttons.
    const float InsetX = 2, InsetY = 4, Padding = 8, HoverRadius = 5;

    const uint WM_INVALIDATE = Native.WM_APP + 1, WM_RELAYOUT = Native.WM_APP + 2, WM_INVOKE = Native.WM_APP + 3;
    const uint WM_THREAD_RECREATE = Native.WM_APP + 9; // posted to the thread when a window dies unexpectedly
    const int TimerAnim = 1, TimerSafety = 2, TimerTooltip = 3, TimerDragKeys = 4, TimerUserBase = 100;
    const int SafetyIntervalMs = 1000, TooltipDelayMs = 450, FlyoutDelayMs = 120;

    // Drag bubble (DIPs). The cursor must go DetachMargin above the taskbar to pick the widget up.
    const float DetachMargin = 24, BubbleRadius = 22, BubbleIcon = 26;
    const string BubbleClassPrefix = "TaskbarWidgetBubble_"; // not a widget-row class: nobody makes room for it

    /// <summary>
    /// Lift: the widget's box morphs into the bubble under the cursor. Merge: the bubble shrinks back into
    /// the widget (dragged onto a taskbar). Fly: after the release, the bubble drops onto a taskbar slot.
    /// </summary>
    enum BubblePhase { None, Lift, Merge, Fly }

    static readonly List<Widget> All = new();
    static IntPtr _fgHook, _locHook;
    static uint _locHookPid, _taskbarCreatedMsg, _uiThreadId;
    static Mutex? _instanceMutex;

    readonly string _name;
    readonly Action<Ui> _build;
    readonly WidgetOptions _options;
    readonly Surface _surface = new();
    readonly Tooltip _tooltip = new();
    readonly ConcurrentQueue<Action> _invokeQueue = new();
    readonly Dictionary<int, (Action Callback, uint Ms, bool Once)> _timers = new();
    int _nextTimer = TimerUserBase;

    IntPtr _hwnd, _owner;
    bool _closing, _disposed;
    int _invalidatePending, _relayoutPending;

    // Content
    Ui? _ui;
    List<Element> _elements = new();
    float[] _elemHover = Array.Empty<float>();
    float _scale = 1;
    int _width, _height;      // _height = taskbar band; the window is _overflow px taller
    int _overflow;
    bool _frameRequested;

    // Placement
    WidgetHome? _home;        // monitor the widget lives on (null = main taskbar), from WidgetPlacement
    bool _displaced;          // that monitor has no taskbar right now, so we sit on the main one
    bool _secondaryClass;     // the window uses TaskbarLayout.SecondaryClassPrefix
    long _homeMissingSince;   // our monitor's taskbar vanished at this tick (0 = it's there)
    TaskbarInfo _tb;
    double _x;
    int _targetX, _y;
    bool _placed, _visible, _hiddenForFullscreen;

    // Interaction
    bool _mouseInside, _mouseDown, _dragging;
    int _hoverIndex = -1, _pressIndex = -1;
    float _hoverAnim, _pressAnim;
    int _downScreenX, _dragOffset;
    IntPtr _bubbleHwnd;
    readonly Surface _bubbleSurface = new();
    bool _bubble;             // dragging off the taskbar: the widget is hidden and the bubble follows the cursor
    bool _bubbleShown;        // the bubble window is on screen (also while it morphs or flies after the drag)
    // Bubble morph. Shape 0 = the widget's hover box, 1 = the round bubble; card = the bubble's opacity.
    BubblePhase _phase;
    float _phaseP, _phaseDur;
    double _bubbleCx, _bubbleCy, _fromCx, _fromCy;
    float _shape, _card, _fromShape, _fromCard, _fromAlpha;
    float _alpha = 1;         // widget window opacity: it cross-fades with the bubble
    List<string>? _dragOriginalOrder;
    List<string>? _lastPreview;
    long _lastTick;

    public Widget(string name, Action<Ui> build, WidgetOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-')))
            throw new ArgumentException("Widget name must be non-empty and contain only letters, digits, '_' or '-'.", nameof(name));
        _name = name;
        _build = build;
        _options = options ?? new WidgetOptions();
    }

    public string Name => _name;
    /// <summary>The widget's window. It changes when the widget moves between the main and a secondary taskbar.</summary>
    public IntPtr Handle => _hwnd;
    public float Scale => _scale;
    public Theme Theme => Theme.Current;

    /// <summary>Raised on the UI thread after the PC resumes from sleep (good moment to refresh data).</summary>
    public event Action? Resumed;

    // ── Public API ──────────────────────────────────────────────────────

    /// <summary>Creates the widget window and places it on the taskbar. Call on the thread that will run <see cref="Run"/>.</summary>
    public void Show()
    {
        if (_disposed || _hwnd != IntPtr.Zero) return;
        Log.Init(_name);

        if (_options.SingleInstance)
        {
            _instanceMutex = new Mutex(true, $@"Local\TaskbarWidget.Instance.{_name}", out bool created);
            if (!created) { Log.Write("Another instance is already running; exiting."); Environment.Exit(0); }
        }

        EnsureProcessInit();
        All.Add(this);
        WidgetOrder.EnsureRegistered(_name);
        _home = WidgetPlacement.Get(_name);

        var tb = TaskbarLayout.Query(_home);
        _secondaryClass = !tb.IsPrimary;
        CreateWindow(tb.Valid ? tb.Handle : IntPtr.Zero);
        if (_hwnd == IntPtr.Zero) throw new InvalidOperationException("Could not create the widget window");
        Log.Write($"Started. {tb}");

        DrainInvokeQueue();
        Relayout();
        WidgetOrder.Broadcast(); // let other widgets make room
    }

    /// <summary>Rebuilds and repaints the widget. Thread-safe; multiple calls are coalesced.</summary>
    public void Invalidate()
    {
        if (_hwnd == IntPtr.Zero) return;
        if (Interlocked.Exchange(ref _invalidatePending, 1) == 0)
            Native.PostMessageW(_hwnd, WM_INVALIDATE, 0, 0);
    }

    /// <summary>Runs <paramref name="action"/> on the UI thread. Thread-safe.</summary>
    public void Post(Action action)
    {
        _invokeQueue.Enqueue(action);
        if (_hwnd != IntPtr.Zero) Native.PostMessageW(_hwnd, WM_INVOKE, 0, 0);
    }

    /// <summary>Repeating timer on the UI thread. Returns a handle for <see cref="ClearTimer"/>.</summary>
    public int SetInterval(TimeSpan interval, Action callback) => AddTimer(interval, callback, once: false);

    /// <summary>One-shot timer on the UI thread.</summary>
    public int SetTimeout(TimeSpan delay, Action callback) => AddTimer(delay, callback, once: true);

    public void ClearTimer(int handle)
    {
        if (_timers.Remove(handle) && _hwnd != IntPtr.Zero) Native.KillTimer(_hwnd, handle);
    }

    /// <summary>Opens the widget's context menu at the cursor.</summary>
    public void ShowMenu()
    {
        var mb = new MenuBuilder();
        _options.Menu?.Invoke(mb);
        if (mb.Items.Count > 0) mb.Separator();
        mb.Item("Exit", Exit);

        var menu = Native.CreatePopupMenu();
        for (int i = 0; i < mb.Items.Count; i++)
        {
            var it = mb.Items[i];
            uint flags = it.Text == null ? Native.MF_SEPARATOR
                : Native.MF_STRING | (it.Checked ? Native.MF_CHECKED : 0) | (it.Enabled ? 0 : Native.MF_GRAYED);
            Native.AppendMenuW(menu, flags, i + 1, it.Text);
        }

        _tooltip.Hide();
        Native.GetCursorPos(out var pt);
        bool fg = Native.SetForegroundWindow(_hwnd); // required so the menu closes when clicking elsewhere
        int cmd = Native.TrackPopupMenuEx(menu,
            Native.TPM_RETURNCMD | Native.TPM_RIGHTBUTTON | Native.TPM_BOTTOMALIGN | Native.TPM_NONOTIFY,
            pt.X, pt.Y, _hwnd, IntPtr.Zero);
        Log.Debug($"menu fg={fg} cmd={cmd} err={Marshal.GetLastWin32Error()}");
        Native.DestroyMenu(menu);
        Native.PostMessageW(_hwnd, 0 /* WM_NULL */, 0, 0);

        if (cmd > 0 && cmd <= mb.Items.Count) mb.Items[cmd - 1].Action?.Invoke();
    }

    /// <summary>Runs the message loop until <see cref="Exit"/> is called or all widgets are closed.</summary>
    public static void Run()
    {
        Native.MSG msg;
        while (Native.GetMessageW(&msg, IntPtr.Zero, 0, 0) > 0)
        {
            if (msg.hwnd == IntPtr.Zero && msg.message == WM_THREAD_RECREATE)
            {
                foreach (var w in All.ToArray()) w.RecreateIfLost();
                continue;
            }
            Native.TranslateMessage(&msg);
            Native.DispatchMessageW(&msg);
        }
    }

    /// <summary>Closes every widget in this process and ends <see cref="Run"/>.</summary>
    public static void Exit()
    {
        foreach (var w in All.ToArray()) w.Dispose();
        Native.PostQuitMessage(0);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _closing = true;
        _tooltip.Dispose();
        if (_bubbleHwnd != IntPtr.Zero && Native.IsWindow(_bubbleHwnd)) Native.DestroyWindow(_bubbleHwnd);
        _bubbleHwnd = IntPtr.Zero;
        if (_hwnd != IntPtr.Zero && Native.IsWindow(_hwnd)) Native.DestroyWindow(_hwnd);
        _hwnd = IntPtr.Zero;
        _surface.Dispose();
        _bubbleSurface.Dispose();
        All.Remove(this);
        WidgetOrder.Broadcast(); // neighbours close the gap
        if (All.Count == 0) RemoveHooks();
    }

    // ── Setup ───────────────────────────────────────────────────────────

    static void EnsureProcessInit()
    {
        if (_uiThreadId != 0) return;
        _uiThreadId = GetCurrentThreadId();
        Native.SetThreadDpiAwarenessContext(-4); // per-monitor v2 even if the app manifest forgot it
        Native.CoInitializeEx(IntPtr.Zero, 2);   // STA, for WIC
        _taskbarCreatedMsg = Native.RegisterWindowMessageW("TaskbarCreated");
        try { Native.SetPreferredAppMode(1); Native.FlushMenuThemes(); } catch { /* older Windows */ }
        _fgHook = Native.SetWinEventHook(Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_FOREGROUND, IntPtr.Zero,
            &WinEventProc, 0, 0, Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS);
        // Watchdog: a window-less timer with a TIMERPROC is dispatched even inside modal loops
        // (menus, message boxes), so a widget whose window died is always brought back.
        SetTimer(IntPtr.Zero, IntPtr.Zero, 2000, &WatchdogProc);
    }

    [DllImport("user32.dll")] static extern IntPtr SetTimer(IntPtr hwnd, IntPtr id, uint ms, delegate* unmanaged<IntPtr, uint, IntPtr, uint, void> proc);

    [UnmanagedCallersOnly]
    static void WatchdogProc(IntPtr hwnd, uint msg, IntPtr id, uint time)
    {
        try { foreach (var w in All.ToArray()) w.RecreateIfLost(); } catch { }
    }

    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern bool PostThreadMessageW(uint thread, uint msg, IntPtr w, IntPtr l);

    /// <summary>Taskbar/tray geometry changes come from explorer; watch just that process (cheap, event driven).</summary>
    static void EnsureExplorerHook(IntPtr taskbar)
    {
        if (taskbar == IntPtr.Zero) return;
        Native.GetWindowThreadProcessId(taskbar, out uint pid);
        if (pid == 0 || pid == _locHookPid) return;
        if (_locHook != IntPtr.Zero) Native.UnhookWinEvent(_locHook);
        _locHook = Native.SetWinEventHook(Native.EVENT_OBJECT_LOCATIONCHANGE, Native.EVENT_OBJECT_LOCATIONCHANGE, IntPtr.Zero,
            &WinEventProc, pid, 0, Native.WINEVENT_OUTOFCONTEXT);
        _locHookPid = pid;
    }

    static void RemoveHooks()
    {
        if (_fgHook != IntPtr.Zero) Native.UnhookWinEvent(_fgHook);
        if (_locHook != IntPtr.Zero) Native.UnhookWinEvent(_locHook);
        _fgHook = _locHook = IntPtr.Zero; _locHookPid = 0;
    }

    [UnmanagedCallersOnly]
    static void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        try
        {
            if (ev == Native.EVENT_OBJECT_LOCATIONCHANGE)
            {
                if (idObject != 0 || hwnd == IntPtr.Zero) return; // OBJID_WINDOW only (skips cursor/caret noise)
                foreach (var w in All)
                    if (hwnd == w._tb.Handle || hwnd == w._tb.TrayHandle) w.RequestRelayout();
            }
            else
            {
                foreach (var w in All) w.RequestRelayout();
            }
        }
        catch { }
    }

    void CreateWindow(IntPtr owner, bool resetInput = true)
    {
        // Widgets on a secondary taskbar use their own class so older library versions (which pack every
        // TaskbarWidget_ window onto the main taskbar) don't leave a gap for them.
        string cls = (_secondaryClass ? TaskbarLayout.SecondaryClassPrefix : TaskbarLayout.ClassPrefix) + _name;
        const uint exStyle = Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST | Native.WS_EX_NOACTIVATE;
        _owner = owner;
        _hwnd = Win32Window.Create(cls, exStyle, owner, WndProc);
        if (_hwnd == IntPtr.Zero && owner != IntPtr.Zero)
        {
            // The owner may be a taskbar that is being torn down; try unowned, re-own later.
            _owner = IntPtr.Zero;
            _hwnd = Win32Window.Create(cls, exStyle, IntPtr.Zero, WndProc);
        }
        if (_hwnd == IntPtr.Zero) { Log.Write("CreateWindowEx failed; will retry."); return; }

        // Fresh window: forget per-window state. Messages posted to a dead window were lost, so
        // clear the coalescing flags and re-post anything outstanding.
        _placed = _visible = false;
        if (resetInput)
        {
            _mouseInside = _mouseDown = _dragging = _bubble = false;
            _pressIndex = _hoverIndex = -1;
        }
        else if (_dragging) Native.SetTimer(_hwnd, TimerDragKeys, 50, IntPtr.Zero);
        _invalidatePending = _relayoutPending = 0;
        Native.SetTimer(_hwnd, TimerSafety, SafetyIntervalMs, IntPtr.Zero);
        foreach (var (id, t) in _timers) Native.SetTimer(_hwnd, id, t.Ms, IntPtr.Zero);
        EnsureExplorerHook(_owner);
        if (!_invokeQueue.IsEmpty) Native.PostMessageW(_hwnd, WM_INVOKE, 0, 0);
    }

    /// <summary>Our window can be destroyed along with its owner when explorer crashes. Bring it back.</summary>
    void RecreateIfLost()
    {
        if (_closing || _disposed || (_hwnd != IntPtr.Zero && Native.IsWindow(_hwnd))) return;
        Log.Write("Widget window was destroyed (explorer restart?); recreating.");
        HideBubble();
        var tb = TaskbarLayout.Query(_home);
        _secondaryClass = !tb.IsPrimary;
        CreateWindow(tb.Valid ? tb.Handle : IntPtr.Zero);
        if (_hwnd == IntPtr.Zero) return; // watchdog retries
        Rebuild();
        Relayout();
    }

    int AddTimer(TimeSpan t, Action cb, bool once)
    {
        int id = _nextTimer++;
        uint ms = (uint)Math.Clamp(t.TotalMilliseconds, 10, int.MaxValue);
        _timers[id] = (cb, ms, once);
        if (_hwnd != IntPtr.Zero) Native.SetTimer(_hwnd, id, ms, IntPtr.Zero);
        return id;
    }

    void DrainInvokeQueue()
    {
        while (_invokeQueue.TryDequeue(out var a))
        {
            try { a(); } catch (Exception ex) { Log.Write($"Posted action failed: {ex}"); }
        }
    }

    // ── Build / paint ───────────────────────────────────────────────────

    void Rebuild()
    {
        var ui = new Ui(_scale, Theme.Current);
        try { _build(ui); }
        catch (Exception ex) { Log.Write($"Build callback failed: {ex}"); }

        float x = 0;
        bool first = true, prevSpacer = false;
        foreach (var e in ui.Elements)
        {
            if (e.IsSpacer) { x += e.Width; prevSpacer = true; continue; }
            if (!first && !prevSpacer) x += ui.Spacing;
            e.X = x;
            x += e.Width;
            first = false; prevSpacer = false;
        }

        _ui = ui;
        _elements = ui.Elements;
        if (_elemHover.Length != _elements.Count) Array.Resize(ref _elemHover, _elements.Count);
        if (_hoverIndex >= _elements.Count) _hoverIndex = -1;
        _width = (int)MathF.Ceiling((Math.Max(x, 8) + 2 * (InsetX + Padding)) * _scale);
    }

    void Paint()
    {
        if (_hwnd == IntPtr.Zero || _height <= 0 || _width <= 0) return;
        var theme = Theme.Current;
        float s = _scale;
        float top = _overflow;

        _surface.EnsureSize(_width, _height + _overflow);
        _surface.Begin(hitAlpha: false);
        // The taskbar band gets a near-invisible fill so all of it receives mouse input (fully transparent
        // layered pixels are click-through). The overflow area above stays click-through unless drawn on.
        _surface.FillRect(new RectF(0, top, _width, top + _height), new Color(1, 0, 0, 0));

        // Hover pill, like native taskbar buttons.
        float hv = Ease(_hoverAnim);
        if (hv > 0.001f)
        {
            var box = new RectF(InsetX * s, top + InsetY * s, _width - InsetX * s, top + _height - InsetY * s);
            var fill = Color.Lerp(theme.HoverFill, theme.PressedFill, Ease(_pressAnim));
            _surface.FillRoundRect(box, HoverRadius * s, fill.WithOpacity(hv));
            float hb = 0.5f * MathF.Max(1, MathF.Round(s));
            _surface.StrokeRoundRect(new RectF(box.L + hb, box.T + hb, box.R - hb, box.B - hb), HoverRadius * s,
                theme.HoverStroke.WithOpacity(hv), hb * 2);
        }

        _frameRequested = false;
        var g = new Graphics(s, theme) { Surface = _surface, FrameRequested = () => _frameRequested = true };
        float ox = (InsetX + Padding) * s;
        // The hovered element is drawn last so pop-out effects sit on top of their neighbours.
        for (int pass = 0; pass < 2; pass++)
        {
            for (int i = 0; i < _elements.Count; i++)
            {
                if ((i == _hoverIndex) != (pass == 1)) continue;
                var e = _elements[i];
                if (e.IsSpacer || e.Draw == null) continue;
                g.OriginX = MathF.Round(ox + e.X * s);
                g.OriginY = MathF.Round(top + (_height - e.Height * s) / 2f);
                var state = new ElementState(Ease(_elemHover[i]), i == _pressIndex ? Ease(_pressAnim) : 0);
                try { e.Draw(g, state); }
                catch (Exception ex) { Log.Write($"Draw failed: {ex.Message}"); }
            }
        }

        _surface.End();
        Present();
        if (_frameRequested) StartAnim(); // an element is animating: keep the frame clock running
    }

    void Present()
    {
        var pos = new Native.POINT { X = (int)Math.Round(_x), Y = _y };
        var size = new Native.SIZE { cx = _surface.Width, cy = _surface.Height };
        var src = new Native.POINT();
        var blend = new Native.BLENDFUNCTION { SourceConstantAlpha = (byte)Math.Clamp(MathF.Round(255 * _alpha), 0, 255), AlphaFormat = 1 };
        Native.UpdateLayeredWindow(_hwnd, IntPtr.Zero, &pos, &size, _surface.Hdc, &src, 0, &blend, Native.ULW_ALPHA);
    }

    static float Ease(float t) => t <= 0 ? 0 : t >= 1 ? 1 : t * t * (3 - 2 * t);
    static float EaseOut(float t) { t = Math.Clamp(t, 0, 1); float u = 1 - t; return 1 - u * u * u; }
    static float Ramp(float t, float from, float to) => Math.Clamp((t - from) / (to - from), 0, 1);
    static float Lerp(float a, float b, float t) => a + (b - a) * t;

    // ── Placement ───────────────────────────────────────────────────────

    void RequestRelayout()
    {
        if (_hwnd != IntPtr.Zero && Interlocked.Exchange(ref _relayoutPending, 1) == 0)
            Native.PostMessageW(_hwnd, WM_RELAYOUT, 0, 0);
    }

    void Relayout()
    {
        _relayoutPending = 0;
        if (_hwnd == IntPtr.Zero || _closing || _dragging || _phase == BubblePhase.Fly) return; // the fly re-runs us when it lands

        var tb = TaskbarLayout.Query(_home, out bool found);
        if (!found)
        {
            // Our monitor's taskbar is gone (monitor off or unplugged). Give it a few seconds (explorer restarts
            // recreate the main taskbar first), then sit on the main taskbar until it comes back. _home is kept,
            // so the safety timer brings us back as soon as that monitor's taskbar reappears.
            long now = Environment.TickCount64;
            if (_homeMissingSince == 0) _homeMissingSince = now;
            if (now - _homeMissingSince < 5000) { SetVisible(false); return; }
            if (!_displaced) Log.Write($"Home monitor {_home?.Device} has no taskbar; using the main one until it's back.");
            _displaced = true;
        }
        else
        {
            if (_displaced) Log.Write($"Home monitor is back: {tb}");
            _homeMissingSince = 0;
            _displaced = false;
            RefreshHome(tb);
        }

        // Moving between the main taskbar and a secondary one changes the window class.
        if (tb.IsPrimary == _secondaryClass) SwitchWindow(tb);
        if (_hwnd == IntPtr.Zero) return;

        if (!tb.Valid || !tb.OnScreen)
        {
            // Never guess a position: with no usable taskbar the old code fell back to (x, 0) — the
            // "widget jumped to the top of the screen" bug. Hide and wait for the next valid geometry.
            if (_tb.Valid != tb.Valid || _tb.OnScreen != tb.OnScreen) Log.Write($"Hiding: {tb}");
            _tb = tb;
            SetVisible(false);
            return;
        }

        if (tb.Handle != _owner)
        {
            // Explorer restarted, or we moved to another monitor's taskbar.
            Log.Write($"Taskbar changed ({_owner:X} -> {tb.Handle:X}); re-owning.");
            Reown(tb.Handle);
            _placed = false;
        }

        if (!_tb.Valid || !_tb.OnScreen || tb.Rect.Top != _tb.Rect.Top || tb.Handle != _tb.Handle) _placed = false;
        _tb = tb;
        bool geometryChanged = ApplyMetrics(tb);

        if (TaskbarLayout.IsFullscreenAppActive(tb))
        {
            if (!_hiddenForFullscreen) Log.Debug("fullscreen app → hide");
            _hiddenForFullscreen = true;
            SetVisible(false);
            return;
        }
        _hiddenForFullscreen = false;

        int x = TaskbarLayout.ComputeX(tb, _name, _hwnd, _width);
        _targetX = x;
        _y = tb.Rect.Top - _overflow;

        if (!_placed || !_visible)
        {
            _x = x;          // snap: first placement / coming back from hidden
            _placed = true;
            Paint();
            SetVisible(true);
        }
        else if (geometryChanged)
        {
            Paint();
            if ((int)Math.Round(_x) != x) StartAnim();
        }
        else if ((int)Math.Round(_x) != x)
        {
            StartAnim();     // glide to the new slot
        }
    }

    /// <summary>Owns the window to <paramref name="taskbar"/> so it stays above it in z-order.</summary>
    void Reown(IntPtr taskbar)
    {
        Native.SetWindowLongPtrW(_hwnd, -8 /* GWLP_HWNDPARENT */, taskbar);
        _owner = taskbar;
        // A (re)created taskbar is topmost above us; re-owning alone doesn't change z-order.
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0,
            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        EnsureExplorerHook(taskbar);
    }

    /// <summary>Adopts the taskbar's DPI and height. Returns true if the widget was rebuilt.</summary>
    bool ApplyMetrics(in TaskbarInfo tb)
    {
        if (MathF.Abs(tb.Scale - _scale) <= 0.001f && tb.Rect.Height == _height && _ui != null) return false;
        int oldWidth = _width;
        _scale = tb.Scale;
        _height = tb.Rect.Height;
        _overflow = (int)MathF.Ceiling(_options.OverflowTop * _scale);
        Rebuild();
        if (_width != oldWidth) WidgetOrder.Broadcast(); // neighbours must use our new width
        return true;
    }

    /// <summary>
    /// Replaces the window with one of the other class (main ↔ secondary taskbar). The new window starts
    /// hidden; the old one is destroyed, so its neighbours close the gap.
    /// </summary>
    void SwitchWindow(in TaskbarInfo tb)
    {
        var old = _hwnd;
        bool hadCapture = old != IntPtr.Zero && Native.GetCapture() == old;
        _tooltip.Hide();
        _secondaryClass = !tb.IsPrimary;
        CreateWindow(tb.Valid ? tb.Handle : IntPtr.Zero, resetInput: false);
        if (_hwnd == IntPtr.Zero) { _hwnd = old; _secondaryClass = !_secondaryClass; return; } // keep the old one
        Log.Write($"Switched to the {(_secondaryClass ? "secondary" : "main")} taskbar window class. {tb}");
        if (hadCapture) Native.SetCapture(_hwnd);
        if (old != IntPtr.Zero && Native.IsWindow(old)) Native.DestroyWindow(old); // ignored by WndProc: not _hwnd
        _tb = default;
        WidgetOrder.Broadcast();
    }

    void SetVisible(bool visible)
    {
        if (visible == _visible) return;
        _visible = visible;
        if (visible)
        {
            Native.ShowWindow(_hwnd, Native.SW_SHOWNOACTIVATE);
            Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }
        else
        {
            _tooltip.Hide();
            Native.ShowWindow(_hwnd, Native.SW_HIDE);
        }
        WidgetOrder.Broadcast(); // others include/exclude us
    }

    void StartAnim()
    {
        _lastTick = Environment.TickCount64;
        Native.SetTimer(_hwnd, TimerAnim, 15, IntPtr.Zero);
    }

    void AnimTick()
    {
        long now = Environment.TickCount64;
        float dt = Math.Clamp(now - _lastTick, 1, 50) / 1000f;
        _lastTick = now;
        bool active = false, repaint = _frameRequested, moved = false;

        // Position: exponential glide (time-constant based, so frame drops don't change the speed).
        if (!_dragging && Math.Abs(_targetX - _x) > 0.01)
        {
            double k = 1 - Math.Exp(-dt / 0.055);
            _x += (_targetX - _x) * k;
            if (Math.Abs(_targetX - _x) < 0.5) _x = _targetX; else active = true;
            moved = true;
        }

        repaint |= Step(ref _hoverAnim, _mouseInside && !_dragging ? 1 : 0, dt / 0.12f, ref active);
        repaint |= Step(ref _pressAnim, _mouseDown && !_dragging ? 1 : 0, dt / 0.08f, ref active);
        for (int i = 0; i < _elemHover.Length; i++)
            repaint |= Step(ref _elemHover[i], i == _hoverIndex && !_dragging ? 1 : 0, dt / 0.14f, ref active);

        float alpha = _alpha;
        if (_phase != BubblePhase.None && StepBubble(dt)) active = true;

        if (repaint) Paint(); // also presents at the new position
        else if (_alpha != alpha && _visible) { Present(); moved = false; }
        if (_frameRequested) active = true;
        else if (moved)
            Native.SetWindowPos(_hwnd, IntPtr.Zero, (int)Math.Round(_x), _y, 0, 0,
                Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
        if (!active) Native.KillTimer(_hwnd, TimerAnim);
    }

    static bool Step(ref float v, float target, float amount, ref bool active)
    {
        if (v == target) return false;
        v = target > v ? Math.Min(target, v + amount) : Math.Max(target, v - amount);
        if (v != target) active = true;
        return true;
    }

    // ── Input ───────────────────────────────────────────────────────────

    int HitTest(int px)
    {
        float s = _scale, ox = (InsetX + Padding) * s;
        float half = (_ui?.Spacing ?? 0) * s / 2;
        for (int i = 0; i < _elements.Count; i++)
        {
            var e = _elements[i];
            if (e.IsSpacer || !e.Interactive) continue;
            float l = ox + e.X * s - half, r = ox + (e.X + e.Width) * s + half;
            if (px >= l && px < r) return i;
        }
        return -1;
    }

    (string? Title, string? Body) CurrentTooltip()
    {
        if (_hoverIndex >= 0 && _hoverIndex < _elements.Count)
        {
            var e = _elements[_hoverIndex];
            if (e.TipTitle != null || e.TipBody != null) return (e.TipTitle, e.TipBody);
        }
        return (_ui?.TooltipTitle, _ui?.TooltipBody);
    }

    Element? HoveredFlyout() =>
        _hoverIndex >= 0 && _hoverIndex < _elements.Count && _elements[_hoverIndex].FlyoutDraw != null ? _elements[_hoverIndex] : null;

    void ShowTooltip()
    {
        if (!_mouseInside || _dragging || _mouseDown || !_visible) return;
        float s = _scale;
        var anchor = new Native.RECT
        {
            Left = (int)Math.Round(_x + InsetX * s), Right = (int)Math.Round(_x + _width - InsetX * s),
            Top = _overflow > 0 ? _y : _y + (int)(InsetY * s), Bottom = _y + _overflow + _height,
        };
        if (HoveredFlyout() is { } fe)
        {
            // Anchored to the element, so the card rises out of it.
            float ox = (InsetX + Padding) * s;
            anchor.Left = (int)Math.Round(_x + ox + fe.X * s);
            anchor.Right = (int)Math.Round(_x + ox + (fe.X + fe.Width) * s);
            _tooltip.ShowFlyout(_hwnd, anchor, fe.FlyoutWidth, fe.FlyoutHeight, fe.FlyoutDraw!, s, Theme.Current);
            return;
        }
        var (title, body) = CurrentTooltip();
        _tooltip.Show(_hwnd, anchor, title, body, s, Theme.Current);
    }

    void ArmLeaveTracking()
    {
        var tme = new Native.TRACKMOUSEEVENT { cbSize = (uint)sizeof(Native.TRACKMOUSEEVENT), dwFlags = Native.TME_LEAVE, hwndTrack = _hwnd };
        Native.TrackMouseEvent(&tme);
    }

    void OnMouseMove(int x)
    {
        // Re-armed on every move: capture (click/drag) can swallow the pending leave notification.
        if (!_mouseDown) ArmLeaveTracking();
        if (!_mouseInside)
        {
            _mouseInside = true;
            Native.SetTimer(_hwnd, TimerTooltip, TooltipDelayMs, IntPtr.Zero);
            StartAnim();
        }

        if (_mouseDown && !_dragging && _options.AllowReorder)
        {
            Native.GetCursorPos(out var p);
            bool sideways = Math.Abs(p.X - _downScreenX) > 5 * _scale;
            bool lifted = _options.AllowDetach && _tb.Valid && p.Y < _tb.Rect.Top - DetachPx;
            if (sideways || lifted) BeginDrag();
        }
        if (_dragging)
        {
            DragMove();
            return;
        }

        int idx = HitTest(x);
        if (idx != _hoverIndex)
        {
            _hoverIndex = idx;
            StartAnim();
            if (_tooltip.IsVisible) ShowTooltip(); // update in place
            else if (HoveredFlyout() != null && !_mouseDown)
                Native.SetTimer(_hwnd, TimerTooltip, FlyoutDelayMs, IntPtr.Zero); // flyouts open quicker than tooltips
        }
    }

    void OnMouseLeave()
    {
        if (_dragging || _mouseDown) return; // captured; we'll get a real leave after release
        _mouseInside = false;
        _hoverIndex = -1;
        Native.KillTimer(_hwnd, TimerTooltip);
        _tooltip.Hide();
        StartAnim();
    }

    void OnLeftDown(int x)
    {
        Log.Debug($"down x={x} hit={HitTest(x)}");
        _mouseDown = true;
        _pressIndex = HitTest(x);
        Native.GetCursorPos(out var p);
        _downScreenX = p.X;
        Native.SetCapture(_hwnd);
        Native.KillTimer(_hwnd, TimerTooltip);
        _tooltip.Hide();
        StartAnim();
    }

    void OnLeftUp(int x, int y)
    {
        Log.Debug($"up x={x} y={y} down={_mouseDown} drag={_dragging} press={_pressIndex} hit={HitTest(x)}");
        if (!_mouseDown) return;
        _mouseDown = false;
        bool wasDragging = _dragging;
        if (wasDragging) EndDrag(commit: true);
        Native.ReleaseCapture();
        StartAnim();

        bool inside = x >= 0 && y >= 0 && x < _width && y < _height + _overflow;
        if (!inside) { OnMouseLeave(); return; }
        ArmLeaveTracking();
        if (wasDragging) return;

        int idx = HitTest(x);
        if (idx != _pressIndex) return;
        var handler = idx >= 0 ? _elements[idx].Click : null;
        (handler ?? _ui?.Click)?.Invoke();
    }

    void OnRightUp(int x)
    {
        int idx = HitTest(x);
        var handler = idx >= 0 ? _elements[idx].RightClick : null;
        handler ??= _ui?.RightClick;
        bool forceMenu = _options.MenuModifier switch
        {
            MenuModifier.Shift => Input.Shift,
            MenuModifier.Ctrl => Input.Ctrl,
            MenuModifier.Alt => Input.Alt,
            _ => false,
        };
        if (handler == null || forceMenu) ShowMenu();
        else handler();
    }

    // ── Drag: reorder, pick up, move between taskbars ───────────────────

    int DetachPx => (int)((DetachMargin + _options.OverflowTop) * _scale);

    void BeginDrag()
    {
        _dragging = true;
        _dragOriginalOrder = new List<string>(WidgetOrder.Read());
        _dragOffset = _downScreenX - (int)Math.Round(_x);
        _lastPreview = null;
        _pressIndex = -1;
        Native.KillTimer(_hwnd, TimerTooltip);
        Native.SetTimer(_hwnd, TimerDragKeys, 50, IntPtr.Zero); // Esc cancels (we never have keyboard focus)
        _tooltip.Hide();
        StartAnim();
    }

    /// <summary>Cursor moved while dragging (reported by whichever window holds the capture).</summary>
    void DragMove()
    {
        Native.GetCursorPos(out var p);
        if (_bubble)
        {
            if (TryTaskbarAt(p, out var target)) LandOn(target, p);
            else if (_phase == BubblePhase.None) MoveBubble(p); // while lifting, the animation chases the cursor
            return;
        }

        if (_options.AllowDetach && !_tb.Contains(p, DetachPx))
        {
            // Off our taskbar: straight onto a neighbouring monitor's taskbar, or up into the air.
            if (TryTaskbarAt(p, out var other) && other.Handle != _tb.Handle) LandOn(other, p);
            else EnterBubble(p);
            return;
        }
        DragTo(p.X);
    }

    static bool TryTaskbarAt(Native.POINT p, out TaskbarInfo tb)
    {
        foreach (var t in TaskbarLayout.QueryAll())
            if (t.Contains(p)) { tb = t; return true; }
        tb = default;
        return false;
    }

    /// <summary>The usable taskbar on the monitor under <paramref name="p"/> (none if that monitor has no taskbar).</summary>
    static bool TryTaskbarOnMonitorAt(Native.POINT p, out TaskbarInfo tb)
    {
        var mon = Native.MonitorFromPoint(p, Native.MONITOR_DEFAULTTONULL);
        foreach (var t in TaskbarLayout.QueryAll())
            if (mon != IntPtr.Zero && t.Monitor == mon && t.Valid && t.OnScreen) { tb = t; return true; }
        tb = default;
        return false;
    }

    void DragTo(int cursorX)
    {
        var tb = _tb;
        int x = cursorX - _dragOffset;
        if (!tb.Valid) return;
        int minX = tb.Rect.Left + tb.Rect.Width / 3, maxX = tb.RightEdge - _width;
        x = Math.Clamp(x, Math.Min(minX, maxX), maxX);
        _x = _targetX = x;
        Native.SetWindowPos(_hwnd, IntPtr.Zero, x, _y, 0, 0,
            Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);

        var preview = SlotOrder(tb, x + _width / 2f);
        if (_lastPreview == null || !_lastPreview.SequenceEqual(preview))
        {
            _lastPreview = preview;
            WidgetOrder.Save(preview);
            WidgetOrder.Broadcast();
        }
    }

    /// <summary>
    /// The widget order with us in the slot on <paramref name="tb"/> whose centre is nearest
    /// <paramref name="center"/>. Slots come from the deterministic layout (not from where neighbours
    /// currently are mid-animation), so this can't flicker.
    /// </summary>
    List<string> SlotOrder(in TaskbarInfo tb, float center)
    {
        var order = WidgetOrder.Read();
        var others = TaskbarLayout.On(tb, TaskbarLayout.RunningWidgets()).Where(w => w.Hwnd != _hwnd)
            .OrderBy(w => IndexOrMax(order, w.Name)).ThenBy(w => w.Name, StringComparer.Ordinal).ToList();

        int best = 0; float bestDist = float.MaxValue, right = tb.RightEdge;
        for (int k = 0; k <= others.Count; k++)
        {
            float d = MathF.Abs(right - _width / 2f - center);
            if (d < bestDist) { bestDist = d; best = k; }
            if (k < others.Count) right -= others[k].Rect.Width;
        }

        var result = others.Select(w => w.Name).ToList();
        result.Insert(best, _name);
        return result;
    }

    static int IndexOrMax(List<string> order, string name) { int i = order.IndexOf(name); return i < 0 ? int.MaxValue : i; }

    /// <summary>
    /// Lifts the widget off the taskbar: its box morphs into a bubble under the cursor while the widget fades
    /// out, then the widget hides (neighbours close the gap).
    /// </summary>
    void EnterBubble(Native.POINT p)
    {
        EnsureBubbleWindow();
        if (_bubbleHwnd == IntPtr.Zero) { DragTo(p.X); return; } // no bubble: keep reordering
        _bubble = true;
        _hoverIndex = -1;
        _tooltip.Hide();
        _lastPreview = null;

        if (!_bubbleShown)
        {
            // Start invisible, exactly over the widget's box: the bubble grows out of the widget.
            (_bubbleCx, _bubbleCy) = BoxCenter();
            _shape = _card = 0;
            _bubbleShown = true;
            PaintBubble();
            Native.ShowWindow(_bubbleHwnd, Native.SW_SHOWNOACTIVATE);
        }
        Native.SetWindowPos(_bubbleHwnd, Native.HWND_TOPMOST, 0, 0, 0, 0,
            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        Native.SetCapture(_bubbleHwnd); // the bubble now reports moves and the release
        BeginPhase(BubblePhase.Lift, 0.22f);
    }

    /// <summary>
    /// The bubble was dragged onto <paramref name="target"/>: the widget reappears there under the cursor and
    /// claims a slot, and the bubble melts back into it.
    /// </summary>
    void LandOn(in TaskbarInfo target, Native.POINT p)
    {
        if (target.IsPrimary == _secondaryClass) SwitchWindow(target);
        else if (target.Handle != _owner) Reown(target.Handle);
        if (_hwnd == IntPtr.Zero) return;

        Log.Debug($"landing on {target}");
        _bubble = false;
        _tb = target;
        ApplyMetrics(target);
        _y = target.Rect.Top - _overflow;
        _dragOffset = _width / 2;
        int maxX = target.RightEdge - _width;
        _x = _targetX = Math.Clamp(p.X - _dragOffset, Math.Min(target.Rect.Left, maxX), maxX);
        _placed = true;
        Paint(); // at the widget's current (faded) opacity; the merge fades it in
        Native.ShowWindow(_hwnd, Native.SW_SHOWNOACTIVATE);
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0,
            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        _visible = true;
        if (_bubbleShown) // keep the bubble above the widget while it merges
            Native.SetWindowPos(_bubbleHwnd, Native.HWND_TOPMOST, 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        Native.SetCapture(_hwnd);
        if (_bubbleShown) BeginPhase(BubblePhase.Merge, 0.18f);
        else HideBubble();

        _lastPreview = null;
        DragTo(p.X);            // saves the slot: neighbours on that taskbar make room
        WidgetOrder.Broadcast(); // and the old taskbar's widgets close up
    }

    /// <summary>
    /// After a release in the air: the bubble falls onto <paramref name="dest"/>'s slot (already saved in the
    /// order file) and turns back into the widget. The widget window is shown transparent right away, so the
    /// neighbours open the gap while the bubble is on its way.
    /// </summary>
    void FlyTo(TaskbarInfo dest)
    {
        if (!dest.Valid || !dest.OnScreen || _bubbleHwnd == IntPtr.Zero)
        {
            HideBubble();
            WidgetOrder.Broadcast();
            Relayout();
            return;
        }

        bool sameWindow = dest.IsPrimary != _secondaryClass && dest.Handle == _owner;
        if (dest.IsPrimary == _secondaryClass) SwitchWindow(dest);
        else if (dest.Handle != _owner) Reown(dest.Handle);
        if (_hwnd == IntPtr.Zero) { HideBubble(); return; }

        Log.Debug($"dropping onto {dest}");
        _tb = dest;
        ApplyMetrics(dest);
        _y = dest.Rect.Top - _overflow;
        int x = TaskbarLayout.ComputeX(dest, _name, _hwnd, _width);
        if (!(sameWindow && _visible && (int)Math.Round(_x) == x)) _alpha = 0; // else: still fading out right there
        _x = _targetX = x;
        _placed = true;
        Paint();
        Native.ShowWindow(_hwnd, Native.SW_SHOWNOACTIVATE);
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0,
            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        _visible = true;
        Native.SetWindowPos(_bubbleHwnd, Native.HWND_TOPMOST, 0, 0, 0, 0,
            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        WidgetOrder.Broadcast();

        var (tx, ty) = BoxCenter();
        float dist = (float)Math.Sqrt((tx - _bubbleCx) * (tx - _bubbleCx) + (ty - _bubbleCy) * (ty - _bubbleCy)) / _scale;
        BeginPhase(BubblePhase.Fly, Math.Clamp(0.24f + dist / 2500f, 0.26f, 0.5f));
    }

    void HideBubble()
    {
        _bubble = _bubbleShown = false;
        _phase = BubblePhase.None;
        if (_bubbleHwnd != IntPtr.Zero) Native.ShowWindow(_bubbleHwnd, Native.SW_HIDE);
        if (_alpha != 1)
        {
            _alpha = 1;
            if (_visible && _hwnd != IntPtr.Zero && _surface.Width > 0) Present();
        }
    }

    /// <summary>Esc, a lost capture, or a release with nowhere to go: put everything back.</summary>
    void CancelDrag()
    {
        if (!_dragging) return;
        _mouseDown = false;
        _mouseInside = false;
        _pressIndex = _hoverIndex = -1;
        EndDrag(commit: false);
        Native.ReleaseCapture();
        StartAnim();
    }

    void EndDrag(bool commit)
    {
        if (!_dragging) return;
        bool wasBubble = _bubble;
        _dragging = false;
        _bubble = false;
        Native.KillTimer(_hwnd, TimerDragKeys);

        if (wasBubble && _bubbleShown && _bubbleHwnd != IntPtr.Zero)
        {
            // Released in the air: fall onto the taskbar of the monitor under the cursor, in the slot nearest
            // the cursor. Cancelled, or that monitor has no taskbar: fly back home.
            Native.GetCursorPos(out var p);
            TaskbarInfo dest;
            if (commit && TryTaskbarOnMonitorAt(p, out dest))
            {
                WidgetOrder.Save(SlotOrder(dest, p.X));
                SetHome(dest);
            }
            else
            {
                if (_dragOriginalOrder != null) WidgetOrder.Save(_dragOriginalOrder);
                dest = TaskbarLayout.Query(_home);
            }
            _dragOriginalOrder = null;
            _lastPreview = null;
            FlyTo(dest);
            return;
        }

        if (_phase != BubblePhase.Merge) HideBubble(); // a merge finishes on its own, following the widget
        // Dropped on a taskbar: that's now home. Not while displaced: reordering on the main taskbar while our
        // monitor is off mustn't forget that monitor.
        if (commit && !wasBubble && !_displaced) SetHome(_tb);
        else if (_dragOriginalOrder != null)
            WidgetOrder.Save(_dragOriginalOrder); // cancelled: the old order, and Relayout takes us home
        _dragOriginalOrder = null;
        _lastPreview = null;
        WidgetOrder.Broadcast();
        Relayout(); // glide into the final slot (switching taskbar/window class back if cancelled)
    }

    void SetHome(in TaskbarInfo tb)
    {
        WidgetHome? home = tb.IsPrimary || tb.Device == null ? null // null = main taskbar
            : new WidgetHome(tb.Device, TaskbarLayout.MonitorId(tb.Device));
        _displaced = false;
        _homeMissingSince = 0;
        if (home == _home) return;
        _home = home;
        WidgetPlacement.Set(_name, home);
        Log.Write($"Moved to {tb}");
    }

    /// <summary>
    /// Keeps the saved home current once we're on it: records the monitor id for placements made by older
    /// versions, and follows the monitor when Windows renames its display (DISPLAY2 → DISPLAY3).
    /// </summary>
    void RefreshHome(in TaskbarInfo tb)
    {
        if (_home is not { } h || tb.Device == null || !tb.Valid) return;
        var id = h.MonitorId ?? TaskbarLayout.MonitorId(tb.Device);
        if (tb.Device == h.Device && id == h.MonitorId) return;
        var updated = new WidgetHome(tb.Device, id);
        Log.Write($"Home monitor {h.Device} is now {updated.Device} ({updated.MonitorId ?? "no id"}).");
        _home = updated;
        WidgetPlacement.Set(_name, updated);
    }

    // ── Drag bubble ─────────────────────────────────────────────────────

    void EnsureBubbleWindow()
    {
        if (_bubbleHwnd != IntPtr.Zero && Native.IsWindow(_bubbleHwnd)) return;
        _bubbleHwnd = Win32Window.Create(BubbleClassPrefix + _name,
            Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST | Native.WS_EX_NOACTIVATE,
            IntPtr.Zero, BubbleProc);
    }

    /// <summary>Screen centre of the widget's hover box: where the bubble starts and ends its morph.</summary>
    (double X, double Y) BoxCenter() => (_x + _width / 2.0, _y + _overflow + _height / 2.0);

    void BeginPhase(BubblePhase phase, float duration)
    {
        _phase = phase;
        _phaseP = 0;
        _phaseDur = duration;
        _fromCx = _bubbleCx; _fromCy = _bubbleCy;
        _fromShape = _shape; _fromCard = _card; _fromAlpha = _alpha;
        StartAnim();
    }

    /// <summary>Advances the bubble morph by <paramref name="dt"/> seconds. Returns true while it's still running.</summary>
    bool StepBubble(float dt)
    {
        _phaseP = Math.Min(1, _phaseP + dt / _phaseDur);
        float p = _phaseP, move;
        double tx, ty;
        switch (_phase)
        {
            case BubblePhase.Lift: // box → bubble, chasing the cursor; the widget fades out underneath
                Native.GetCursorPos(out var c);
                (tx, ty) = (c.X, c.Y);
                move = EaseOut(p);
                _shape = Lerp(_fromShape, 1, move);
                _card = Lerp(_fromCard, 1, Ramp(p, 0, 0.35f));
                _alpha = Lerp(_fromAlpha, 0, Ramp(p, 0.1f, 0.5f));
                if (_visible && _alpha <= 0)
                {
                    // Fully covered by the bubble: hide, and the neighbours close the gap.
                    Native.ShowWindow(_hwnd, Native.SW_HIDE);
                    _visible = false;
                    WidgetOrder.Broadcast();
                }
                break;
            case BubblePhase.Merge: // bubble → box of the widget being dragged along the taskbar
                (tx, ty) = BoxCenter();
                move = EaseOut(p);
                _shape = Lerp(_fromShape, 0, move);
                _card = Lerp(_fromCard, 0, Ramp(p, 0.3f, 1));
                _alpha = Lerp(_fromAlpha, 1, Ramp(p, 0, 0.6f));
                break;
            default: // Fly: fall to the slot, flatten into the box near the end, then cross-fade to the widget
                (tx, ty) = BoxCenter();
                move = Ease(p);
                _shape = Lerp(_fromShape, 0, Ease(Ramp(p, 0.45f, 1)));
                _card = Lerp(_fromCard, 0, Ramp(p, 0.7f, 1));
                _alpha = Lerp(_fromAlpha, 1, Ramp(p, 0.55f, 0.9f));
                break;
        }
        _bubbleCx = _fromCx + (tx - _fromCx) * move;
        _bubbleCy = _fromCy + (ty - _fromCy) * move;
        PaintBubble();
        if (p < 1) return true;

        var done = _phase;
        _phase = BubblePhase.None;
        if (done == BubblePhase.Merge) HideBubble();
        else if (done == BubblePhase.Fly)
        {
            HideBubble();
            Paint();
            Relayout(); // settle: the neighbours may have moved while we flew
        }
        return false;
    }

    void MoveBubble(Native.POINT p)
    {
        _bubbleCx = p.X; _bubbleCy = p.Y;
        Native.SetWindowPos(_bubbleHwnd, IntPtr.Zero,
            (int)Math.Round(p.X - _bubbleSurface.Width / 2.0), (int)Math.Round(p.Y - _bubbleSurface.Height / 2.0), 0, 0,
            Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
    }

    /// <summary>
    /// Draws the bubble at its current morph: a rounded rect between the widget's hover box (shape 0) and the
    /// round bubble (shape 1), centred on (_bubbleCx, _bubbleCy).
    /// </summary>
    void PaintBubble()
    {
        if (_bubbleHwnd == IntPtr.Zero) return;
        var theme = Theme.Current;
        float s = _scale, t = Math.Clamp(_shape, 0, 1), card = Math.Clamp(_card, 0, 1);
        float r = BubbleRadius * s;
        float bw = Math.Max(2, _width - 2 * InsetX * s), bh = Math.Max(2, _height - 2 * InsetY * s);
        float w = Lerp(bw, 2 * r, t), h = Lerp(bh, 2 * r, t);
        float rad = Math.Min(Lerp(HoverRadius * s, r, t), Math.Min(w, h) / 2);
        float pad = 12 * s;
        // Sized for both ends of the morph, so the surface isn't reallocated every frame.
        int winW = (int)MathF.Ceiling(Math.Max(bw, 2 * r) + 2 * pad), winH = (int)MathF.Ceiling(Math.Max(bh, 2 * r) + 2 * pad);
        float cx = winW / 2f, cy = winH / 2f;
        var box = new RectF(cx - w / 2, cy - h / 2, cx + w / 2, cy + h / 2);

        _bubbleSurface.EnsureSize(winW, winH);
        _bubbleSurface.Begin(hitAlpha: false);
        float shadow = card * t; // the shadow grows as it lifts off
        if (shadow > 0.01f)
            for (int i = 5; i >= 1; i--)
            {
                float g = i * 1.6f * s;
                _bubbleSurface.FillRoundRect(new RectF(box.L - g, box.T - g + 2 * s, box.R + g, box.B + g + 2 * s), rad + g,
                    Color.Argb((byte)(10 * shadow), 0, 0, 0));
            }
        _bubbleSurface.FillRoundRect(box, rad, theme.TooltipBackground.WithOpacity(card));
        float hb = 0.5f * MathF.Max(1, MathF.Round(s));
        _bubbleSurface.StrokeRoundRect(new RectF(box.L + hb, box.T + hb, box.R - hb, box.B - hb), Math.Max(0, rad - hb),
            theme.TooltipBorder.WithOpacity(card), hb * 2);

        float iconOpacity = card * Ramp(t, 0.35f, 1);
        if (iconOpacity > 0.01f)
        {
            float iconSize = BubbleIcon * (0.75f + 0.25f * t);
            var g = new Graphics(s, theme) { Surface = _bubbleSurface };
            g.OriginX = MathF.Round(cx - iconSize * s / 2);
            g.OriginY = MathF.Round(cy - iconSize * s / 2);
            try { DrawBubbleIcon(g, iconSize, iconOpacity); }
            catch (Exception ex) { Log.Write($"Bubble icon failed: {ex.Message}"); }
        }
        _bubbleSurface.End();

        var pos = new Native.POINT { X = (int)Math.Round(_bubbleCx - winW / 2.0), Y = (int)Math.Round(_bubbleCy - winH / 2.0) };
        var sz = new Native.SIZE { cx = winW, cy = winH };
        var src = new Native.POINT();
        var blend = new Native.BLENDFUNCTION { SourceConstantAlpha = 255, AlphaFormat = 1 };
        Native.UpdateLayeredWindow(_bubbleHwnd, IntPtr.Zero, &pos, &sz, _bubbleSurface.Hdc, &src, 0, &blend, Native.ULW_ALPHA);
    }

    void DrawBubbleIcon(Graphics g, float size, float opacity)
    {
        if (_options.DrawIcon != null) { if (opacity > 0.5f) _options.DrawIcon(g, size); return; } // can't fade a custom icon

        var img = _options.Icon ?? _elements.FirstOrDefault(el => el.Image != null)?.Image;
        if (img != null)
        {
            var (w, h) = img.NaturalSize;
            float k = size / Math.Max(1, Math.Max(w, h));
            g.Image(img, (size - w * k) / 2, (size - h * k) / 2, w * k, h * k, opacity);
            return;
        }

        string letter = char.ToUpperInvariant(_name[0]).ToString();
        var style = new TextStyle(16, 600);
        var (tw, th) = g.MeasureText(letter, style);
        g.Text(letter, (size - tw) / 2, (size - th) / 2, style, g.Theme.Text.WithOpacity(opacity));
    }

    IntPtr BubbleProc(IntPtr hwnd, uint msg, IntPtr w, IntPtr l)
    {
        switch (msg)
        {
            case Native.WM_MOUSEMOVE:
                if (_dragging) DragMove();
                return 0;
            case Native.WM_LBUTTONUP:
                if (_dragging)
                {
                    // Released in the air: the bubble drops onto the taskbar of the monitor it's over.
                    _mouseDown = _mouseInside = false;
                    _pressIndex = _hoverIndex = -1;
                    EndDrag(commit: true);
                }
                Native.ReleaseCapture();
                return 0;
            case Native.WM_MOUSEACTIVATE: return Native.MA_NOACTIVATE;
            case Native.WM_CAPTURECHANGED:
                if (l != hwnd && l != _hwnd && _bubble) CancelDrag();
                return 0;
            case Native.WM_SETCURSOR:
                Native.SetCursor(Native.LoadCursorW(IntPtr.Zero, Native.IDC_SIZEALL));
                return 1;
            case Native.WM_DESTROY:
                if (hwnd == _bubbleHwnd) { _bubbleHwnd = IntPtr.Zero; _bubble = _bubbleShown = false; _phase = BubblePhase.None; _alpha = 1; }
                return 0;
        }
        return Native.DefWindowProcW(hwnd, msg, w, l);
    }

    // ── Window procedure ────────────────────────────────────────────────

    IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr w, IntPtr l)
    {
        // A window being created, or an old one replaced by SwitchWindow: not ours to handle.
        if (hwnd != _hwnd) return Native.DefWindowProcW(hwnd, msg, w, l);

        if (msg == WidgetOrder.RepositionMessage || (msg == _taskbarCreatedMsg && _taskbarCreatedMsg != 0))
        {
            RequestRelayout();
            return 0;
        }

        switch (msg)
        {
            case WM_INVALIDATE:
            {
                _invalidatePending = 0;
                int oldWidth = _width;
                Rebuild();
                if (_width != oldWidth && _placed && !_dragging)
                {
                    _x += oldWidth - _width;   // grow/shrink to the left, keeping the right edge put
                    _targetX += oldWidth - _width;
                }
                Paint();
                if (_width != oldWidth) { Relayout(); WidgetOrder.Broadcast(); }
                if (_tooltip.IsVisible) ShowTooltip();
                return 0;
            }
            case WM_RELAYOUT: Relayout(); return 0;
            case WM_INVOKE: DrainInvokeQueue(); return 0;

            case Native.WM_TIMER:
            {
                int id = (int)w;
                if (id == TimerAnim) AnimTick();
                else if (id == TimerSafety) Relayout(); // self-heal anything a missed event left behind
                else if (id == TimerTooltip) { Native.KillTimer(hwnd, TimerTooltip); ShowTooltip(); }
                else if (id == TimerDragKeys)
                {
                    if (!_dragging) Native.KillTimer(hwnd, TimerDragKeys);
                    else if (Native.GetAsyncKeyState(Native.VK_ESCAPE) < 0) CancelDrag();
                }
                else if (_timers.TryGetValue(id, out var t))
                {
                    if (t.Once) ClearTimer(id);
                    try { t.Callback(); } catch (Exception ex) { Log.Write($"Timer callback failed: {ex}"); }
                }
                return 0;
            }

            case Native.WM_MOUSEMOVE: OnMouseMove(Native.LoWord(l)); return 0;
            case Native.WM_MOUSELEAVE: OnMouseLeave(); return 0;
            case Native.WM_LBUTTONDOWN: OnLeftDown(Native.LoWord(l)); return 0;
            case Native.WM_LBUTTONUP: OnLeftUp(Native.LoWord(l), Native.HiWord(l)); return 0;
            case Native.WM_RBUTTONUP: OnRightUp(Native.LoWord(l)); return 0;
            case Native.WM_RBUTTONDOWN: return 0;
            case Native.WM_MOUSEACTIVATE: return Native.MA_NOACTIVATE;
            case Native.WM_CAPTURECHANGED:
                if (l != hwnd && (l != _bubbleHwnd || _bubbleHwnd == IntPtr.Zero))
                {
                    if (_dragging) EndDrag(commit: false);
                    if (_mouseDown) { _mouseDown = false; _pressIndex = -1; StartAnim(); }
                    if (_mouseInside) ArmLeaveTracking();
                }
                return 0;
            case Native.WM_SETCURSOR:
                Native.SetCursor(Native.LoadCursorW(IntPtr.Zero, _dragging ? Native.IDC_SIZEWE : Native.IDC_ARROW));
                return 1;

            case Native.WM_SETTINGCHANGE:
            {
                var area = l != IntPtr.Zero ? new string((char*)l) : null;
                if (area == "ImmersiveColorSet")
                {
                    Theme.Refresh();
                    try { Native.FlushMenuThemes(); } catch { }
                    Rebuild();
                    Paint();
                }
                RequestRelayout();
                return 0;
            }
            case Native.WM_DISPLAYCHANGE: RequestRelayout(); return 0;
            case Native.WM_DPICHANGED: RequestRelayout(); return 0; // DPI follows the taskbar, not the suggested rect
            case Native.WM_POWERBROADCAST:
                if ((int)w == Native.PBT_APMRESUMEAUTOMATIC)
                {
                    RequestRelayout();
                    try { Resumed?.Invoke(); } catch (Exception ex) { Log.Write($"Resumed handler failed: {ex}"); }
                }
                return 1;

            case Native.WM_DESTROY:
                if (hwnd == _hwnd)
                {
                    _hwnd = IntPtr.Zero;
                    _visible = false;
                    if (!_closing) PostThreadMessageW(_uiThreadId, WM_THREAD_RECREATE, 0, 0);
                }
                return 0;
        }
        return Native.DefWindowProcW(hwnd, msg, w, l);
    }
}
