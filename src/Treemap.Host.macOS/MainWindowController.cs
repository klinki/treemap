using AppKit;
using CoreFoundation;
using CoreGraphics;
using Foundation;
using ObjCRuntime;
using Treemap.Scanning;

namespace Treemap.Host.MacOS;

/// <summary>
/// The main window: a root to scan, path/filter rows, regular rounded action
/// buttons, status lines with progress, and the treemap view the finished tree is published into.
/// Scan, cancel, navigation and detail actions are ordinary <see cref="NSButton"/>
/// controls in content rows below the filter summary, so they size like any Mac
/// dialog button and never clip at the minimum width. All controls are native
/// AppKit views, so copy/paste and resizing behave like any Mac app.
/// </summary>
public sealed class MainWindowController : NSWindowController, INSMenuItemValidation
{
    /// <summary>User defaults key for the number of scan threads.</summary>
    private const string ScanThreadsKey = "ScanThreads";

    private readonly ScanCoordinator _coordinator;
    private readonly TreemapView _view;
    private readonly NSTextField _pathField = MakeInput("Folder or volume to scan");
    private readonly NSButton _browseButton = MakeButton("Browse...");
    private readonly NSPopUpButton _volumePopup = new();
    private readonly NSButton _refreshButton = MakeButton("Volumes");
    private readonly NSPopUpButton _threadsPopup = new()
    {
        ToolTip = "Folders read at once. Use 1 or 2 for a mechanical hard disk, 4 for an SSD.",
    };
    private readonly NSTextField _backendLabel = MakeLabel();
    private readonly NSTextField _progressLabel = MakeLabel();
    private readonly NSTextField _statusLabel = MakeLabel();
    private readonly NSProgressIndicator _progressBar = new()
    {
        Style = NSProgressIndicatorStyle.Bar,
        Indeterminate = true,
        MinValue = 0,
        MaxValue = 100,
        DoubleValue = 0,
        UsesThreadedAnimation = true,
    };
    private readonly NSTextField _percentLabel = MakeLabel("0%");

    private readonly NSButton _freeBox = MakeSwitch("Free space", isOn: true);
    private readonly NSButton _unaccountedBox = MakeSwitch("Unaccounted space", isOn: true);

    private readonly NSTextField _filterLabel = MakeLabel("Filter:");
    private readonly NSTextField _filterField = MakeInput("e.g. *.mp4");
    private readonly NSButton _applyFilterButton = MakeButton("Apply");
    private readonly NSButton _clearFilterButton = MakeButton("Clear");
    private readonly NSTextField _filterInfoLabel = MakeLabel();

    // One action row below the filters, using the same rounded buttons as Apply/Clear.
    private readonly NSButton _scanButton = MakeButton("Scan", "Start scanning the folder");
    private readonly NSButton _cancelButton = MakeButton("Cancel", "Stop the running scan");
    private readonly NSButton _backButton = MakeButton("Back", "Back in history");
    private readonly NSButton _forwardButton = MakeButton("Forward", "Forward in history");
    private readonly NSButton _upButton = MakeButton("Up", "Go to the parent folder");
    private readonly NSButton _homeButton = MakeButton("Home", "Go to the scanned root");
    private readonly NSButton _moreButton = MakeButton("More detail", "Show one more level");
    private readonly NSButton _lessButton = MakeButton("Less detail", "Show one fewer level");

    // Shown only after a scan that macOS privacy protection kept out of some folders.
    private readonly NSTextField _accessLabel = MakeLabel(
        "macOS blocked some folders. Grant Treemap Full Disk Access, then reopen it and scan again.");
    private readonly NSButton _accessButton = MakeButton(
        "Open System Settings...", "Open Privacy & Security, Full Disk Access");
    private NSStackView _accessRow = null!;

    // Full-width layout roots, assigned once in BuildLayout. Each is pinned
    // leading/trailing to the root (or status column) so the map, path/filter
    // rows, progress row and status labels fill the available content width
    // instead of centering at intrinsic size. Read by CaptureLayoutSnapshot.
    private NSStackView _rootStack = null!;
    private NSStackView _pathRow = null!;
    private NSStackView _filterControlsRow = null!;
    private NSStackView _actionRow = null!;
    private NSStackView _progressRow = null!;
    private NSStackView _statusColumn = null!;

    private NSMenuItem? _backMenuItem;
    private NSMenuItem? _forwardMenuItem;
    private NSMenuItem? _upMenuItem;
    private NSMenuItem? _homeMenuItem;
    private NSMenuItem? _moreMenuItem;
    private NSMenuItem? _lessMenuItem;

    private readonly List<ScannableVolume> _volumes = [];

    // Filter summary cache: controller change notifications must not rebuild the
    // same count/totals strings repeatedly. Totals can only change with a new
    // display projection or a new expression.
    private TreemapSnapshot? _filterInfoSnapshot;
    private string _filterInfoPattern = "\0";
    private long _filterInfoCount = -1;

    // Centralized display preparation: one AppKit-free coordinator owns the single
    // background projection worker. Every filter Apply/Clear and every coalesced
    // publisher update routes through Request with the latest desired expression;
    // completions adopt on the main queue. No Task.Run is created here directly.
    private readonly DisplayPreparationCoordinator _preparer;

    // Latest user filter intent (normalized). The controller's FilterPattern is the
    // last adopted (displayed) expression; while a preparation runs they differ and
    // the map keeps showing the old display. Clear/Apply always wins by overwriting
    // this before requesting; new snapshots auto-retry with this intent.
    private string _desiredFilter = string.Empty;

    // Last preparation failure for the current intent, shown until the next success
    // or user edit. Null when the display matches the intent or a new attempt runs.
    private string? _filterError;

    // Coalesced publisher subscription: many previews between two paints cause one
    // preparation request for the newest snapshot, not one per publish.
    private int _publishPending;
    private int _updateScheduled;

    private readonly string? _startupPath;
    private readonly CloseHandler _closeHandler;
    private bool _disposed;

