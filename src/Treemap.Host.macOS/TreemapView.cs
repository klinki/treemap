using AppKit;
using CoreFoundation;
using CoreGraphics;
using Foundation;
using SkiaSharp;
using Treemap.Skia;

namespace Treemap.Host.MacOS;

/// <summary>
/// A self-contained AppKit treemap view: forwards mouse, wheel, pinch and key
/// input to a <see cref="TreemapController"/>, lets <see cref="TreemapRenderer"/>
/// rasterise a frame into an off-screen Skia bitmap that shares its pixels with
/// a CoreGraphics bitmap context, and draws that image once per display pass.
/// </summary>
/// <remarks>
/// <para>
/// The host owns no layout or drawing policy of its own. Everything the libraries already
/// decide - squarified geometry, colours, label fitting, hit testing, animation timing - is
/// driven purely by the overrides below.
/// </para>
///
/// <para>
/// The view is flipped (<see cref="IsFlipped"/>), so view coordinates use a top-left
/// origin exactly like the controller's screen space: the controller converts screen to
/// content space through the camera before hit testing, and the same camera transform is
/// applied to the Skia canvas (see <see cref="ApplyCamera"/>), plus the Retina backing
/// scale. No translation is needed in either direction.
/// </para>
///
/// <para>
/// The bridge is zero-copy: the <see cref="SKBitmap"/> owns the pixels and the
/// <see cref="CGBitmapContext"/> is created directly over them, so Skia rasterises
/// straight into the image source with no intermediate copy. This is a software
/// Skia-to-CoreGraphics path; no Metal acceleration is claimed or used.
/// </para>
///
/// <para>
/// The view also subscribes to <see cref="SnapshotPublisher.Published"/>, so a producer only
/// has to call <c>Publish</c> from any background thread to drive the UI. Notifications are
/// coalesced into a single main-queue hop that always consumes the newest snapshot, and the
/// ~60 Hz timer runs only while a transition is in flight.
/// </para>
/// </remarks>
public sealed class TreemapView : NSView
{
    /// <summary>Backdrop behind the treemap, so untouched pixels match the window chrome.</summary>
    private static readonly SKColor Background = new(0x1E, 0x1E, 0x1E);

    /// <summary>Pixels a drag may travel before it stops counting as a click.</summary>
    private const float ClickSlop = 3f;

    /// <summary>Logical label sizes; multiplied by the backing scale for device pixels.</summary>
    private const float LogicalBaseFontSize = 12f;

    private const float LogicalMinFontSize = 6f;

    private readonly TreemapController _controller;
    private readonly TreemapRenderer _renderer;
    private readonly RenderState _renderState;
    private readonly SnapshotPublisher _publisher;

    private NSTimer? _timer;
    private NSTimer? _resizeTimer;
    private NSTimer? _clickTimer;
    private NSTrackingArea? _trackingArea;

    private int _tooltipNodeId = -2;
    private long _tooltipVersion = -1;
    private TreemapSnapshot? _tooltipSnapshot;
    private string? _tooltipFilter;

    private SKBitmap? _bitmap;
    private CGBitmapContext? _bridge;
    private CGColorSpace? _colorSpace;
    private int _bufferPixelsWide;
    private int _bufferPixelsHigh;

    private int _publishPending;
    private int _updateScheduled;

    // Deferred single-click expansion: MouseDown latches the hit id, MouseUp on a
    // clean release starts the double-click interval, and the timer fires the
    // expansion by id. A double-click navigates to the latched folder instead.
    // A blank press latches id -1, so releasing it clears the prior expansion.
    private bool _hasPendingClick;
    private int _pendingClickId = -1;
    private string? _pendingSource;
    private string? _pendingFilter;
    private int _pendingFocusRoot;

    // Read from the publishing thread as well as the main thread.
    private volatile bool _disposed;
    private bool _initialized;
    private bool _dragging;
    private bool _movedWhileDown;
    private CGPoint _dragOrigin;
    private CGPoint _lastMouse;

