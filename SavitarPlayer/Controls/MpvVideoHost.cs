using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;
using System.Windows.Threading;
using SavitarPlayer.Interop;
using SavitarPlayer.Services;

namespace SavitarPlayer.Controls;

public sealed class FilesDroppedEventArgs(IReadOnlyList<string> files) : EventArgs
{
    public IReadOnlyList<string> Files { get; } = files;
}

public sealed class VideoMouseWheelEventArgs(int delta) : EventArgs
{
    public int Delta { get; } = delta;
}

/// <summary>
/// A Win32 child window that hosts mpv's video output. WPF's HwndHost gives us
/// a stable HWND for --wid, and we keep mpv's own child window sized to match.
/// </summary>
public sealed class MpvVideoHost : HwndHost
{
    private const string WindowClassName = "SavitarPlayerVideoHost";
    private const uint HostSubclassId = 1;

    private static bool _classRegistered;
    private static IntPtr _backgroundBrush;

    private readonly NativeMethods.SubclassProc _subclassProc;
    private readonly NativeMethods.EnumChildProc _enumChildProc;
    private DispatcherTimer? _attachTimer;
    private int _attachAttempts;
    private GCHandle _selfHandle;
    private IntPtr _hostHwnd;
    private IntPtr _mpvHwnd;

    public event EventHandler? HostReady;
    public event EventHandler? MpvChildReady;
    public event EventHandler? LeftClick;
    public event EventHandler? DoubleClick;
    public event EventHandler? RightClick;
    public event EventHandler<VideoMouseWheelEventArgs>? VideoMouseWheel;
    public event EventHandler<FilesDroppedEventArgs>? FilesDropped;

    public IntPtr HostHandle => _hostHwnd;
    public IntPtr MpvHandle => _mpvHwnd;

    public MpvVideoHost()
    {
        _subclassProc = SubclassProcImpl;
        _enumChildProc = EnumChildProcImpl;
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        EnsureWindowClass();
        _selfHandle = GCHandle.Alloc(this);

        _hostHwnd = NativeMethods.CreateWindowEx(
            0,
            WindowClassName,
            string.Empty,
            NativeMethods.WS_CHILD | NativeMethods.WS_VISIBLE | NativeMethods.WS_CLIPCHILDREN | NativeMethods.WS_CLIPSIBLINGS,
            0, 0, 100, 100,
            hwndParent.Handle,
            IntPtr.Zero,
            NativeMethods.GetModuleHandle(null),
            IntPtr.Zero);

        if (_hostHwnd == IntPtr.Zero)
            throw new InvalidOperationException("Could not create the video host window.");

        NativeMethods.SetWindowSubclass(_hostHwnd, _subclassProc, (UIntPtr)HostSubclassId, GCHandle.ToIntPtr(_selfHandle));
        NativeMethods.DragAcceptFiles(_hostHwnd, true);
        HostReady?.Invoke(this, EventArgs.Empty);
        return new HandleRef(this, _hostHwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        StopAttachTimer();
        DetachMpvChild();

        if (_hostHwnd != IntPtr.Zero)
        {
            NativeMethods.RemoveWindowSubclass(_hostHwnd, _subclassProc, (UIntPtr)HostSubclassId);
            NativeMethods.DestroyWindow(_hostHwnd);
            _hostHwnd = IntPtr.Zero;
        }

        if (_selfHandle.IsAllocated)
            _selfHandle.Free();
    }

    protected override void OnWindowPositionChanged(System.Windows.Rect rcBoundingBox)
    {
        base.OnWindowPositionChanged(rcBoundingBox);
        ResizeMpvChild();
    }

    /// <summary>Call after mpv starts so we can find and subclass its freshly created child window.</summary>
    public void AttachMpvChild()
    {
        _attachAttempts = 0;
        EnsureMpvChild();
        if (_mpvHwnd != IntPtr.Zero)
            return;

        // Render priority, not Background: the first frame waits on this, and a
        // background timer only runs once the dispatcher is otherwise idle.
        _attachTimer ??= new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(60)
        };
        _attachTimer.Tick -= AttachTimer_Tick;
        _attachTimer.Tick += AttachTimer_Tick;
        _attachTimer.Start();
    }