    public MainWindowController(string? startupPath = null)
    {
        _startupPath = startupPath;
        _closeHandler = new CloseHandler(OnWindowWillClose);

        CGRect frame = new(0, 0, 1100, 680);
        var window = new NSWindow(
            frame,
            NSWindowStyle.Titled | NSWindowStyle.Closable | NSWindowStyle.Miniaturizable | NSWindowStyle.Resizable,
            NSBackingStore.Buffered,
            false)
        {
            Title = "Treemap",
            MinSize = new CGSize(740, 520),
            AcceptsMouseMovedEvents = true,
            // Standard green-button behavior. AppKit's -toggleFullScreen: does
            // nothing unless the window opts into FullScreenPrimary or
            // FullScreenAuxiliary (NSWindow.h), and the old FullScreenButton id
            // is deprecated in favour of the zoom button driving both gestures:
            // with this set, click enters native full screen and Option-click
            // zooms to the standard frame. Managed/cycle defaults still come
            // from the normal window level. The resizable style mask plus the
            // minimum size above are what keep both gestures available.
            CollectionBehavior = NSWindowCollectionBehavior.FullScreenPrimary,
            Delegate = _closeHandler,
        };
        base.Window = window;

        // The coordinator hops everything to the main queue, so handlers below
        // always touch controls on the right thread.
        _coordinator = new ScanCoordinator(
            marshalToUi: action => DispatchQueue.MainQueue.DispatchAsync(action));

        // Zero when never saved, which the coordinator turns into the default.
        _coordinator.ScanThreads = (int)NSUserDefaults.StandardUserDefaults.IntForKey(ScanThreadsKey);

        // Prepared-display mode: the controller never projects inline after this; every
        // new snapshot and filter becomes visible only through the preparation
        // coordinator below. Enabled here while the tree is still the tiny placeholder.
        _coordinator.Controller.EnablePreparedDisplayMode();
        _desiredFilter = _coordinator.Controller.FilterPattern;

        _preparer = new DisplayPreparationCoordinator(
            marshalToUi: action => DispatchQueue.MainQueue.DispatchAsync(action));
        _view = new TreemapView(
            _coordinator.Controller, _coordinator.Publisher, _coordinator.ResolveName);

        BuildLayout(window);

        _coordinator.StateChanged += ApplyState;
        _coordinator.Controller.Changed += OnControllerChanged;
        _coordinator.Publisher.Published += OnPublished;
        _preparer.DisplayReady += OnDisplayReady;
        _preparer.PrepareFailed += OnPrepareFailed;

        _browseButton.Activated += (_, _) => OnBrowse();
        _refreshButton.Activated += (_, _) => LoadVolumesAsync();
        _volumePopup.Activated += (_, _) => OnVolumeSelected();
        _threadsPopup.Activated += (_, _) => OnScanThreadsSelected();
        _pathField.Activated += (_, _) => _coordinator.StartScan(_pathField.StringValue);

        _accessButton.Activated += (_, _) => OpenFullDiskAccessSettings();
        _view.ActionFailed += ShowActionFailure;

        _freeBox.Activated += (_, _) => ApplySpaceVisibility();
        _unaccountedBox.Activated += (_, _) => ApplySpaceVisibility();
        _applyFilterButton.Activated += (_, _) => ApplyFilter();
        _clearFilterButton.Activated += (_, _) => ClearFilter();
        _filterField.Activated += (_, _) => ApplyFilter();

        _scanButton.Activated += (_, _) => _coordinator.StartScan(_pathField.StringValue);
        _cancelButton.Activated += (_, _) => _coordinator.CancelScan();
        _backButton.Activated += (_, _) => Navigate(() => _coordinator.Controller.GoBack());
        _forwardButton.Activated += (_, _) => Navigate(() => _coordinator.Controller.GoForward());
        _upButton.Activated += (_, _) => Navigate(() => _coordinator.Controller.GoToParent());
        _homeButton.Activated += (_, _) => Navigate(() => _coordinator.Controller.GoToRoot());
        _moreButton.Activated += (_, _) => ChangeDetail(increase: true);
        _lessButton.Activated += (_, _) => ChangeDetail(increase: false);

        ApplyState(_coordinator.CurrentState);
        RefreshNav();
    }

    public new NSWindow Window => base.Window!;

    /// <summary>Shows the window, loads volumes, and scans an explicit startup path only.</summary>
    public void Show()
    {
        Window.MakeKeyAndOrderFront(this);
        Window.MakeFirstResponder(_pathField);

        LoadVolumesAsync();

        if (_startupPath is { Length: > 0 } path)
        {
            _pathField.StringValue = path;
            _coordinator.StartScan(path);
        }
    }

    // ---- layout ----