    public TreemapView(
        TreemapController controller,
        SnapshotPublisher publisher,
        Func<int, string>? nameResolver = null)
        : base(CGRect.Empty)
    {
        ArgumentNullException.ThrowIfNull(controller);
        ArgumentNullException.ThrowIfNull(publisher);

        _controller = controller;
        _publisher = publisher;

        _renderer = new TreemapRenderer(TreemapPalette.Default)
        {
            NameResolver = nameResolver,
        };

        _renderState = new RenderState
        {
            HighlightShadow = true,
            ShowLabels = true,
            MinFontSize = LogicalMinFontSize,
            BaseFontSize = LogicalBaseFontSize,
            FontFamily = ResolveFontFamily(),
        };

        // One accessible element for the whole map: individual cells are painted,
        // not native controls, so they are not individually exposed.
        AccessibilityLabel = "Treemap";
        AccessibilityHelp = "Treemap visualization. Arrow keys move through history, Up goes to the parent, Home goes to the root. Double-click a folder to drill in.";

        // Both subscriptions below can fire from the very next line on, so the timer
        // methods must tolerate callbacks before the initial layout exists.
        _controller.Changed += OnControllerChanged;
        _publisher.Published += OnPublished;

        SyncViewport();
        _controller.Relayout(animate: false);
        _initialized = true;
        SyncTimer();
    }

    /// <summary>Top-left origin, matching the controller's screen space.</summary>
    public override bool IsFlipped => true;

    public override bool AcceptsFirstResponder() => true;

    // ---- sizing ----

    public override void SetFrameSize(CGSize newSize)
    {
        base.SetFrameSize(newSize);

        // The property assignments in the constructor raise this, and the
        // constructor does the initial sizing itself once everything exists.
        if (!_initialized)
        {
            return;
        }

        // A resize refits the camera immediately; the content relayout for the
        // settled aspect ratio follows once the burst stops (see the one-shot
        // timer), so every pixel does not rebuild the tree or restart a running
        // transition.
        SyncViewport();
        RestartResizeTimer();
    }

    /// <summary>
    /// Restarts the one-shot aspect-ratio relayout. Only the last tick after the
    /// burst rebuilds the tree; every intermediate size just refits the camera.
    /// </summary>
    private void RestartResizeTimer()
    {
        if (_disposed)
        {
            return;
        }

        StopTimer(ref _resizeTimer);
        _resizeTimer = NSTimer.CreateScheduledTimer(
            TimeSpan.FromMilliseconds(100), _ => OnResizeTimerTick());
    }

    private void OnResizeTimerTick()
    {
        StopTimer(ref _resizeTimer);

        if (_disposed || Window is null)
        {
            return;
        }

        // A resize moves every cell on screen, so a latched click location no
        // longer means what it did on MouseDown.
        CancelPendingClick();

        // The camera already refit on every SetFrameSize; this catches the layout up
        // to the settled aspect ratio without animating.
        _controller.Relayout(animate: false);
    }

    /// <summary>
    /// Keeps the controller viewport in step with the view size. The camera refits
    /// whenever the size changes, so the treemap keeps filling the window without
    /// the caller having to ask for a relayout. The pixel buffer itself is sized
    /// lazily in <see cref="DrawRect"/>, where the backing scale is known.
    /// </summary>
    private void SyncViewport()
    {
        _controller.SetViewport(new RectF(0, 0, (float)Bounds.Width, (float)Bounds.Height));
        NeedsDisplay = true;
    }

    /// <summary>System font when Skia can resolve it, else a suitable bundled fallback.</summary>
    private static string ResolveFontFamily()
    {
        try
        {
            using SKTypeface? probe = SKTypeface.FromFamilyName(".AppleSystemUIFont");
            if (probe is not null)
            {
                return ".AppleSystemUIFont";
            }
        }
        catch (Exception)
        {
            // Fall through to the bundled fallback below.
        }

        return "Helvetica Neue";
    }

    /// <summary>
    /// Scales logical point sizes to device pixels. The renderer resets the canvas
    /// matrix for text, so an unscaled 12pt base would paint 6pt glyphs at 2x.
    /// </summary>
    private void UpdateFontSizes(float backingScale)
    {
        _renderState.BaseFontSize = LogicalBaseFontSize * backingScale;
        _renderState.MinFontSize = LogicalMinFontSize * backingScale;
    }