    private void AttachTimer_Tick(object? sender, EventArgs e)
    {
        _attachAttempts++;
        EnsureMpvChild();
        if (_mpvHwnd != IntPtr.Zero || _attachAttempts > 160)
            StopAttachTimer();
    }

    private void StopAttachTimer()
    {
        if (_attachTimer is null)
            return;
        _attachTimer.Stop();
        _attachTimer.Tick -= AttachTimer_Tick;
    }

    public void DetachMpvChild()
    {
        StopAttachTimer();

        // The mpv window belongs to another process. Windows does not support
        // subclassing windows across processes, so we only drop our reference.
        _mpvHwnd = IntPtr.Zero;
    }

    /// <summary>
    /// How much of a window transition went into mpv's own window: every layout
    /// pass ends in <see cref="ResizeMpvChild"/>, which blocks across processes
    /// until mpv has processed the resize, so a push that feels slow is only
    /// attributable when this is counted next to the layout it runs inside
    /// (2026-11-27).
    /// </summary>
    public int ResizeCalls { get; private set; }

    public double ResizeTotalMs { get; private set; }

    public double ResizeWorstMs { get; private set; }

    public void ResetResizeTrace()
    {
        ResizeCalls = 0;
        ResizeTotalMs = 0;
        ResizeWorstMs = 0;
    }

    public void ResizeMpvChild()
    {
        if (_hostHwnd == IntPtr.Zero)
            return;
        // A live border drag is Windows' own sizing loop, and it runs on this
        // window's thread: a cross-process SetWindowPos into mpv on every
        // intermediate size makes the loop wait for mpv, so the frame follows
        // the pointer in jumps and the content redraws late. The child keeps the
        // size it had until the drag ends (0.60.81). Moving it instead of
        // resizing it is no cheaper - the price is the cross-process send, which
        // waits on mpv's thread either way, and a move-only drag measured as slow
        // as the resize-per-step one did (2026-11-29), so nothing is sent here at
        // all until the button is released.
        if (_windowGesture)
            return;
        if (_resizeHold)
            return;
        if (_mpvHwnd == IntPtr.Zero)
            EnsureMpvChild();

        if (_mpvHwnd == IntPtr.Zero)
            return;

        if (!NativeMethods.GetClientRect(_hostHwnd, out var rect))
            return;

        // A player that has stopped answering must not be asked to move a window.
        // SetWindowPos into a hung process holds the window manager's lock, which
        // this process's own painting needs, so the freeze is not avoided by
        // moving the call off the UI thread - the whole window stops drawing
        // (measured 121 900 ms with mpv suspended, 0.60.80). The size is left for
        // the next layout pass once mpv answers again; the child keeps its old
        // size meanwhile, and its picture is frozen anyway.
        if (CanResizeChild is { } canResize && !canResize())
        {
            if (!_resizeHeld)
            {
                _resizeHeld = true;
                AppLog.Write("mpv child resize: held, mpv is not answering");
            }

            return;
        }

        _resizeHeld = false;

        // SWP_SHOWWINDOW would undo a hold, and a resize happens right after the
        // attach - exactly when the hold is in place.
        var flags = NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE;
        if (!_childHidden)
            flags |= NativeMethods.SWP_SHOWWINDOW;

        const int left = 0;
        const int top = 0;
        var width = Math.Max(1, rect.Width);
        var height = Math.Max(1, rect.Height);

        // Never from the UI thread. mpv's child belongs to another process, so
        // SetWindowPos sends into mpv's thread and waits for it to answer - and a
        // playloop inside the torch pack, or any hung mpv, never does. That send
        // is what took the window down with it: `mpv child resize: 97406.7 ms`
        // with mpv suspended and 47 098 ms again with SWP_ASYNCWINDOWPOS set, and
        // the tester's 6 096 ms in the 2026-11-27 wedge. The request is handed to
        // one worker instead, which coalesces to the newest size: a blocked send
        // costs that worker, never the message pump (0.60.80).
        var target = (left, top, width, height, flags);
        lock (_resizeGate)
        {
            // Already where it should be: the second call in a row is what a
            // retry after an unresponsive player looks like.
            if (_resizePending is null && _resizeInFlight == false &&
                _lastSent is { } sent && sent == target)
            {
                return;
            }

            _resizePending = target;
            if (_resizeInFlight)
                return;
            _resizeInFlight = true;
            _resizeSettled = NewSettledSource();
        }

        _ = Task.Run(ResizeWorker);
    }