    private void BuildLayout(NSWindow window)
    {
        NSView content = window.ContentView!;

        var root = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Vertical,
            Spacing = 4,
            EdgeInsets = new NSEdgeInsets(8, 8, 8, 8),
            Distribution = NSStackViewDistribution.Fill,
            // Vertical stacks default to CenterX, which centers every row at its
            // intrinsic width and truncated the finished status to the backend
            // label's width. Leading plus the explicit full-width pins below keeps
            // everything left-anchored and stretched to the available content width.
            Alignment = NSLayoutAttribute.Leading,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        content.AddSubview(root);
        root.LeadingAnchor.ConstraintEqualTo(content.LeadingAnchor).Active = true;
        root.TrailingAnchor.ConstraintEqualTo(content.TrailingAnchor).Active = true;
        root.TopAnchor.ConstraintEqualTo(content.TopAnchor).Active = true;
        root.BottomAnchor.ConstraintEqualTo(content.BottomAnchor).Active = true;
        _rootStack = root;

        // Path row: the field stretches; picker controls keep fixed widths so the
        // row fits the 740px minimum without clipping (Scan now lives in the
        // action row below).
        var pathRow = HorizontalRow();
        pathRow.AddArrangedSubview(_pathField);
        pathRow.AddArrangedSubview(_browseButton);
        pathRow.AddArrangedSubview(_volumePopup);
        pathRow.AddArrangedSubview(_refreshButton);
        pathRow.AddArrangedSubview(_threadsPopup);
        root.AddArrangedSubview(pathRow);
        _pathRow = pathRow;
        // The stack's alignment constraints are DefaultLow and overridable: these
        // Required edge pins force the row to fill the content width (root width
        // minus EdgeInsets) at any window size instead of centering intrinsically.
        pathRow.LeadingAnchor.ConstraintEqualTo(root.LeadingAnchor, 8).Active = true;
        pathRow.TrailingAnchor.ConstraintEqualTo(root.TrailingAnchor, -8).Active = true;

        _pathField.SetContentHuggingPriorityForOrientation(
            (float)NSLayoutPriority.DefaultLow, NSLayoutConstraintOrientation.Horizontal);
        _pathField.SetContentCompressionResistancePriority(
            (float)NSLayoutPriority.DefaultLow, NSLayoutConstraintOrientation.Horizontal);
        _volumePopup.WidthAnchor.ConstraintEqualTo(210).Active = true;

        // Filter controls on their own row; the summary lives below on a dedicated
        // full-width line so counts/no-match/pending/errors never compete with
        // switches/buttons for horizontal space.
        var filterControlsRow = HorizontalRow();
        filterControlsRow.AddArrangedSubview(_filterLabel);
        _filterField.WidthAnchor.ConstraintEqualTo(200).Active = true;
        filterControlsRow.AddArrangedSubview(_filterField);
        filterControlsRow.AddArrangedSubview(_applyFilterButton);
        filterControlsRow.AddArrangedSubview(_clearFilterButton);
        filterControlsRow.AddArrangedSubview(_freeBox);
        filterControlsRow.AddArrangedSubview(_unaccountedBox);
        // Flexible trailing spacer absorbs extra width so the fixed controls stay
        // left-aligned instead of stretching; at the minimum size it compresses
        // to zero and the row still fits.
        var filterSpacer = new NSView { TranslatesAutoresizingMaskIntoConstraints = false };
        filterSpacer.SetContentHuggingPriorityForOrientation(1, NSLayoutConstraintOrientation.Horizontal);
        filterSpacer.SetContentHuggingPriorityForOrientation(1, NSLayoutConstraintOrientation.Vertical);
        filterSpacer.SetContentCompressionResistancePriority(
            (float)NSLayoutPriority.FittingSizeCompression, NSLayoutConstraintOrientation.Horizontal);
        filterControlsRow.AddArrangedSubview(filterSpacer);
        root.AddArrangedSubview(filterControlsRow);
        _filterControlsRow = filterControlsRow;
        filterControlsRow.LeadingAnchor.ConstraintEqualTo(root.LeadingAnchor, 8).Active = true;
        filterControlsRow.TrailingAnchor.ConstraintEqualTo(root.TrailingAnchor, -8).Active = true;

        // Empty text still occupies one stable line so applying/clearing a filter
        // never detaches/reattaches views or jumps the map; the line simply reads
        // empty until a filter, pending state or failure needs it.
        _filterInfoLabel.TranslatesAutoresizingMaskIntoConstraints = false;
        root.AddArrangedSubview(_filterInfoLabel);
        _filterInfoLabel.LeadingAnchor.ConstraintEqualTo(root.LeadingAnchor, 8).Active = true;
        _filterInfoLabel.TrailingAnchor.ConstraintEqualTo(root.TrailingAnchor, -8).Active = true;

        // Keep all actions together below the filters; the trailing spacer leaves
        // the system buttons at their intrinsic widths.
        var actionRow = HorizontalRow();
        foreach (NSButton button in new[]
        {
            _scanButton, _cancelButton, _backButton, _forwardButton,
            _upButton, _homeButton, _moreButton, _lessButton,
        })
        {
            actionRow.AddArrangedSubview(button);
        }

        actionRow.AddArrangedSubview(MakeSpacer());
        root.AddArrangedSubview(actionRow);
        _actionRow = actionRow;
        actionRow.LeadingAnchor.ConstraintEqualTo(root.LeadingAnchor, 8).Active = true;
        actionRow.TrailingAnchor.ConstraintEqualTo(root.TrailingAnchor, -8).Active = true;

        // The map absorbs all extra vertical space and fills the content width;
        // labels keep their high vertical hugging so they never stretch.
        _view.TranslatesAutoresizingMaskIntoConstraints = false;
        _view.SetContentHuggingPriorityForOrientation(
            1, NSLayoutConstraintOrientation.Vertical);
        root.AddArrangedSubview(_view);
        _view.LeadingAnchor.ConstraintEqualTo(root.LeadingAnchor, 8).Active = true;
        _view.TrailingAnchor.ConstraintEqualTo(root.TrailingAnchor, -8).Active = true;

        var progressRow = HorizontalRow();
        progressRow.AddArrangedSubview(_progressBar);
        progressRow.AddArrangedSubview(_percentLabel);
        root.AddArrangedSubview(progressRow);
        _progressRow = progressRow;
        progressRow.LeadingAnchor.ConstraintEqualTo(root.LeadingAnchor, 8).Active = true;
        progressRow.TrailingAnchor.ConstraintEqualTo(root.TrailingAnchor, -8).Active = true;

        _progressBar.SetContentHuggingPriorityForOrientation(
            (float)NSLayoutPriority.DefaultLow, NSLayoutConstraintOrientation.Horizontal);
        _percentLabel.SetContentHuggingPriorityForOrientation(
            (float)NSLayoutPriority.DefaultHigh, NSLayoutConstraintOrientation.Horizontal);

        // Status lines truncate with full text in tooltips, so long fallback
        // reasons never grow the window or clip controls. Each label is pinned
        // full-width so the finished counts read at 1100 and truncate only when
        // genuinely too long for the window.
        var status = VerticalColumn();
        status.Alignment = NSLayoutAttribute.Leading;
        status.AddArrangedSubview(_backendLabel);
        status.AddArrangedSubview(_progressLabel);
        status.AddArrangedSubview(_statusLabel);
        root.AddArrangedSubview(status);
        _statusColumn = status;
        status.LeadingAnchor.ConstraintEqualTo(root.LeadingAnchor, 8).Active = true;
        status.TrailingAnchor.ConstraintEqualTo(root.TrailingAnchor, -8).Active = true;

        foreach (NSTextField label in new[] { _backendLabel, _progressLabel, _statusLabel })
        {
            label.TranslatesAutoresizingMaskIntoConstraints = false;
            label.LeadingAnchor.ConstraintEqualTo(status.LeadingAnchor).Active = true;
            label.TrailingAnchor.ConstraintEqualTo(status.TrailingAnchor).Active = true;
            label.SetContentCompressionResistancePriority(
                (float)NSLayoutPriority.FittingSizeCompression, NSLayoutConstraintOrientation.Horizontal);
        }

        // Hidden rows take no space in a stack view, so the map keeps its full height
        // until the hint is needed.
        var accessRow = HorizontalRow();
        accessRow.AddArrangedSubview(_accessLabel);
        accessRow.AddArrangedSubview(_accessButton);
        accessRow.AddArrangedSubview(MakeSpacer());
        accessRow.Hidden = true;
        _accessLabel.SetContentCompressionResistancePriority(
            (float)NSLayoutPriority.DefaultLow, NSLayoutConstraintOrientation.Horizontal);
        root.AddArrangedSubview(accessRow);
        _accessRow = accessRow;
        accessRow.LeadingAnchor.ConstraintEqualTo(root.LeadingAnchor, 8).Active = true;
        accessRow.TrailingAnchor.ConstraintEqualTo(root.TrailingAnchor, -8).Active = true;

        // The filter summary keeps the same truncation contract on its own line.
        _filterInfoLabel.SetContentHuggingPriorityForOrientation(
            (float)NSLayoutPriority.DefaultLow, NSLayoutConstraintOrientation.Horizontal);
        _filterInfoLabel.SetContentCompressionResistancePriority(
            (float)NSLayoutPriority.FittingSizeCompression, NSLayoutConstraintOrientation.Horizontal);

        _volumePopup.AddItem("Ready volumes...");

        for (int threads = 1; threads <= ScanOptions.MaxParallelismHardLimit; threads++)
        {
            _threadsPopup.AddItem(threads == 1 ? "1 scan thread" : $"{threads} scan threads");
        }

        _threadsPopup.SelectItem(_coordinator.ScanThreads - 1);
    }