    private void EnsureBridge(int pixelsWide, int pixelsHigh)
    {
        if (_bitmap is not null && _bridge is not null
            && pixelsWide == _bufferPixelsWide && pixelsHigh == _bufferPixelsHigh)
        {
            return;
        }

        _colorSpace ??= CGColorSpace.CreateDeviceRGB();

        SKImageInfo info = new(pixelsWide, pixelsHigh, SKColorType.Bgra8888, SKAlphaType.Premul);
        SKBitmap bitmap = new(info);

        // Bgra8888 on both sides keeps the Skia pixels byte-identical to the CoreGraphics
        // bitmap, so the handoff is a straight blit with no swizzle and no channel reordering.
        CGBitmapContext bridge = new(
            bitmap.GetPixels(),
            pixelsWide,
            pixelsHigh,
            8,
            pixelsWide * 4,
            _colorSpace,
            CGBitmapFlags.ByteOrder32Little | CGBitmapFlags.PremultipliedFirst);

        SKBitmap? previousBitmap = _bitmap;
        CGBitmapContext? previousBridge = _bridge;

        _bitmap = bitmap;
        _bridge = bridge;
        _bufferPixelsWide = pixelsWide;
        _bufferPixelsHigh = pixelsHigh;

        // The bridge borrows the bitmap's pixels, so it has to die first.
        previousBridge?.Dispose();
        previousBitmap?.Dispose();
    }

    // ---- painting ----

    public override void DrawRect(CGRect dirtyRect)
    {
        if (_disposed)
        {
            return;
        }

        nfloat scale = Window?.BackingScaleFactor ?? 1;
        if (!(scale > 0))
        {
            scale = 1;
        }

        int pixelsWide = Math.Max(1, (int)Math.Round((double)(Bounds.Width * scale)));
        int pixelsHigh = Math.Max(1, (int)Math.Round((double)(Bounds.Height * scale)));

        EnsureBridge(pixelsWide, pixelsHigh);
        UpdateFontSizes((float)scale);
        RenderFrame((float)scale);

        CGContext? ctx = NSGraphicsContext.CurrentContext?.CGContext;
        CGBitmapContext? bridge = _bridge;
        if (ctx is null || bridge is null)
        {
            return;
        }

        using CGImage image = bridge.ToImage()
            ?? throw new InvalidOperationException("CoreGraphics could not snapshot the treemap buffer.");

        // The view is flipped (top-left origin) while Quartz images draw bottom-up:
        // without this flip the map would appear upside down.
        ctx.SaveState();
        ctx.TranslateCTM(0, Bounds.Height);
        ctx.ScaleCTM(1, -1);
        ctx.DrawImage(new CGRect(0, 0, (double)Bounds.Width, (double)Bounds.Height), image);
        ctx.RestoreState();
    }

    /// <summary>Rasterises one frame of the current animation state into the shared buffer.</summary>
    private void RenderFrame(float backingScale)
    {
        SKBitmap? bitmap = _bitmap;
        if (bitmap is null)
        {
            return;
        }

        _renderState.HoveredNodeId = _controller.HoveredNodeId;
        _renderState.SelectedNodeId = _controller.SelectedNodeId;

        using SKCanvas canvas = new(bitmap);
        canvas.Clear(Background);

        // A filter that matches nothing keeps an empty 0-byte root projection.
        // The branches are exclusive: either the explicit message alone in
        // device coordinates, or the map as normal - never the message
        // painted over the root fill and labels.
        // Fixed text: the user pattern is unbounded and must not be painted
        // across the map.
        if (!string.IsNullOrEmpty(_controller.FilterPattern) && _controller.DisplayFileCount == 0)
        {
            using SKTypeface typeface = SKTypeface.FromFamilyName(_renderState.FontFamily) ?? SKTypeface.Default;
            using SKFont font = new() { Typeface = typeface, Size = 14 * backingScale };
            using SKPaint paint = new()
            {
                Color = SKColors.White,
                IsAntialias = true,
                Style = SKPaintStyle.Fill,
            };

            const string message = "No files match the filter.";
            float width = font.MeasureText(message, paint);
            float x = Math.Max(12 * backingScale, ((bitmap.Width - width) / 2));
            canvas.DrawText(message, x, bitmap.Height / 2f, SKTextAlign.Left, font, paint);
        }
        else
        {
            ApplyCamera(canvas, backingScale);
            _renderer.Draw(canvas, _controller.CurrentFrame, _renderState);
        }

        canvas.Flush();
    }

    /// <summary>
    /// Applies the backing scale plus the camera. Cell geometry draws in content
    /// coordinates; without the camera the treemap would always be a 1x1 unit square
    /// pinned to the top-left corner. Labels are mapped to device pixels inside the
    /// renderer, so they stay readable at any zoom and sharp on Retina.
    /// </summary>
    private void ApplyCamera(SKCanvas canvas, float backingScale)
    {
        TreemapCamera camera = _controller.Camera;

        // Points to pixels first, then content to points (content*zoom + pan),
        // which is exactly TreemapCamera.ContentToScreen. The reverse order would
        // also scale the pan, breaking hit-test symmetry.
        canvas.Scale(backingScale);
        canvas.Translate(camera.Pan.X, camera.Pan.Y);
        canvas.Scale(camera.Zoom);
    }