    /// <summary>
    /// Asked before the child is moved: false when mpv is not answering, so the
    /// player never sends a window call into a hung process (0.60.80).
    /// </summary>
    public Func<bool>? CanResizeChild { get; set; }

    private readonly object _resizeGate = new();
    private bool _resizeInFlight;
    private (int Left, int Top, int Width, int Height, uint Flags)? _resizePending;
    private (int Left, int Top, int Width, int Height, uint Flags)? _lastSent;
    private bool _resizeHeld;
    private TaskCompletionSource _resizeSettled = NewSettledSource();

    private static TaskCompletionSource NewSettledSource()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Completes once the size queued by the last <see cref="ResizeMpvChild"/> has
    /// been applied by mpv. A transition that hides the child, resizes it and then
    /// shows it again waits on this so the picture is never shown at the old size,
    /// which is what the resize hold exists for (0.60.80).
    /// </summary>
    public Task WhenResizedAsync()
    {
        lock (_resizeGate)
            return _resizeSettled.Task;
    }

    /// <summary>
    /// Applies the newest pending child size, one send at a time. A send that
    /// never returns leaves the newest size waiting instead of starting a second
    /// blocked send, so the cost of a hung mpv is one thread - and the resize
    /// that was asked for lands as soon as it answers.
    /// </summary>
    private void ResizeWorker()
    {
        while (true)
        {
            (int Left, int Top, int Width, int Height, uint Flags)? job;
            lock (_resizeGate)
            {
                job = _resizePending;
                _resizePending = null;
                if (job is null)
                {
                    _resizeInFlight = false;
                    _resizeSettled.TrySetResult();
                    return;
                }
            }

            var clock = Stopwatch.StartNew();
            NativeMethods.SetWindowPos(
                _mpvHwnd,
                IntPtr.Zero,
                job.Value.Left, job.Value.Top,
                job.Value.Width,
                job.Value.Height,
                job.Value.Flags);

            // Still the measurement it always was - how long mpv took to apply a
            // resize - but now paid by this thread instead of the UI thread.
            // Logged only when it is slow enough to be felt.
            var elapsed = clock.Elapsed.TotalMilliseconds;
            lock (_resizeGate)
            {
                _lastSent = job;
                ResizeCalls++;
                ResizeTotalMs += elapsed;
                if (elapsed > ResizeWorstMs)
                    ResizeWorstMs = elapsed;
            }

            if (elapsed >= 2)
                AppLog.Write($"mpv child resize: {elapsed:F1} ms");
        }
    }