    private void OnScanThreadsSelected()
    {
        _coordinator.ScanThreads = (int)_threadsPopup.IndexOfSelectedItem + 1;
        NSUserDefaults.StandardUserDefaults.SetInt(_coordinator.ScanThreads, ScanThreadsKey);
    }

    private static NSStackView HorizontalRow() => new()
    {
        Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
        Spacing = 6,
        Distribution = NSStackViewDistribution.Fill,
        // Arranged subviews use Auto Layout; external full-width pins override the
        // stack's DefaultLow alignment constraints without conflict.
        TranslatesAutoresizingMaskIntoConstraints = false,
    };

    private static NSStackView VerticalColumn() => new()
    {
        Orientation = NSUserInterfaceLayoutOrientation.Vertical,
        Spacing = 2,
        Distribution = NSStackViewDistribution.Fill,
        TranslatesAutoresizingMaskIntoConstraints = false,
    };

    private static NSButton MakeButton(string title, string? tooltip = null)
    {
        var button = new NSButton
        {
            Title = title,
            BezelStyle = NSBezelStyle.Rounded,
        };
        if (tooltip is { Length: > 0 })
        {
            button.ToolTip = tooltip;
        }

        return button;
    }

    /// <summary>
    /// Flexible trailing space keeping a button row left-aligned at intrinsic
    /// button widths instead of stretching the buttons across the window.
    /// </summary>
    private static NSView MakeSpacer()
    {
        var spacer = new NSView { TranslatesAutoresizingMaskIntoConstraints = false };
        spacer.SetContentHuggingPriorityForOrientation(1, NSLayoutConstraintOrientation.Horizontal);
        spacer.SetContentHuggingPriorityForOrientation(1, NSLayoutConstraintOrientation.Vertical);
        spacer.SetContentCompressionResistancePriority(
            (float)NSLayoutPriority.FittingSizeCompression, NSLayoutConstraintOrientation.Horizontal);
        return spacer;
    }

    private static NSButton MakeSwitch(string title, bool isOn)
    {
        var button = new NSButton { Title = title };
        button.SetButtonType(NSButtonType.Switch);
        button.State = isOn ? NSCellStateValue.On : NSCellStateValue.Off;
        return button;
    }

    private static NSTextField MakeLabel(string text = "") => new()
    {
        StringValue = text,
        Editable = false,
        Bezeled = false,
        DrawsBackground = false,
        Selectable = true,
        LineBreakMode = NSLineBreakMode.TruncatingTail,
    };

    private static NSTextField MakeInput(string placeholder) => new()
    {
        StringValue = string.Empty,
        PlaceholderString = placeholder,
        Editable = true,
        Bezeled = true,
        Selectable = true,
    };

    // ---- menus ----

    /// <summary>
    /// Builds the View menu with navigation and detail items wired to this
    /// controller. The app delegate inserts it between the standard Edit and
    /// Window menus.
    /// </summary>
    public NSMenu CreateViewMenu()
    {
        var menu = new NSMenu("View");
        _backMenuItem = ViewItem(menu, "Back", "goBack:", "[");
        _forwardMenuItem = ViewItem(menu, "Forward", "goForward:", "]");
        _upMenuItem = ViewItem(menu, "Up", "goToParent:", "\uf700"); // Command-UpArrow
        _homeMenuItem = ViewItem(menu, "Home", "goHome:", "");
        menu.AddItem(NSMenuItem.SeparatorItem);
        _moreMenuItem = ViewItem(menu, "More Detail", "moreDetail:", "=");
        _lessMenuItem = ViewItem(menu, "Less Detail", "lessDetail:", "-");
        return menu;
    }

    private NSMenuItem ViewItem(NSMenu menu, string title, string selector, string key)
    {
        var item = new NSMenuItem(title, new Selector(selector), key)
        {
            Target = this,
        };
        menu.AddItem(item);
        return item;
    }

    [Export("goBack:")]
    private void GoBackAction(NSObject sender) => Navigate(() => _coordinator.Controller.GoBack());

    [Export("goForward:")]
    private void GoForwardAction(NSObject sender) => Navigate(() => _coordinator.Controller.GoForward());

    [Export("goToParent:")]
    private void GoToParentAction(NSObject sender) => Navigate(() => _coordinator.Controller.GoToParent());

    [Export("goHome:")]
    private void GoHomeAction(NSObject sender) => Navigate(() => _coordinator.Controller.GoToRoot());

    [Export("moreDetail:")]
    private void MoreDetailAction(NSObject sender) => ChangeDetail(increase: true);

    [Export("lessDetail:")]
    private void LessDetailAction(NSObject sender) => ChangeDetail(increase: false);

    /// <summary>Menu validation via the native item-validation protocol.</summary>
    public bool ValidateMenuItem(NSMenuItem menuItem)
    {
        TreemapController controller = _coordinator.Controller;
        // Detail stays at the default level for the whole scan: More/Less are gated on
        // both the controller lock and the coordinator's scanning flag. The flag covers
        // the window between StartScan's synchronous scanning state and the queued lock
        // hop; the lock covers the whole scan even if state lags. Navigation stays usable.
        bool detailLocked = controller.IsDetailLocked || _coordinator.IsScanning;
        if (menuItem == _backMenuItem)
        {
            return controller.CanGoBack;
        }

        if (menuItem == _forwardMenuItem)
        {
            return controller.CanGoForward;
        }

        if (menuItem == _upMenuItem)
        {
            return controller.CanGoUp;
        }

        if (menuItem == _homeMenuItem)
        {
            return controller.CanGoHome;
        }

        if (menuItem == _moreMenuItem)
        {
            return controller.CanIncreaseDetail && !detailLocked;
        }

        if (menuItem == _lessMenuItem)
        {
            return controller.CanDecreaseDetail && !detailLocked;
        }

        return true;
    }

    // ---- scanning UI ----