    // ---- render loop ----

    private void OnControllerChanged(ChangeKind kind)
    {
        DispatchQueue.MainQueue.DispatchAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            SyncTimer();

            // A filter or layout change can alter the hovered folder's totals without
            // any mouse movement, so refresh the cached tooltip text here too.
            if ((kind & (ChangeKind.Layout | ChangeKind.Navigation | ChangeKind.Selection | ChangeKind.Hover)) != 0)
            {
                UpdateTooltip();
            }

            NeedsDisplay = true;
        });
    }

    private void OnTick()
    {
        if (_disposed)
        {
            return;
        }

        bool repaint = _controller.Advance();

        // Advance reports the settling frame too, so repaint first and only then decide
        // whether the timer still has a reason to exist.
        if (repaint)
        {
            NeedsDisplay = true;
        }

        SyncTimer();
    }

    /// <summary>
    /// Runs the timer only while a transition is in flight. An idle timer would wake the
    /// UI 60 times a second to do nothing.
    /// </summary>
    private void SyncTimer()
    {
        if (_disposed)
        {
            return;
        }

        if (_controller.IsAnimating)
        {
            _timer ??= NSTimer.CreateRepeatingScheduledTimer(
                TimeSpan.FromMilliseconds(16), _ => OnTick());
        }
        else
        {
            StopTimer(ref _timer);
        }
    }

    private void StopTimer(ref NSTimer? slot)
    {
        NSTimer? timer = slot;
        slot = null;
        if (timer is not null)
        {
            timer.Invalidate();
            timer.Dispose();
        }
    }

    // ---- publication ----

    /// <summary>
    /// Runs on whichever thread called <c>Publish</c>. It only sets a flag and hops to
    /// the main queue once; no UI is touched here.
    /// </summary>
    private void OnPublished()
    {
        Volatile.Write(ref _publishPending, 1);
        ScheduleSnapshotUpdate();
    }

    /// <summary>
    /// Hops a single update to the main queue for a burst of publishes, so a scanner
    /// publishing many snapshots between two paints causes one relayout, not many.
    /// </summary>
    private void ScheduleSnapshotUpdate()
    {
        if (_disposed || Volatile.Read(ref _publishPending) == 0)
        {
            return;
        }

        if (Interlocked.Exchange(ref _updateScheduled, 1) != 0)
        {
            return;
        }

        DispatchQueue.MainQueue.DispatchAsync(ApplyPendingSnapshot);
    }

    /// <summary>
    /// Consumes the newest snapshot. In prepared-display mode this is a no-op: the
    /// window controller owns the single preparation coordinator and drives adoption
    /// plus relayout from there, which reaches this view through
    /// <see cref="TreemapController.Changed"/>. Keeping a second worker here would
    /// reintroduce the unbounded duplicate projections the coordinator removes.
    /// Without prepared-display mode (legacy fallback only) unfiltered previews
    /// relayout synchronously.
    /// </summary>
    private void ApplyPendingSnapshot()
    {
        // Clear the scheduled flag first: a publish arriving from here on re-arms both
        // flags and hops its own update, which is what keeps it from being lost.
        Interlocked.Exchange(ref _updateScheduled, 0);

        if (_disposed)
        {
            return;
        }

        if (Interlocked.Exchange(ref _publishPending, 0) == 0)
        {
            return;
        }

        if (_controller.IsPreparedDisplayMode)
        {
            return;
        }

        // The relayout below already lays out at the settled size, so a queued
        // aspect-ratio tick would only rebuild the same tree twice.
        StopTimer(ref _resizeTimer);

        // Legacy synchronous fallback: no background preparation, no filter worker.
        _controller.Relayout(animate: !_controller.IsAnimating);
        NeedsDisplay = true;
    }

    // ---- pointer ----

    public override void ViewDidMoveToWindow()
    {
        base.ViewDidMoveToWindow();

        if (Window is not null && _trackingArea is null)
        {
            _trackingArea = new NSTrackingArea(
                Bounds,
                NSTrackingAreaOptions.MouseEnteredAndExited
                    | NSTrackingAreaOptions.MouseMoved
                    | NSTrackingAreaOptions.ActiveInKeyWindow
                    | NSTrackingAreaOptions.InVisibleRect,
                this,
                null);
            AddTrackingArea(_trackingArea);
        }
    }

    private CGPoint ViewPoint(NSEvent theEvent)
        => ConvertPointFromView(theEvent.LocationInWindow, null);

    public override void MouseDown(NSEvent theEvent)
    {
        // Without this the view never sees key messages: clicking is the only
        // chance to take focus before the user presses an arrow key.
        Window?.MakeFirstResponder(this);

        // The second press of a double-click arrives here with ClickCount >= 2.
        if (theEvent.ClickCount >= 2)
        {
            HandleDoubleClick();
            return;
        }

        // The press latches the hit id from the current frame but starts
        // no timer while the button is held: holding past the
        // double-click interval must not select or expand anything.
        // A fresh single press on a different cell drops the first latch and
        // keeps the latest hit.
        if (_hasPendingClick)
        {
            StopTimer(ref _clickTimer);
            CGPoint p = ViewPoint(theEvent);
            int secondHit = HitTestAt((float)p.X, (float)p.Y);
            if (secondHit != _pendingClickId)
            {
                CancelPendingClick();
                LatchPendingClick((float)p.X, (float)p.Y);
            }
        }
        else
        {
            CGPoint p = ViewPoint(theEvent);
            LatchPendingClick((float)p.X, (float)p.Y);
        }

        _dragging = true;
        _movedWhileDown = false;
        _dragOrigin = ViewPoint(theEvent);
        _lastMouse = _dragOrigin;
    }

    public override void MouseDragged(NSEvent theEvent)
    {
        if (!_dragging)
        {
            return;
        }

        CGPoint p = ViewPoint(theEvent);
        nfloat dx = p.X - _lastMouse.X;
        nfloat dy = p.Y - _lastMouse.Y;
        _lastMouse = p;

        // View coordinates are flipped, so deltas are already in the controller's
        // top-left screen space: no sign correction is needed.
        if (Math.Abs((double)(p.X - _dragOrigin.X)) > ClickSlop
            || Math.Abs((double)(p.Y - _dragOrigin.Y)) > ClickSlop)
        {
            _movedWhileDown = true;

            // A drag is a pan, not a click: drop the latched press so the
            // release does not expand anything.
            CancelPendingClick();
        }

        if (dx != 0 || dy != 0)
        {
            _controller.DragBy((float)dx, (float)dy);
        }
    }

    public override void MouseUp(NSEvent theEvent)
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;

        // A drag ending elsewhere selects nothing; its latch was already
        // dropped on move. A clean release starts the deferred-click
        // interval - selection happens when it fires, not here, so a
        // double-click can still navigate first.
        if (!_movedWhileDown && _hasPendingClick && !_disposed)
        {
            StopTimer(ref _clickTimer);
            _clickTimer = NSTimer.CreateScheduledTimer(
                TimeSpan.FromSeconds(Math.Max(0.05, NSEvent.DoubleClickInterval)),
                _ => FirePendingClick());
        }
    }

    public override void MouseMoved(NSEvent theEvent)
    {
        base.MouseMoved(theEvent);

        if (_dragging)
        {
            return;
        }

        CGPoint p = ViewPoint(theEvent);
        _controller.PointerMoved((float)p.X, (float)p.Y);
        UpdateTooltip();
    }

    public override void MouseExited(NSEvent theEvent)
    {
        base.MouseExited(theEvent);

        _controller.PointerMoved(-1, -1);
        UpdateTooltip();
    }

    public override void RightMouseDown(NSEvent theEvent)
    {
        GoToParent();
    }

    public override void OtherMouseDown(NSEvent theEvent)
    {
        // Middle-click returns home, matching the reference host.
        if (theEvent.ButtonNumber == 2)
        {
            GoToRoot();
        }
        else
        {
            base.OtherMouseDown(theEvent);
        }
    }

    private void HandleDoubleClick()
    {
        // Navigate to the folder the FIRST press latched, not the cursor's
        // current cell: the first press has not expanded anything yet, so the
        // layout - and the latched id - are still the ones the user aimed at.
        // Cancel the deferred timer so the trailing release selects nothing extra.
        if (!_hasPendingClick)
        {
            return;
        }

        int latchedId = _pendingClickId;
        string? latchedSource = _pendingSource;
        string? latchedFilter = _pendingFilter;
        int latchedFocusRoot = _pendingFocusRoot;
        CancelPendingClick();

        // The second press already re-armed the drag state; drop it so the trailing
        // MouseUp does not also fire a selection.
        _dragging = false;
        _movedWhileDown = true;

        if (latchedId >= 0 && IsPendingValid(latchedId, latchedSource, latchedFilter, latchedFocusRoot))
        {
            if (_controller.FocusNode(latchedId))
            {
                StopTimer(ref _resizeTimer);
                _controller.Relayout(animate: true);
            }
        }
    }

    /// <summary>
    /// Hit-tests in content space against the frame on screen, so the latched id
    /// is the cell the user actually aimed at.
    /// </summary>
    private int HitTestAt(float x, float y)
    {
        PointF content = _controller.Camera.ScreenToContent(new PointF(x, y));
        return HitTester.HitTestFrameContent(_controller.CurrentFrame, content.X, content.Y);
    }

    private void LatchPendingClick(float x, float y)
    {
        _hasPendingClick = true;
        _pendingClickId = HitTestAt(x, y);

        // The displayed snapshot owns the latched id: in prepared-display mode the
        // publisher may already hold a newer unadopted snapshot whose reused ids name
        // different nodes. Latching the displayed source keeps the click valid against
        // the frame on screen. In synchronous mode the two sources coincide.
        _pendingSource = _controller.DisplaySnapshot.RootPath;
        _pendingFilter = _controller.FilterPattern;
        _pendingFocusRoot = _controller.FocusRootNodeId;
    }

    private void CancelPendingClick()
    {
        StopTimer(ref _clickTimer);
        _hasPendingClick = false;
        _pendingClickId = -1;
    }

    private void FirePendingClick()
    {
        StopTimer(ref _clickTimer);

        // Never while the button is still held: the timer only starts on a
        // clean release.
        if (!_hasPendingClick || _dragging)
        {
            return;
        }

        int id = _pendingClickId;
        string? source = _pendingSource;
        string? filter = _pendingFilter;
        int focusRoot = _pendingFocusRoot;

        _hasPendingClick = false;
        _pendingClickId = -1;

        if (_disposed)
        {
            return;
        }

        // Detail lock: a scan holds the default level for its whole run, so a click
        // latched before/during the scan must not raise detail when it fires. The
        // controller also ignores Expand while locked; this early exit keeps the latch
        // from even touching selection during live previews. Hover/zoom/pan stay usable.
        if (_controller.IsDetailLocked)
        {
            return;
        }

        // A new scan source, filter or navigation since MouseDown means the
        // latched id may name a different node or nothing at all; drop it
        // rather than expanding something the user never clicked. Same-source
        // previews keep stable ids, so the latch survives those as long as the
        // node still exists in the current display projection - geometry may
        // have moved meanwhile, but the id still names the same folder.
        if (!IsPendingValid(id, source, filter, focusRoot))
        {
            return;
        }

        // Fires by latched id, never by stale coordinates: selects the node
        // (files and blank clicks clear the prior expansion) and temporarily
        // expands a folder by one extra level in place. The root, history and camera
        // stay put.
        // A queued aspect-ratio tick would rebuild the same tree twice, but
        // only when the click actually changed the expansion and relayouts.
        // A leaf or blank click leaves the layout alone, so a pending resize
        // must stay alive to catch the layout up to the new aspect.
        if (_controller.ExpandNodeTemporarily(id))
        {
            StopTimer(ref _resizeTimer);
            _controller.Relayout(animate: true);
        }
    }

    private bool IsPendingValid(int id, string? source, string? filter, int focusRoot)
    {
        if (_disposed)
        {
            return false;
        }

        if (!SourcesMatch(_controller.DisplaySnapshot.RootPath, source))
        {
            return false;
        }

        if (!string.Equals(_controller.FilterPattern, filter, StringComparison.Ordinal))
        {
            return false;
        }

        if (_controller.FocusRootNodeId != focusRoot)
        {
            return false;
        }

        // A blank press carries no node; it clears the prior selection and
        // expansion once the source, filter and focus still match.
        if (id < 0)
        {
            return true;
        }

        return _controller.DisplaySnapshot.TryGetNode(id, out _);
    }

    private static bool SourcesMatch(string? a, string? b)
    {
        if (a is null || b is null)
        {
            return a is null && b is null;
        }

        // Same identity rule as the controller: case-insensitive on Windows,
        // case-sensitive everywhere else.
        return OperatingSystem.IsWindows()
            ? string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
            : string.Equals(a, b, StringComparison.Ordinal);
    }

    public override void ScrollWheel(NSEvent theEvent)
    {
        CGPoint p = ViewPoint(theEvent);

        // Trackpads report precise deltas; wheels report line scrolls. Both share
        // the positive-up convention, matching the reference zoom direction.
        double notches = theEvent.HasPreciseScrollingDeltas
            ? (double)theEvent.ScrollingDeltaY / 10.0
            : (double)theEvent.DeltaY;

        if (notches != 0)
        {
            _controller.WheelZoom((float)notches, (float)p.X, (float)p.Y);
        }
    }

    public override void MagnifyWithEvent(NSEvent theEvent)
    {
        CGPoint p = ViewPoint(theEvent);

        // AppKit reports each event's delta, not a cumulative total: apply it
        // directly. Routing through the controller raises Changed so the view
        // repaints and navigation state stays in step; touching Camera.ZoomAt
        // directly would do neither.
        float factor = 1f + (float)theEvent.Magnification;
        if (factor != 1f)
        {
            _controller.PinchZoom(factor, (float)p.X, (float)p.Y);
        }
    }

    // ---- keyboard ----

    public override void KeyDown(NSEvent theEvent)
    {
        // Virtual key codes: 51 backspace, 115 home, 123 left, 124 right, 126 up.
        // Back steps through navigation history; the actual parent stays on
        // right-click, the Up key and the toolbar.
        switch (theEvent.KeyCode)
        {
            case 51:
            case 123:
                GoBack();
                break;

            case 124:
                GoForward();
                break;

            case 126:
                GoToParent();
                break;

            case 115:
                GoToRoot();
                break;

            default:
                base.KeyDown(theEvent);
                break;
        }
    }

    /// <summary>
    /// Refreshes the hover tooltip from the display projection only: path plus
    /// logical/allocated size, with no filesystem I/O. Rebuilt only when the
    /// hovered node, the displayed version, the display projection reference or
    /// the filter changes - applying or clearing a filter alters folder totals
    /// without publishing anything new. The version follows the displayed snapshot,
    /// never a newer unadopted publication.
    /// </summary>
    private void UpdateTooltip()
    {
        if (_disposed)
        {
            return;
        }

        int hovered = _controller.HoveredNodeId;
        TreemapSnapshot display = _controller.DisplaySnapshot;
        long version = display.Version;
        string filter = _controller.FilterPattern;
        if (hovered == _tooltipNodeId
            && version == _tooltipVersion
            && ReferenceEquals(display, _tooltipSnapshot)
            && string.Equals(filter, _tooltipFilter, StringComparison.Ordinal))
        {
            return;
        }

        _tooltipNodeId = hovered;
        _tooltipVersion = version;
        _tooltipSnapshot = display;
        _tooltipFilter = filter;
        ToolTip = hovered >= 0 ? _controller.GetTooltipText(hovered) : string.Empty;
    }

    private bool GoToParent()
    {
        if (!_controller.GoToParent())
        {
            return false;
        }

        _controller.Relayout(animate: true);
        return true;
    }

    private bool GoBack()
    {
        if (!_controller.GoBack())
        {
            return false;
        }

        _controller.Relayout(animate: true);
        return true;
    }

    private bool GoForward()
    {
        if (!_controller.GoForward())
        {
            return false;
        }

        _controller.Relayout(animate: true);
        return true;
    }

    private void GoToRoot()
    {
        if (_controller.GoToRoot())
        {
            _controller.Relayout(animate: false);
        }
    }

    // ---- teardown ----

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;

            _publisher.Published -= OnPublished;
            _controller.Changed -= OnControllerChanged;

            StopTimer(ref _timer);
            StopTimer(ref _resizeTimer);
            StopTimer(ref _clickTimer);
            _renderer.Dispose();

            if (_trackingArea is not null)
            {
                RemoveTrackingArea(_trackingArea);
                _trackingArea.Dispose();
                _trackingArea = null;
            }

            _bridge?.Dispose();
            _bridge = null;
            _bitmap?.Dispose();
            _bitmap = null;
            _colorSpace?.Dispose();
            _colorSpace = null;
        }

        base.Dispose(disposing);
    }
}