    private void EnsureMpvChild()
    {
        if (_hostHwnd == IntPtr.Zero || _mpvHwnd != IntPtr.Zero)
            return;

        _foundChild = IntPtr.Zero;
        NativeMethods.EnumChildWindows(_hostHwnd, _enumChildProc, IntPtr.Zero);

        if (_foundChild == IntPtr.Zero)
            return;

        _mpvHwnd = _foundChild;
        ResizeMpvChild();
        MpvChildReady?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// True while the user is dragging a window border. Windows' sizing loop
    /// sends WM_ENTERSIZEMOVE before it starts and WM_EXITSIZEMOVE after the
    /// button is released, and every intermediate size in between would
    /// otherwise be handed to mpv - one blocking cross-process call per pointer
    /// step. The last frame stays where it is (clipped or letterboxed by the
    /// host) and one resize lands when the drag ends; the drag itself is then
    /// pure WPF.
    /// </summary>
    private bool _windowGesture;

    private int _edgeStrip;

    /// <summary>
    /// Width in device pixels of the window's resize border, as the strip the
    /// host answers for. Nothing is taken from the picture: mpv's child is
    /// created disabled (measured `style=0x58000000`, 2026-11-29), so it never
    /// receives the mouse and every press over the film already arrives here.
    /// The window's own hit test does not see it - the host is a child window -
    /// so this is where the border is recognised instead.
    /// </summary>
    public int EdgeStrip
    {
        get => _edgeStrip;
        set => _edgeStrip = value;
    }

    /// <summary>
    /// Whether the host's own edge is the window's edge. With the sidebar open
    /// the picture starts at the flyout's column, and a press on that seam must
    /// not resize the window.
    /// </summary>
    private bool TouchesWindowEdge(bool left)
    {
        var root = NativeMethods.GetAncestor(_hostHwnd, NativeMethods.GA_ROOT);
        if (root == IntPtr.Zero)
            return false;
        if (!NativeMethods.GetWindowRect(_hostHwnd, out var host))
            return false;
        if (!NativeMethods.GetClientRect(root, out var client))
            return false;

        var origin = new NativeMethods.POINT();
        if (!NativeMethods.ClientToScreen(root, ref origin))
            return false;

        return left
            ? host.Left <= origin.X + 1
            : host.Right >= origin.X + client.Width - 1;
    }

    /// <summary>Which window edge a host client x belongs to, or 0 for the picture.</summary>
    private int SideAt(int x)
    {
        if (_edgeStrip <= 0 || _hostHwnd == IntPtr.Zero)
            return 0;
        if (x < _edgeStrip && TouchesWindowEdge(left: true))
            return NativeMethods.HTLEFT;
        if (!NativeMethods.GetClientRect(_hostHwnd, out var rect))
            return 0;
        return x >= rect.Width - _edgeStrip && TouchesWindowEdge(left: false)
            ? NativeMethods.HTRIGHT
            : 0;
    }

    /// <summary>Which edge the pointer is on right now, or 0 for the picture.</summary>
    private int SideUnderCursor()
    {
        if (_edgeStrip <= 0 || _hostHwnd == IntPtr.Zero)
            return 0;
        if (!NativeMethods.GetCursorPos(out var point))
            return 0;
        if (!NativeMethods.ScreenToClient(_hostHwnd, ref point))
            return 0;
        return SideAt(point.X);
    }

    private static IntPtr _sizeWeCursor;
    private static IntPtr _arrowCursor;

    /// <summary>
    /// <c>SetCursor</c> takes a cursor *handle*: `IDC_SIZEWE` (32644) is a resource
    /// id, and passing it through unchanged is what made every earlier attempt
    /// leave the arrow in place while the strip still dragged fine - the call
    /// fails and nothing says so. The system cursors are loaded once here and
    /// kept for the life of the process (2026-11-29).
    /// </summary>
    private static IntPtr SizeWeCursor() => _sizeWeCursor != IntPtr.Zero
        ? _sizeWeCursor
        : _sizeWeCursor = NativeMethods.LoadCursor(IntPtr.Zero, NativeMethods.IDC_SIZEWE);

    private static IntPtr ArrowCursor() => _arrowCursor != IntPtr.Zero
        ? _arrowCursor
        : _arrowCursor = NativeMethods.LoadCursor(IntPtr.Zero, NativeMethods.IDC_ARROW);

    /// <summary>
    /// One cursor for the strip, set on both layers that can answer a move: the
    /// element's <c>Cursor</c> for WPF's own plumbing, and <c>SetCursor</c> with a
    /// real handle for the window system right now. A transition is logged so a
    /// report can say whether the strip was entered at all.
    /// </summary>
    private void ApplyHostCursor(int side)
    {
        // The idle rule owns the pointer while it is hidden; do not bring it back.
        if (ReferenceEquals(Cursor, System.Windows.Input.Cursors.None))
            return;

        var wanted = side != 0
            ? System.Windows.Input.Cursors.SizeWE
            : System.Windows.Input.Cursors.Arrow;
        if (!ReferenceEquals(Cursor, wanted))
            Cursor = wanted;

        var handle = side != 0 ? SizeWeCursor() : ArrowCursor();
        if (handle != IntPtr.Zero)
            NativeMethods.SetCursor(handle);

        if (side == _cursorSide)
            return;

        _cursorSide = side;
        AppLog.Write(side != 0
            ? $"cursor: resize strip {(side == NativeMethods.HTLEFT ? "left" : "right")} ({_edgeStrip} px)"
            : "cursor: picture");
    }

    private int _cursorSide;

    /// <summary>
    /// Hands a press on the strip to the window's own sizing loop, the message a
    /// native border sends. Without it the press would be swallowed by the host
    /// and nothing would move.
    /// </summary>
    private void StartWindowResize(int side)
    {
        var root = NativeMethods.GetAncestor(_hostHwnd, NativeMethods.GA_ROOT);
        if (root == IntPtr.Zero || !NativeMethods.GetCursorPos(out var point))
            return;

        NativeMethods.ReleaseCapture();
        var lparam = (IntPtr)((point.Y << 16) | (point.X & 0xFFFF));
        NativeMethods.SendMessage(root, NativeMethods.WM_NCLBUTTONDOWN, (IntPtr)side, lparam);
    }

    /// <summary>Called from WM_ENTERSIZEMOVE.</summary>
    public void BeginWindowGesture()
    {
        if (_windowGesture)
            return;
        _windowGesture = true;
        AppLog.Write("window gesture: live resize started, mpv child held");
    }

    /// <summary>Called from WM_EXITSIZEMOVE: one resize for the settled size.</summary>
    public void EndWindowGesture()
    {
        if (!_windowGesture)
            return;
        _windowGesture = false;
        AppLog.Write("window gesture: live resize ended, mpv child released");
        ResizeMpvChild();
    }

    private bool _resizeHold;

    /// <summary>
    /// True while a window transition owns the child size. mpv must be resized
    /// once, after the new layout has settled: resizing it on every intermediate
    /// host size makes it scale the last frame again and again, which reads as
    /// the picture stretching and shrinking during a fullscreen toggle.
    /// </summary>
    public void BeginResizeHold()
    {
        _resizeHold = true;
    }

    public void EndResizeHold()
    {
        _resizeHold = false;
        ResizeMpvChild();
    }

    private bool _childHidden;

    /// <summary>Hides or shows mpv's child window. A hidden child cannot show a
    /// stretched last frame while the parent is being resized; WPF's own
    /// visibility cannot be used because HwndHost destroys the HWND for it.
    ///
    /// The child draws over the WPF visual tree whatever the z-order, so this is
    /// also what lets the restart poster be seen while a new mpv warms up.
    /// </summary>
    public void SetChildVisible(bool visible)
    {
        _childHidden = !visible;
        // Logged because the window's visibility is what decides whether the
        // held frame or a black child is on screen during a restart, and that
        // cannot be read back from a screenshot of either (0.60.38).
        AppLog.Write($"video host: child {(visible ? "shown" : "hidden")}" +
                     (_mpvHwnd == IntPtr.Zero ? " (no window yet)" : string.Empty));
        if (_mpvHwnd == IntPtr.Zero)
            return;

        NativeMethods.ShowWindow(_mpvHwnd, visible ? NativeMethods.SW_SHOW : NativeMethods.SW_HIDE);
    }

    /// <summary>
    /// A hold that outlives the attach: the HWND usually appears a frame or two
    /// after <see cref="AttachMpvChild"/>, and the attach resizes it, so a plain
    /// hide at that moment either misses the window or is undone by the resize.
    /// </summary>
    public void HoldChildHidden() => SetChildVisible(false);

    private IntPtr _foundChild;

    private bool EnumChildProcImpl(IntPtr hwnd, IntPtr lParam)
    {
        var sb = new StringBuilder(256);
        NativeMethods.GetClassName(hwnd, sb, sb.Capacity);
        var className = sb.ToString();

        if (className.Contains("mpv", StringComparison.OrdinalIgnoreCase))
        {
            _foundChild = hwnd;
            return false;
        }

        if (NativeMethods.IsWindowVisible(hwnd) && _foundChild == IntPtr.Zero)
            _foundChild = hwnd;

        return true;
    }

    private IntPtr SubclassProcImpl(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, IntPtr dwRefData)
    {
        switch (msg)
        {
            case NativeMethods.WM_DROPFILES:
            {
                var files = new List<string>();
                var drop = wParam;
                var count = NativeMethods.DragQueryFile(drop, uint.MaxValue, null, 0);
                for (uint i = 0; i < count; i++)
                {
                    var length = NativeMethods.DragQueryFile(drop, i, null, 0);
                    var builder = new StringBuilder((int)length + 1);
                    NativeMethods.DragQueryFile(drop, i, builder, (uint)builder.Capacity);
                    if (builder.Length > 0)
                        files.Add(builder.ToString());
                }
                NativeMethods.DragFinish(drop);
                if (files.Count > 0)
                    FilesDropped?.Invoke(this, new FilesDroppedEventArgs(files));
                return IntPtr.Zero;
            }

            case NativeMethods.WM_SETCURSOR:
            {
                // The border strip reads as a resize edge, not as the picture.
                var side = SideUnderCursor();
                ApplyHostCursor(side);
                if (side != 0)
                    return (IntPtr)1;
                break;
            }

            case NativeMethods.WM_MOUSEMOVE:
                // The real lever: a move over the picture is the message that
                // carries the pointer's position, and WPF re-applies this
                // element's Cursor right after it is forwarded (see ApplyHostCursor).
                ApplyHostCursor(SideAt(unchecked((short)(long)lParam)));
                break;

            case NativeMethods.WM_LBUTTONDOWN:
            {
                var side = SideAt(unchecked((short)(long)lParam));
                if (side != 0)
                {
                    StartWindowResize(side);
                    return IntPtr.Zero;
                }

                LeftClick?.Invoke(this, EventArgs.Empty);
                return IntPtr.Zero;
            }

            case NativeMethods.WM_LBUTTONDBLCLK:
            {
                // The strip is a resize edge and nothing else: a second click
                // there must not reach the picture's double-click (fullscreen).
                var side = SideAt(unchecked((short)(long)lParam));
                if (side != 0)
                {
                    StartWindowResize(side);
                    return IntPtr.Zero;
                }

                DoubleClick?.Invoke(this, EventArgs.Empty);
                return IntPtr.Zero;
            }

            case NativeMethods.WM_RBUTTONUP:
                RightClick?.Invoke(this, EventArgs.Empty);
                return IntPtr.Zero;

            case NativeMethods.WM_MOUSEWHEEL:
            {
                var delta = unchecked((short)((long)wParam >> 16));
                VideoMouseWheel?.Invoke(this, new VideoMouseWheelEventArgs(delta));
                return IntPtr.Zero;
            }

            case NativeMethods.WM_SIZE:
                ResizeMpvChild();
                break;
        }

        return NativeMethods.DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    private static void EnsureWindowClass()
    {
        if (_classRegistered)
            return;

        _backgroundBrush = NativeMethods.CreateSolidBrush(0x00000000);
        var wc = new NativeMethods.WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEX>(),
            style = NativeMethods.CS_HREDRAW | NativeMethods.CS_VREDRAW | NativeMethods.CS_DBLCLKS,
            lpfnWndProc = NativeMethods.DefWindowProc,
            hInstance = NativeMethods.GetModuleHandle(null),
            hCursor = NativeMethods.LoadCursor(IntPtr.Zero, NativeMethods.IDC_ARROW),
            hbrBackground = _backgroundBrush,
            lpszClassName = WindowClassName
        };

        NativeMethods.RegisterClassEx(ref wc);
        _classRegistered = true;
    }
}