    private void ApplyState(ScanUiState state)
    {
        if (_disposed)
        {
            return;
        }

        _backendLabel.StringValue = state.BackendText;
        _backendLabel.ToolTip = state.BackendText;
        _progressLabel.StringValue = state.ProgressText;
        _progressLabel.ToolTip = state.ProgressText;
        _statusLabel.StringValue = state.StatusText;
        _statusLabel.ToolTip = state.StatusText;

        _pathField.Editable = !state.IsScanning;
        _browseButton.Enabled = !state.IsScanning;
        _volumePopup.Enabled = !state.IsScanning;
        _refreshButton.Enabled = !state.IsScanning;
        _threadsPopup.Enabled = !state.IsScanning;
        _scanButton.Enabled = !state.IsScanning;
        _cancelButton.Enabled = state.IsScanning;

        if (state.PercentComplete.HasValue)
        {
            _progressBar.StopAnimation(this);
            _progressBar.Indeterminate = false;
            _progressBar.DoubleValue = state.PercentComplete.Value;
            _percentLabel.StringValue = $"{state.PercentComplete.Value}%";
        }
        else
        {
            _percentLabel.StringValue = "...";
            _progressBar.Indeterminate = true;
            if (state.IsScanning)
            {
                _progressBar.StartAnimation(this);
            }
            else
            {
                _progressBar.StopAnimation(this);
            }
        }

        // Unreadable entries alone can be ordinary permissions, which the setting would not
        // fix, so the hint also needs macOS to have refused the access probe.
        _accessRow.Hidden = state.IsScanning || !state.HasUnreadableEntries || !FullDiskAccess.IsMissing();

        // Detail buttons follow the scan lifecycle here as well as on controller changes:
        // StartScan publishes scanning synchronously before the queued lock hop runs, and
        // Finish publishes idle together with the unlock, so refreshing here keeps More/Less
        // disabled for the whole scan and re-enabled exactly at the end.
        RefreshNav();
    }

    private void ShowActionFailure(string message)
    {
        if (!_disposed)
        {
            _statusLabel.StringValue = message;
            _statusLabel.ToolTip = message;
        }
    }

    private void OpenFullDiskAccessSettings()
    {
        if (!NSWorkspace.SharedWorkspace.OpenUrl(new NSUrl(FullDiskAccess.SettingsUrl)))
        {
            ShowActionFailure("Open System Settings > Privacy & Security > Full Disk Access.");
        }
    }

    private async void LoadVolumesAsync()
    {
        IReadOnlyList<ScannableVolume> volumes;
        try
        {
            volumes = await FileSystemScanner.GetReadyVolumesAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or System.Security.SecurityException
            or ArgumentException
            or NotSupportedException)
        {
            DispatchQueue.MainQueue.DispatchAsync(() =>
            {
                if (!_disposed)
                {
                    _statusLabel.StringValue = "Ready volumes could not be listed; enter a path instead.";
                }
            });
            return;
        }

        DispatchQueue.MainQueue.DispatchAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            _volumes.Clear();
            _volumes.AddRange(volumes);

            _volumePopup.RemoveAllItems();
            _volumePopup.AddItem("Ready volumes...");
            foreach (ScannableVolume volume in _volumes)
            {
                _volumePopup.AddItem(
                    $"{volume.Name}   {volume.Format}   {volume.DriveType}   " +
                    $"{SizeFormat.FormatBytes(volume.AvailableFreeSpace)} free of " +
                    $"{SizeFormat.FormatBytes(volume.TotalSize)}");
            }
        });
    }

    private void OnVolumeSelected()
    {
        if (_disposed || _coordinator.IsScanning)
        {
            return;
        }

        nint index = _volumePopup.IndexOfSelectedItem;
        if (index > 0 && index - 1 < _volumes.Count)
        {
            _pathField.StringValue = _volumes[(int)index - 1].RootDirectory;
        }
    }

    private void OnBrowse()
    {
        if (_disposed || _coordinator.IsScanning)
        {
            return;
        }

        var panel = NSOpenPanel.OpenPanel;
        panel.CanChooseFiles = false;
        panel.CanChooseDirectories = true;
        panel.AllowsMultipleSelection = false;
        panel.Title = "Folder to scan";

        // The panel only picks the path; scanning starts from the Scan button
        // or the path field, so the confirmation says Choose, not Scan.
        panel.Prompt = "Choose";

        string current = ScanCoordinator.ExpandHome(_pathField.StringValue);
        if (Directory.Exists(current))
        {
            panel.DirectoryUrl = NSUrl.FromFilename(current);
        }

        if ((NSModalResponse)panel.RunModal() == NSModalResponse.OK
            && panel.Urls is { Length: > 0 } urls
            && urls[0].Path is { Length: > 0 } path)
        {
            _pathField.StringValue = path;
        }
    }

    // ---- navigation, detail, filter ----

    /// <summary>
    /// Runs one history navigation and re-lays out the newly focused subtree.
    /// Layout only: navigation never rescans.
    /// </summary>
    private void Navigate(Func<bool> move)
    {
        if (_disposed)
        {
            return;
        }

        if (move())
        {
            _coordinator.Controller.Relayout(animate: true);
        }

        RefreshNav();
    }

    private void ChangeDetail(bool increase)
    {
        if (_disposed)
        {
            return;
        }

        // While a scan locks detail the controller reports no change without touching
        // state, so menu/button attempts during live previews safely do nothing here.
        bool changed = increase
            ? _coordinator.Controller.IncreaseDetail()
            : _coordinator.Controller.DecreaseDetail();

        if (changed)
        {
            _coordinator.Controller.Relayout(animate: true);
        }

        RefreshNav();
    }

    /// <summary>
    /// Layout-only space filters. Hiding a block reflows the map; the snapshot,
    /// scan counts and totals are preserved and nothing rescans.
    /// </summary>
    private void ApplySpaceVisibility()
    {
        if (_disposed)
        {
            return;
        }

        _coordinator.Controller.SetSpaceVisibility(
            _freeBox.State == NSCellStateValue.On,
            _unaccountedBox.State == NSCellStateValue.On);
        _coordinator.Controller.Relayout(animate: true);
        RefreshNav();
    }

    /// <summary>
    /// Applies the filter field text without blocking AppKit. The latest desired
    /// expression always wins: it is stored before requesting, so a Clear/Apply during
    /// running work deterministically supersedes it, and new scan snapshots
    /// auto-retry with this intent instead of asking for a manual re-apply.
    /// The single preparation coordinator owns the one background worker; the live
    /// controller is never touched from that worker.
    /// </summary>
    private void ApplyFilter()
    {
        if (_disposed)
        {
            return;
        }

        string normalized = TreemapController.NormalizeFileFilter(_filterField.StringValue);
        if (_filterError is null
            && string.Equals(normalized, _desiredFilter, StringComparison.Ordinal)
            && string.Equals(normalized, _coordinator.Controller.FilterPattern, StringComparison.Ordinal))
        {
            UpdateFilterInfo();
            RefreshNav();
            return;
        }

        _desiredFilter = normalized;
        _filterError = null;
        _filterInfoSnapshot = null;
        _filterInfoPattern = "\0";
        _filterInfoCount = -1;
        string pending = normalized.Length == 0
            ? "Clearing filter..."
            : $"Filtering for '{normalized}'...";
        _filterInfoLabel.StringValue = pending;
        _filterInfoLabel.ToolTip = pending;

        _preparer.Request(_coordinator.Publisher.Current, _desiredFilter);
        RefreshNav();
    }

    /// <summary>
    /// Adopts a current preparation: the source must still be the newest publication and
    /// the pattern must still be the latest desired expression. Anything stale is
    /// dropped and immediately re-requested with the newest snapshot and intent, so an
    /// active filter follows live previews and the latest Clear/Apply wins with no
    /// manual re-apply.
    /// </summary>
    private void OnDisplayReady(PreparedDisplay ready)
    {
        if (_disposed)
        {
            return;
        }

        if (!string.Equals(ready.NormalizedPattern, _desiredFilter, StringComparison.Ordinal)
            || !ReferenceEquals(_coordinator.Publisher.Current, ready.Source))
        {
            _preparer.Request(_coordinator.Publisher.Current, _desiredFilter);
            return;
        }

        if (!_coordinator.Controller.TryAdoptPreparedDisplay(
            ready.Source, ready.NormalizedPattern, ready.Display, ready.FileCount))
        {
            // Lost a race with a newer publish between the worker finish and this hop.
            _preparer.Request(_coordinator.Publisher.Current, _desiredFilter);
            return;
        }

        _filterError = null;
        bool patternChanged = _coordinator.Controller.ApplyFileFilter(ready.NormalizedPattern);

        // A user filter change animates; a live preview for the same expression settles
        // without restarting a running tween, so a scan publishing every few hundred
        // milliseconds does not keep the animation timer awake for the whole scan.
        _coordinator.Controller.Relayout(
            animate: patternChanged || !_coordinator.Controller.IsAnimating);

        UpdateFilterInfo();
        RefreshNav();
    }

    private void OnPrepareFailed(string message)
    {
        if (_disposed)
        {
            return;
        }

        // The map keeps the previous projection; only the message changes. The error
        // sticks until the next user edit or successful adoption, so a later layout
        // tick does not silently replace it with stale totals.
        _filterError = message;
        _filterInfoSnapshot = null;
        _filterInfoPattern = "\0";
        _filterInfoCount = -1;
        UpdateFilterInfo();
        RefreshNav();
    }

    private void ClearFilter()
    {
        if (_disposed)
        {
            return;
        }

        _filterField.StringValue = string.Empty;
        ApplyFilter();
    }

    /// <summary>
    /// Mirrors the filtered view onto the filter row: matching file count plus
    /// logical/allocated totals, or an explicit no-matches message. Empty while
    /// no filter is active; the scan status line stays separate. Cached by
    /// display projection reference and expression. While a new expression is still
    /// being prepared the pending intent is shown; a preparation failure sticks
    /// until the next user edit or successful adoption. Reads only the displayed
    /// (adopted) snapshot, never projecting inline.
    /// </summary>
    private void UpdateFilterInfo()
    {
        if (_disposed)
        {
            return;
        }

        if (_filterError is { Length: > 0 } failure)
        {
            string failed = _desiredFilter.Length == 0
                ? $"Preview failed: {failure}"
                : $"Filter failed: {failure}";
            if (!string.Equals(_filterInfoLabel.StringValue, failed, StringComparison.Ordinal))
            {
                _filterInfoLabel.StringValue = failed;
                _filterInfoLabel.ToolTip = failed;
            }

            return;
        }

        if (!string.Equals(_desiredFilter, _coordinator.Controller.FilterPattern, StringComparison.Ordinal))
        {
            string pending = _desiredFilter.Length == 0
                ? "Clearing filter..."
                : $"Filtering for '{_desiredFilter}'...";
            if (!string.Equals(_filterInfoLabel.StringValue, pending, StringComparison.Ordinal))
            {
                _filterInfoSnapshot = null;
                _filterInfoPattern = "\0";
                _filterInfoCount = -1;
                _filterInfoLabel.StringValue = pending;
                _filterInfoLabel.ToolTip = pending;
            }

            return;
        }

        string pattern = _coordinator.Controller.FilterPattern;
        if (pattern.Length == 0)
        {
            if (_filterInfoPattern.Length == 0
                && _filterInfoLabel.StringValue.Length == 0
                && _filterInfoSnapshot is null)
            {
                return;
            }

            _filterInfoSnapshot = null;
            _filterInfoPattern = string.Empty;
            _filterInfoCount = -1;
            _filterInfoLabel.StringValue = string.Empty;
            _filterInfoLabel.ToolTip = string.Empty;
            return;
        }

        TreemapSnapshot display = _coordinator.Controller.DisplaySnapshot;
        long count = _coordinator.Controller.DisplayFileCount;

        if (ReferenceEquals(display, _filterInfoSnapshot)
            && string.Equals(pattern, _filterInfoPattern, StringComparison.Ordinal)
            && count == _filterInfoCount)
        {
            return;
        }

        _filterInfoSnapshot = display;
        _filterInfoPattern = pattern;
        _filterInfoCount = count;

        string text = count == 0
            ? $"No files match '{pattern}'. Free/unaccounted blocks are hidden while filtering."
            : $"{count:N0} files match '{pattern}' - " +
              $"{SizeFormat.FormatBytes(display.Root.LogicalSize)} logical, " +
              $"{SizeFormat.FormatBytes(display.Root.PhysicalSize)} allocated. " +
              $"Free/unaccounted blocks are hidden while filtering.";
        _filterInfoLabel.StringValue = text;
        _filterInfoLabel.ToolTip = text;
    }

    private void OnControllerChanged(ChangeKind kind)
    {
        DispatchQueue.MainQueue.DispatchAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            // A new preview re-applies the filter in the controller, so the matching
            // totals change with it. Hover and selection never do.
            if ((kind & (ChangeKind.Layout | ChangeKind.Navigation)) != 0)
            {
                UpdateFilterInfo();
            }

            RefreshNav();
        });
    }

    /// <summary>
    /// Runs on whichever thread published. It only sets a flag and hops to the main
    /// queue once per burst; no UI is touched here.
    /// </summary>
    private void OnPublished()
    {
        Volatile.Write(ref _publishPending, 1);
        ScheduleSnapshotUpdate();
    }

    /// <summary>
    /// Hops a single preparation request to the main queue for a burst of publishes, so
    /// a scanner publishing many snapshots between two paints prepares the newest once.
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
    /// Consumes the newest snapshot with the latest desired filter expression. An active
    /// filter automatically follows live previews and the latest Clear/Apply wins; no
    /// manual re-apply is needed after a scan update.
    /// </summary>
    private void ApplyPendingSnapshot()
    {
        Interlocked.Exchange(ref _updateScheduled, 0);

        if (_disposed)
        {
            return;
        }

        if (Interlocked.Exchange(ref _publishPending, 0) == 0)
        {
            return;
        }

        _preparer.Request(_coordinator.Publisher.Current, _desiredFilter);
    }

    /// <summary>
    /// Mirrors controller state onto the action buttons: history buttons enable
    /// with entries, detail buttons disable at their depth limits and for the whole
    /// scan (default level 1 stays locked while <see cref="ScanCoordinator.IsScanning"/>
    /// or the controller lock is set), and the space boxes check with the layout filters.
    /// Navigation stays usable during scans; only detail-raising input is gated.
    /// </summary>
    private void RefreshNav()
    {
        if (_disposed)
        {
            return;
        }

        TreemapController controller = _coordinator.Controller;
        bool detailLocked = controller.IsDetailLocked || _coordinator.IsScanning;
        _backButton.Enabled = controller.CanGoBack;
        _forwardButton.Enabled = controller.CanGoForward;
        _upButton.Enabled = controller.CanGoUp;
        _homeButton.Enabled = controller.CanGoHome;
        _moreButton.Enabled = controller.CanIncreaseDetail && !detailLocked;
        _lessButton.Enabled = controller.CanDecreaseDetail && !detailLocked;

        _freeBox.State = controller.ShowFreeSpace ? NSCellStateValue.On : NSCellStateValue.Off;
        _unaccountedBox.State = controller.ShowUnknownSpace ? NSCellStateValue.On : NSCellStateValue.Off;
    }

    // ---- native layout diagnostics ----

    /// <summary>
    /// Captures control frames, displayed data, and status text for native integration
    /// checks. Call on the AppKit main thread after layout. Reads only the adopted
    /// display and does not dispatch work or simulate input. After disposal, returns
    /// an empty snapshot without touching native controls.
    /// </summary>
    internal MacLayoutSnapshot CaptureLayoutSnapshot()
    {
        if (_disposed || base.Window is not { } window || window.ContentView is not { } content)
        {
            return new MacLayoutSnapshot(
                IsDisposed: true,
                WindowFrame: CGRect.Empty,
                ContentFrame: CGRect.Empty,
                RootFrame: CGRect.Empty,
                PathRowFrame: CGRect.Empty,
                PathFieldFrame: CGRect.Empty,
                VolumePopupFrame: CGRect.Empty,
                FilterControlsFrame: CGRect.Empty,
                FilterFieldFrame: CGRect.Empty,
                FilterInfoFrame: CGRect.Empty,
                ActionRowFrame: CGRect.Empty,
                ScanButtonFrame: CGRect.Empty,
                CancelButtonFrame: CGRect.Empty,
                BackButtonFrame: CGRect.Empty,
                ForwardButtonFrame: CGRect.Empty,
                UpButtonFrame: CGRect.Empty,
                HomeButtonFrame: CGRect.Empty,
                MoreButtonFrame: CGRect.Empty,
                LessButtonFrame: CGRect.Empty,
                ScanEnabled: false,
                CancelEnabled: false,
                BackEnabled: false,
                ForwardEnabled: false,
                UpEnabled: false,
                HomeEnabled: false,
                MoreEnabled: false,
                LessEnabled: false,
                WindowCollectionBehavior: NSWindowCollectionBehavior.Default,
                WindowIsZoomed: false,
                TreemapFrame: CGRect.Empty,
                TreemapBounds: CGRect.Empty,
                ProgressRowFrame: CGRect.Empty,
                ProgressBarFrame: CGRect.Empty,
                StatusColumnFrame: CGRect.Empty,
                BackendLabelFrame: CGRect.Empty,
                ProgressLabelFrame: CGRect.Empty,
                StatusLabelFrame: CGRect.Empty,
                BackendText: string.Empty,
                BackendToolTip: string.Empty,
                ProgressText: string.Empty,
                ProgressToolTip: string.Empty,
                StatusText: string.Empty,
                StatusToolTip: string.Empty,
                FilterInfoText: string.Empty,
                FilterInfoToolTip: string.Empty,
                PathText: string.Empty,
                FilterText: string.Empty,
                DesiredFilter: string.Empty,
                DisplayedFilter: string.Empty,
                DisplayedFileCount: 0,
                DisplayedRootPath: string.Empty,
                DisplayedVersion: 0,
                DetailDepth: TreemapController.MinDetailDepth,
                CanIncreaseDetail: false,
                CanDecreaseDetail: false,
                ShowFreeSpace: false,
                ShowUnknownSpace: false,
                IsPreparedDisplayMode: false,
                IsAnimating: false,
                IsScanning: false,
                PercentComplete: null,
                CoordinatorBackend: string.Empty,
                CoordinatorProgress: string.Empty,
                CoordinatorStatus: string.Empty);
        }

        // Prepared-display getters return only the adopted display without walking
        // the tree inline, so these reads are cheap on the main thread.
        TreemapController controller = _coordinator.Controller;
        TreemapSnapshot display = controller.DisplaySnapshot;
        ScanUiState scanState = _coordinator.CurrentState;

        return new MacLayoutSnapshot(
            IsDisposed: false,
            WindowFrame: window.Frame,
            ContentFrame: content.Frame,
            RootFrame: _rootStack.Frame,
            PathRowFrame: _pathRow.Frame,
            PathFieldFrame: _pathField.Frame,
            VolumePopupFrame: _volumePopup.Frame,
            FilterControlsFrame: _filterControlsRow.Frame,
            FilterFieldFrame: _filterField.Frame,
            FilterInfoFrame: _filterInfoLabel.Frame,
            ActionRowFrame: _actionRow.Frame,
            ScanButtonFrame: _scanButton.Frame,
            CancelButtonFrame: _cancelButton.Frame,
            BackButtonFrame: _backButton.Frame,
            ForwardButtonFrame: _forwardButton.Frame,
            UpButtonFrame: _upButton.Frame,
            HomeButtonFrame: _homeButton.Frame,
            MoreButtonFrame: _moreButton.Frame,
            LessButtonFrame: _lessButton.Frame,
            ScanEnabled: _scanButton.Enabled,
            CancelEnabled: _cancelButton.Enabled,
            BackEnabled: _backButton.Enabled,
            ForwardEnabled: _forwardButton.Enabled,
            UpEnabled: _upButton.Enabled,
            HomeEnabled: _homeButton.Enabled,
            MoreEnabled: _moreButton.Enabled,
            LessEnabled: _lessButton.Enabled,
            WindowCollectionBehavior: window.CollectionBehavior,
            WindowIsZoomed: window.IsZoomed,
            TreemapFrame: _view.Frame,
            TreemapBounds: _view.Bounds,
            ProgressRowFrame: _progressRow.Frame,
            ProgressBarFrame: _progressBar.Frame,
            StatusColumnFrame: _statusColumn.Frame,
            BackendLabelFrame: _backendLabel.Frame,
            ProgressLabelFrame: _progressLabel.Frame,
            StatusLabelFrame: _statusLabel.Frame,
            BackendText: _backendLabel.StringValue,
            BackendToolTip: _backendLabel.ToolTip ?? string.Empty,
            ProgressText: _progressLabel.StringValue,
            ProgressToolTip: _progressLabel.ToolTip ?? string.Empty,
            StatusText: _statusLabel.StringValue,
            StatusToolTip: _statusLabel.ToolTip ?? string.Empty,
            FilterInfoText: _filterInfoLabel.StringValue,
            FilterInfoToolTip: _filterInfoLabel.ToolTip ?? string.Empty,
            PathText: _pathField.StringValue,
            FilterText: _filterField.StringValue,
            DesiredFilter: _desiredFilter,
            DisplayedFilter: controller.FilterPattern,
            DisplayedFileCount: controller.DisplayFileCount,
            DisplayedRootPath: display.RootPath ?? string.Empty,
            DisplayedVersion: display.Version,
            DetailDepth: controller.DetailDepth,
            CanIncreaseDetail: controller.CanIncreaseDetail,
            CanDecreaseDetail: controller.CanDecreaseDetail,
            ShowFreeSpace: controller.ShowFreeSpace,
            ShowUnknownSpace: controller.ShowUnknownSpace,
            IsPreparedDisplayMode: controller.IsPreparedDisplayMode,
            IsAnimating: controller.IsAnimating,
            IsScanning: _coordinator.IsScanning,
            PercentComplete: scanState.PercentComplete,
            CoordinatorBackend: scanState.BackendText,
            CoordinatorProgress: scanState.ProgressText,
            CoordinatorStatus: scanState.StatusText);
    }

    // ---- teardown ----

    private void OnWindowWillClose()
    {
        Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;

            _coordinator.StateChanged -= ApplyState;
            _view.ActionFailed -= ShowActionFailure;
            _coordinator.Controller.Changed -= OnControllerChanged;
            _coordinator.Publisher.Published -= OnPublished;
            _preparer.DisplayReady -= OnDisplayReady;
            _preparer.PrepareFailed -= OnPrepareFailed;

            // Cancel any running projection first so no completion can reach the
            // controls after this point; the worker observes cancellation promptly.
            _preparer.Dispose();
            _coordinator.Dispose();
            _view.Dispose();

            if (Window.Delegate is CloseHandler)
            {
                Window.Delegate = null;
            }
        }

        base.Dispose(disposing);
    }

    private sealed class CloseHandler(Action onClose) : NSWindowDelegate
    {
        public override void WillClose(NSNotification notification) => onClose();

        /// <summary>
        /// Allows the standard Option-click zoom to the AppKit standard frame
        /// (the screen's available frame when unimplemented). Returning false
        /// here would disable zoom entirely; the window's minimum size still
        /// constrains the resulting frame.
        /// </summary>
        public override bool ShouldZoom(NSWindow window, CGRect newFrame) => true;
    }
}

/// <summary>
/// Native layout and display state for integration checks. Frames use superview
/// coordinates; TreemapBounds uses the map view's own coordinates. Tooltips retain
/// the full status text when a label is truncated.
/// </summary>
internal sealed record MacLayoutSnapshot(
    bool IsDisposed,
    CGRect WindowFrame,
    CGRect ContentFrame,
    CGRect RootFrame,
    CGRect PathRowFrame,
    CGRect PathFieldFrame,
    CGRect VolumePopupFrame,
    CGRect FilterControlsFrame,
    CGRect FilterFieldFrame,
    CGRect FilterInfoFrame,
    CGRect ActionRowFrame,
    CGRect ScanButtonFrame,
    CGRect CancelButtonFrame,
    CGRect BackButtonFrame,
    CGRect ForwardButtonFrame,
    CGRect UpButtonFrame,
    CGRect HomeButtonFrame,
    CGRect MoreButtonFrame,
    CGRect LessButtonFrame,
    bool ScanEnabled,
    bool CancelEnabled,
    bool BackEnabled,
    bool ForwardEnabled,
    bool UpEnabled,
    bool HomeEnabled,
    bool MoreEnabled,
    bool LessEnabled,
    NSWindowCollectionBehavior WindowCollectionBehavior,
    bool WindowIsZoomed,
    CGRect TreemapFrame,
    CGRect TreemapBounds,
    CGRect ProgressRowFrame,
    CGRect ProgressBarFrame,
    CGRect StatusColumnFrame,
    CGRect BackendLabelFrame,
    CGRect ProgressLabelFrame,
    CGRect StatusLabelFrame,
    string BackendText,
    string BackendToolTip,
    string ProgressText,
    string ProgressToolTip,
    string StatusText,
    string StatusToolTip,
    string FilterInfoText,
    string FilterInfoToolTip,
    string PathText,
    string FilterText,
    string DesiredFilter,
    string DisplayedFilter,
    long DisplayedFileCount,
    string DisplayedRootPath,
    long DisplayedVersion,
    int DetailDepth,
    bool CanIncreaseDetail,
    bool CanDecreaseDetail,
    bool ShowFreeSpace,
    bool ShowUnknownSpace,
    bool IsPreparedDisplayMode,
    bool IsAnimating,
    bool IsScanning,
    int? PercentComplete,
    string CoordinatorBackend,
    string CoordinatorProgress,
    string CoordinatorStatus);
