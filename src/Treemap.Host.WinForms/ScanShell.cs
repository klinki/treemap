using System.Globalization;
using Treemap;
using Treemap.Scanning;
using Treemap.Scanning.Windows;

namespace Treemap.Host.WinForms;

/// <summary>
/// One scan as the shell asks for it. Production uses
/// <see cref="FileSystemScanner.ScanAsync"/>; tests substitute a stand-in.
/// </summary>
internal delegate Task<ScanResult> ScanRunner(
    string rootPath,
    SnapshotPublisher publisher,
    ScanOptions options,
    IProgress<ScanProgress> progress,
    CancellationToken cancellationToken);

/// <summary>
/// The window: a root to scan, the buttons that start and stop it, three lines of status,
/// and the treemap view the finished tree is published into.
/// </summary>
/// <remarks>
/// Scanning runs on a worker thread and every callback returns through the UI
/// synchronization context. Each start takes the next generation number and hands it to
/// that scan's callbacks, which drop anything from an older or finished one. Nothing is
/// published here: the scanner publishes intermediate previews as they arrive and a final
/// snapshot at the end, restoring the prior snapshot when a scan is cancelled or fails.
/// </remarks>
internal sealed class ScanShell : Form
{
    /// <summary>The id the scanner gives its own root, and so the placeholder's.</summary>
    private const int RootId = 1;

    /// <summary>Label width kept free on each side when wrapping the status lines.</summary>
    private const int StatusMargin = 16;

    /// <summary>The smallest window at 96 DPI; it leaves room for every control and the map.</summary>
    private static readonly Size LogicalMinimumSize = new(720, 480);

    private const int WmDpiChanged = 0x02E0;

    private static TreemapNode PlaceholderRoot()
        => TreemapNode.Create(RootId, "Nothing scanned yet", NodeKind.Folder, 0, 0, 0);

    private readonly SnapshotPublisher _publisher = new(PlaceholderRoot());
    private readonly TreemapForm _view;
    private readonly TextBox _pathBox = new();
    private readonly Button _browseButton = new() { Text = "Browse...", AutoSize = true };
    private readonly ComboBox _volumeBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
    private readonly Button _refreshButton = new() { Text = "Volumes", AutoSize = true };
    private readonly ComboBox _threadsBox = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ToolTip _toolTip = new();
    private readonly Button _scanButton = new() { Text = "Scan", AutoSize = true };
    private readonly Button _cancelButton = new() { Text = "Cancel", AutoSize = true, Enabled = false };
    private readonly Label _backendLabel = new() { AutoSize = true };
    private readonly Label _progressLabel = new() { AutoSize = true };
    private readonly Label _statusLabel = new() { AutoSize = true };
    private readonly ProgressBar _progressBar = new()
    {
        Dock = DockStyle.Fill,
        Minimum = 0,
        Maximum = 100,
        Value = 0,
        Style = ProgressBarStyle.Continuous,
        MarqueeAnimationSpeed = 30,
        Margin = new Padding(0, 0, 0, 0),
    };
    private readonly Label _percentLabel = new()
    {
        Dock = DockStyle.None,
        Anchor = AnchorStyles.Right,
        AutoSize = true,
        Text = "0%",
        TextAlign = ContentAlignment.MiddleRight,
        Margin = new Padding(8, 0, 0, 0),
    };
    // Size the row to its contents so the percentage fits larger fonts and DPI.
    private readonly TableLayoutPanel _progressRow = new()
    {
        Dock = DockStyle.Top,
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        Padding = new Padding(6, 2, 6, 2),
        ColumnCount = 2,
        RowCount = 1,
        GrowStyle = TableLayoutPanelGrowStyle.FixedSize,
    };

    private readonly Button _backButton = new() { Text = "Back", AutoSize = true, Enabled = false };
    private readonly Button _forwardButton = new() { Text = "Forward", AutoSize = true, Enabled = false };
    private readonly Button _upButton = new() { Text = "Up", AutoSize = true, Enabled = false };
    private readonly Button _homeButton = new() { Text = "Home", AutoSize = true, Enabled = false };
    private readonly Button _moreButton = new() { Text = "More detail", AutoSize = true };
    private readonly Button _lessButton = new() { Text = "Less detail", AutoSize = true, Enabled = false };
    private readonly CheckBox _freeBox = new() { Text = "Free space", Appearance = Appearance.Button, AutoSize = true };
    private readonly CheckBox _unaccountedBox = new() { Text = "Unaccounted space", Appearance = Appearance.Button, AutoSize = true };
    private readonly FlowLayoutPanel _filterRow = new()
    {
        Dock = DockStyle.Top,
        AutoSize = true,
        WrapContents = true,
        FlowDirection = FlowDirection.LeftToRight,
        Padding = new Padding(6, 0, 6, 4),
    };
    private readonly Label _filterLabel = new() { Text = "Filter:", AutoSize = true };
    private readonly TextBox _filterBox = new() { Width = 200, PlaceholderText = "e.g. *.mp4", MaxLength = 256 };
    private readonly Button _applyFilterButton = new() { Text = "Apply", AutoSize = true };
    private readonly Button _clearFilterButton = new() { Text = "Clear", AutoSize = true };
    private readonly Label _filterInfoLabel = new() { AutoSize = true };

    private bool _refreshingNav;

    /// <summary>One scanner for the shell, so node ids stay put across rescans.</summary>
    private readonly FileSystemScanner _scanner = new();

    private readonly ScanRunner _runner;
    private ScanOptions _options;
    private readonly Action<int>? _saveScanThreads;

    private readonly bool _useProductionScanner;
    private readonly bool _hasCustomProbe;
    private readonly ScanAccessProbe _accessProbe;
    private readonly ElevationCheck _isElevated;
    private readonly ElevationStarter _launcher;
    private readonly TrustedExeResolver _trustedExe;
    private readonly bool _isElevatedRetry;
    private readonly bool _elevationDisabled;

    private string? _startupPath;
    private CancellationTokenSource? _scanCts;
    private int _generation;
    private bool _disposed;

    /// <summary>
    /// The fallback reason already folded into the status line of the running scan, so
    /// a reason carried on every later tick is shown once instead of appended per tick.
    /// Reset for each scan; only the UI thread touches it.
    /// </summary>
    private string? _liveFallbackReason;

    // Filter summary cache: animation Layout ticks must not rebuild the same
    // count/totals strings repeatedly. Totals can only change with a new display
    // projection or a new expression.
    private TreemapSnapshot? _filterInfoSnapshot;
    private string _filterInfoPattern = "\0";
    private long _filterInfoCount = -1;

    internal ScanShell(
        ScanRunner? scanRunner = null,
        ScanOptions? scanOptions = null,
        string? startupPath = null,
        bool isElevatedRetry = false,
        bool disableElevation = false,
        ScanAccessProbe? accessProbe = null,
        ElevationCheck? elevationCheck = null,
        ElevationStarter? elevationLauncher = null,
        TrustedExeResolver? trustedExeResolver = null,
        int? scanThreads = null,
        Action<int>? saveScanThreads = null)
    {
        Text = "Treemap";
        ClientSize = new Size(1100, 680);

        // Only the primary display's scale is known yet, and the window may open on another
        // one. Its own minimum follows in OnHandleCreated.
        MinimumSize = LogicalMinimumSize;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = SystemColors.Control;

        _runner = scanRunner ?? RunScanner;
        _useProductionScanner = scanRunner is null;
        _hasCustomProbe = accessProbe is not null;
        _accessProbe = accessProbe ?? DefaultAccessProbe;
        _isElevated = elevationCheck ?? Elevation.IsProcessElevated;
        _launcher = elevationLauncher ?? ((exe, root, flag) => Elevation.StartElevated(exe, root, flag));
        _trustedExe = trustedExeResolver ?? Elevation.ResolveTrustedExePath;
        _isElevatedRetry = isElevatedRetry;
        _elevationDisabled = disableElevation;
        _options = scanOptions ?? ScanOptions.Default with
        {
            // The scanner throttles against this itself; a quarter second is often enough
            // for a label and cheap enough for a volume walk.
            ProgressInterval = TimeSpan.FromMilliseconds(250),

            // The desktop shows the scan as it arrives. Explicitly injected options
            // are left exactly as given so tests stay predictable.
            PublishIntermediateSnapshots = true,
        };

        if (scanThreads is >= 1 and <= ScanOptions.MaxParallelismHardLimit)
        {
            _options = _options with { MaxParallelism = scanThreads.Value };
        }

        _saveScanThreads = saveScanThreads;
        _startupPath = startupPath;
        _pathBox.Text = startupPath ?? string.Empty;

        _view = new TreemapForm(_publisher, ResolveName) { Dock = DockStyle.Fill };

        BuildLayout();

        _scanButton.Click += (_, _) => StartScan(_pathBox.Text);
        _cancelButton.Click += (_, _) => CancelScan();
        _browseButton.Click += OnBrowseClick;
        _refreshButton.Click += (_, _) => _ = LoadVolumesAsync();
        _volumeBox.SelectedIndexChanged += OnVolumeSelected;
        _threadsBox.SelectedIndexChanged += OnScanThreadsSelected;
        _pathBox.KeyDown += OnPathKeyDown;

        _backButton.Click += (_, _) => Navigate(() => _view.Controller.GoBack());
        _forwardButton.Click += (_, _) => Navigate(() => _view.Controller.GoForward());
        _upButton.Click += (_, _) => Navigate(() => _view.Controller.GoToParent());
        _homeButton.Click += (_, _) => Navigate(() => _view.Controller.GoToRoot());
        _moreButton.Click += (_, _) => ChangeDetail(increase: true);
        _lessButton.Click += (_, _) => ChangeDetail(increase: false);
        _freeBox.CheckedChanged += (_, _) => ApplySpaceVisibility();
        _unaccountedBox.CheckedChanged += (_, _) => ApplySpaceVisibility();
        _applyFilterButton.Click += (_, _) => ApplyFilter();
        _clearFilterButton.Click += (_, _) => ClearFilter();
        _filterBox.KeyDown += OnFilterKeyDown;

        _view.Controller.Changed += OnViewChanged;
        RefreshNav();
    }

    // ---- state the tests read ----

    internal SnapshotPublisher Publisher => _publisher;

    internal TreemapForm View => _view;

    internal bool IsScanning => _scanCts is not null;

    internal bool CanScan => _scanButton.Enabled;

    internal ComboBox ScanThreadsBox => _threadsBox;

    internal bool CanCancel => _cancelButton.Enabled;

    internal string BackendText => _backendLabel.Text;

    internal string ProgressText => _progressLabel.Text;

    internal string StatusText => _statusLabel.Text;

    internal Button BackButton => _backButton;

    internal Button ForwardButton => _forwardButton;

    internal Button UpButton => _upButton;

    internal Button HomeButton => _homeButton;

    internal Button MoreDetailButton => _moreButton;

    internal Button LessDetailButton => _lessButton;

    internal CheckBox FreeSpaceBox => _freeBox;

    internal CheckBox UnaccountedSpaceBox => _unaccountedBox;

    internal ProgressBar ProgressBarControl => _progressBar;

    internal Label PercentLabel => _percentLabel;

    internal string PercentText => _percentLabel.Text;

    internal Control ProgressRow => _progressRow;

    internal Control FilterRow => _filterRow;

    internal TextBox FilterBox => _filterBox;

    internal Button ApplyFilterButton => _applyFilterButton;

    internal Button ClearFilterButton => _clearFilterButton;

    internal Label FilterInfoLabel => _filterInfoLabel;

    internal string FilterInfoText => _filterInfoLabel.Text;

    // ---- layout ----

    private void BuildLayout()
    {
        _pathBox.Width = 320;
        _pathBox.Margin = new Padding(0, 3, 8, 0);
        _pathBox.PlaceholderText = "Folder or volume to scan";

        for (int threads = 1; threads <= ScanOptions.MaxParallelismHardLimit; threads++)
        {
            _threadsBox.Items.Add(threads == 1 ? "1 scan thread" : $"{threads} scan threads");
        }

        _threadsBox.SelectedIndex = _options.MaxParallelism - 1;
        _threadsBox.FontChanged += (_, _) => FitThreadsWidth();
        _threadsBox.DpiChangedAfterParent += (_, _) => FitThreadsWidth();
        FitThreadsWidth();
        _toolTip.SetToolTip(
            _threadsBox,
            "Folders read at once. Use 1 or 2 for a mechanical hard disk, 4 for an SSD.\n"
            + "The fast NTFS scan does not use this.");

        // Wrapping is what keeps Scan and Cancel reachable when the window is narrow:
        // otherwise they are the controls clipped away first.
        FlowLayoutPanel toolbar = new()
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            WrapContents = true,
            FlowDirection = FlowDirection.LeftToRight,
            Padding = new Padding(6, 4, 6, 4),
        };

        toolbar.Controls.Add(_pathBox);
        toolbar.Controls.Add(_browseButton);
        toolbar.Controls.Add(_volumeBox);
        toolbar.Controls.Add(_refreshButton);
        toolbar.Controls.Add(_threadsBox);
        toolbar.Controls.Add(_scanButton);
        toolbar.Controls.Add(_cancelButton);

        // Reference-style navigation and view controls: history, actual parent,
        // visible depth and the two independent space toggles. Compact buttons in
        // a wrapping row so they stay reachable when the window is narrow.
        FlowLayoutPanel navBar = new()
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            WrapContents = true,
            FlowDirection = FlowDirection.LeftToRight,
            Padding = new Padding(6, 0, 6, 4),
        };

        navBar.Controls.Add(_backButton);
        navBar.Controls.Add(_forwardButton);
        navBar.Controls.Add(_upButton);
        navBar.Controls.Add(_homeButton);
        navBar.Controls.Add(_moreButton);
        navBar.Controls.Add(_lessButton);
        navBar.Controls.Add(_freeBox);
        navBar.Controls.Add(_unaccountedBox);

        // Filename filter: typing alone changes nothing until Apply or Enter.
        // Applying recalculates folder sizes from matching files only - no disk
        // IO, no rescan - and the filtered view simply omits the volume-space
        // blocks regardless of the toggle boxes above. Clearing restores them.
        _filterRow.Controls.Add(_filterLabel);
        _filterRow.Controls.Add(_filterBox);
        _filterRow.Controls.Add(_applyFilterButton);
        _filterRow.Controls.Add(_clearFilterButton);
        _filterRow.Controls.Add(_filterInfoLabel);

        FlowLayoutPanel status = new()
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            WrapContents = false,
            FlowDirection = FlowDirection.TopDown,
            Padding = new Padding(6, 2, 6, 4),
        };

        status.Controls.Add(_backendLabel);
        status.Controls.Add(_progressLabel);
        status.Controls.Add(_statusLabel);

        // Added fill first: WinForms docks from the last child back, so the view is laid
        // out last and takes whatever the panels leave behind. The navigation bar
        // docks directly beneath the scan toolbar, the full-width progress row
        // (bar plus percentage) below those rows, and the filter row below it.
        _progressRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        _progressRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _progressRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _progressRow.Controls.Add(_progressBar, 0, 0);
        _progressRow.Controls.Add(_percentLabel, 1, 0);
        Controls.Add(_view);
        Controls.Add(_filterRow);
        Controls.Add(_progressRow);
        Controls.Add(navBar);
        Controls.Add(toolbar);
        Controls.Add(status);

        FitStatusWidth();
    }

    /// <summary>
    /// Caps the status labels at the client width so a long fallback reason wraps.
    /// Skipped once teardown has started, so a client-size shift while children are
    /// being torn down cannot re-enter layout on half-disposed controls.
    /// </summary>
    protected override void OnClientSizeChanged(EventArgs e)
    {
        base.OnClientSizeChanged(e);

        if (_disposed)
        {
            return;
        }

        FitStatusWidth();
    }

    /// <summary>
    /// The smallest window for a display. Controls grow with the scaling, so the window has
    /// to as well, or the wrapped toolbar leaves no room for the map. Never larger than the
    /// screen's working area.
    /// </summary>
    internal static Size MinimumSizeFor(int dpi, Size? workingArea)
    {
        int width = LogicalMinimumSize.Width * dpi / 96;
        int height = LogicalMinimumSize.Height * dpi / 96;

        return workingArea is { } area
            ? new Size(Math.Min(width, area.Width), Math.Min(height, area.Height))
            : new Size(width, height);
    }

    private void ApplyMinimumSize()
        => MinimumSize = MinimumSizeFor(DeviceDpi, Screen.FromHandle(Handle).WorkingArea.Size);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);

        Size before = Size;
        ApplyMinimumSize();

        // The window was centred at its default size, before the minimum enlarged it.
        if (Size != before)
        {
            CenterToScreen();
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg != WmDpiChanged)
        {
            base.WndProc(ref m);
            return;
        }

        // Windows suggests new bounds with this message. The old minimum would stop the
        // window shrinking to them, and WinForms may scale a minimum itself, so there is
        // none until the move is done.
        MinimumSize = Size.Empty;
        base.WndProc(ref m);
        ApplyMinimumSize();
    }

    private void FitStatusWidth()
    {
        if (_disposed)
        {
            return;
        }

        int width = Math.Max(120, ClientSize.Width - StatusMargin);

        _backendLabel.MaximumSize = new Size(width, 0);
        _progressLabel.MaximumSize = new Size(width, 0);
        _statusLabel.MaximumSize = new Size(width, 0);
        _filterInfoLabel.MaximumSize = new Size(width, 0);
    }

    // ---- filename filter ----

    private void OnFilterKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode != Keys.Enter)
        {
            return;
        }

        // Handled and suppressed: applying the filter must not ding.
        e.Handled = true;
        e.SuppressKeyPress = true;
        ApplyFilter();
    }

    /// <summary>
    /// Applies the filter box text to the current snapshot. Layout only: folder
    /// sizes are recalculated from matching files, the published tree is
    /// untouched, and nothing rescans. Blank or <c>*</c> clears the filter.
    /// </summary>
    internal void ApplyFilter()
    {
        if (_disposed)
        {
            return;
        }

        if (_view.Controller.ApplyFileFilter(_filterBox.Text))
        {
            _view.Controller.Relayout(animate: true);
        }

        UpdateFilterInfo();
        RefreshNav();
    }

    internal void ClearFilter()
    {
        if (_disposed)
        {
            return;
        }

        _filterBox.Text = string.Empty;
        ApplyFilter();
    }

    /// <summary>
    /// Mirrors the filtered view onto the filter row: matching file count plus
    /// logical/allocated totals, or an explicit no-matches message. Empty while
    /// no filter is active; the scan status line stays separate. Cached by
    /// display projection reference and expression, so animation Layout ticks
    /// do not rebuild the same strings.
    /// </summary>
    internal void UpdateFilterInfo()
    {
        if (_disposed)
        {
            return;
        }

        string pattern = _view.Controller.FilterPattern;
        if (pattern.Length == 0)
        {
            if (_filterInfoPattern.Length == 0
                && _filterInfoLabel.Text.Length == 0
                && _filterInfoSnapshot is null)
            {
                return;
            }

            _filterInfoSnapshot = null;
            _filterInfoPattern = string.Empty;
            _filterInfoCount = -1;
            _filterInfoLabel.Text = string.Empty;
            return;
        }

        TreemapSnapshot display = _view.Controller.DisplaySnapshot;
        long count = _view.Controller.DisplayFileCount;

        if (ReferenceEquals(display, _filterInfoSnapshot)
            && string.Equals(pattern, _filterInfoPattern, StringComparison.Ordinal)
            && count == _filterInfoCount)
        {
            return;
        }

        _filterInfoSnapshot = display;
        _filterInfoPattern = pattern;
        _filterInfoCount = count;

        if (count == 0)
        {
            _filterInfoLabel.Text = $"No files match '{pattern}'. Free/unaccounted blocks are hidden while filtering.";
            return;
        }

        _filterInfoLabel.Text =
            $"{count:N0} files match '{pattern}' - " +
            $"{SizeFormat.FormatBytes(display.Root.LogicalSize)} logical, " +
            $"{SizeFormat.FormatBytes(display.Root.PhysicalSize)} allocated. " +
            $"Free/unaccounted blocks are hidden while filtering.";
    }

    // ---- startup ----

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);

        // Split out so the startup path is reachable without a window.
        StartAfterShown();
    }

    /// <summary>
    /// The work that needs a real window: the volume list, and the scan an argument asked
    /// for. Starting here rather than in the constructor is what lets the first snapshot
    /// be posted to a view that exists.
    /// </summary>
    internal void StartAfterShown()
    {
        _ = LoadVolumesAsync();

        if (_startupPath is { Length: > 0 } path)
        {
            // Consumed, so a shown window that is shown again does not rescan it.
            _startupPath = null;
            StartScan(path);
        }
    }

    private async Task LoadVolumesAsync()
    {
        IReadOnlyList<ScannableVolume> volumes;

        try
        {
            volumes = await FileSystemScanner.GetReadyVolumesAsync();
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or System.Security.SecurityException
            or ArgumentException
            or NotSupportedException)
        {
            if (!_disposed)
            {
                _statusLabel.Text = "Ready volumes could not be listed; enter a path instead.";
            }

            return;
        }

        if (_disposed)
        {
            return;
        }

        _volumeBox.BeginUpdate();
        try
        {
            _volumeBox.Items.Clear();
            _volumeBox.Items.Add(VolumeChoice.Prompt);

            foreach (ScannableVolume volume in volumes)
            {
                _volumeBox.Items.Add(new VolumeChoice(volume));
            }

            _volumeBox.SelectedIndex = 0;
        }
        finally
        {
            _volumeBox.EndUpdate();
        }
    }

    private void OnVolumeSelected(object? sender, EventArgs e)
    {
        if (!IsScanning && _volumeBox.SelectedItem is VolumeChoice { Volume: { } volume })
        {
            _pathBox.Text = volume.RootDirectory;
        }
    }

    private void OnBrowseClick(object? sender, EventArgs e)
    {
        using FolderBrowserDialog dialog = new() { UseDescriptionForTitle = true, Description = "Folder to scan" };

        if (Directory.Exists(_pathBox.Text))
        {
            dialog.SelectedPath = _pathBox.Text;
        }

        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            _pathBox.Text = dialog.SelectedPath;
        }
    }

    private void OnPathKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode != Keys.Enter)
        {
            return;
        }

        e.SuppressKeyPress = true;
        StartScan(_pathBox.Text);
    }

    // ---- navigation and view ----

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
            _view.Controller.Relayout(animate: true);
        }

        RefreshNav();
    }

    private void ChangeDetail(bool increase)
    {
        if (_disposed)
        {
            return;
        }

        bool changed = increase
            ? _view.Controller.IncreaseDetail()
            : _view.Controller.DecreaseDetail();

        if (changed)
        {
            _view.Controller.Relayout(animate: true);
        }

        RefreshNav();
    }

    /// <summary>
    /// Layout-only space filters. Hiding a block reflows the map; the snapshot,
    /// scan counts and totals are preserved and nothing rescans.
    /// </summary>
    private void ApplySpaceVisibility()
    {
        if (_disposed || _refreshingNav)
        {
            return;
        }

        _view.Controller.SetSpaceVisibility(_freeBox.Checked, _unaccountedBox.Checked);
        _view.Controller.Relayout(animate: true);
        RefreshNav();
    }

    private void OnViewChanged(ChangeKind kind)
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
    }

    /// <summary>
    /// Mirrors controller state onto the toolbar: history buttons enable with
    /// entries, detail buttons disable at their depth limits, and the space
    /// boxes check with the layout filters.
    /// </summary>
    internal void RefreshNav()
    {
        if (_disposed)
        {
            return;
        }

        TreemapController controller = _view.Controller;
        _refreshingNav = true;
        try
        {
            _backButton.Enabled = controller.CanGoBack;
            _forwardButton.Enabled = controller.CanGoForward;
            _upButton.Enabled = controller.CanGoUp;
            _homeButton.Enabled = controller.CanGoHome;
            _moreButton.Enabled = controller.CanIncreaseDetail;
            _lessButton.Enabled = controller.CanDecreaseDetail;
            _freeBox.Checked = controller.ShowFreeSpace;
            _unaccountedBox.Checked = controller.ShowUnknownSpace;
        }
        finally
        {
            _refreshingNav = false;
        }
    }

    // ---- scanning ----

    private Task<ScanResult> RunScanner(
        string rootPath,
        SnapshotPublisher publisher,
        ScanOptions options,
        IProgress<ScanProgress> progress,
        CancellationToken cancellationToken)
        => _scanner.ScanAsync(rootPath, publisher, options, progress, cancellationToken);

    private static NtfsAccessResult DefaultAccessProbe(
        string rootPath,
        ScanOptions options,
        CancellationToken cancellationToken)
        => NtfsAccessProbe.Check(rootPath, options, cancellationToken);

    /// <summary>A drop-down does not size itself, so its text would be cut off at higher scaling.</summary>
    private void FitThreadsWidth()
    {
        int text = 0;
        foreach (object item in _threadsBox.Items)
        {
            text = Math.Max(text, TextRenderer.MeasureText(item.ToString(), _threadsBox.Font).Width);
        }

        // Room for the arrow button plus the borders and text margins around it.
        int chrome = SystemInformation.GetVerticalScrollBarWidthForDpi(_threadsBox.DeviceDpi)
            + _threadsBox.LogicalToDeviceUnits(10);
        _threadsBox.Width = text + chrome;
    }

    private void OnScanThreadsSelected(object? sender, EventArgs e)
    {
        int threads = _threadsBox.SelectedIndex + 1;
        _options = _options with { MaxParallelism = threads };
        _saveScanThreads?.Invoke(threads);
    }

    internal void StartScan(string? rootPath)
    {
        if (_disposed || IsScanning)
        {
            return;
        }

        string path = (rootPath ?? _pathBox.Text).Trim();

        if (path.Length == 0)
        {
            _statusLabel.Text = ScanStatusText.ChooseRoot;
            return;
        }

        _pathBox.Text = path;
        _ = RunScanAsync(path, ++_generation);
    }

    /// <summary>
    /// Runs one scan to its end. Every callback is gated on that scan still being the
    /// current one, so nothing reaches a control that has moved on or gone away.
    /// </summary>
    private async Task RunScanAsync(string rootPath, int generation)
    {
        CancellationTokenSource cts = new();
        ScanOptions options = _options;
        _scanCts = cts;

        SetBusy(true);
        _backendLabel.Text = ScanStatusText.ChoosingBackend;
        _progressLabel.Text = string.Empty;
        _statusLabel.Text = ScanStatusText.Scanning(rootPath);
        _liveFallbackReason = null;
        ResetProgressForNewScan();

        try
        {
            // A new scan starts from minimal detail: drop any temporary branch
            // expansion so the fresh map never inherits deep cells while the
            // toolbar still reports basic detail. Same-source previews keep
            // whatever is active after this point; only the scan boundary resets.
            // Inside the try so a fault here still reaches the cleanup below
            // instead of escaping the async runner with the controls stuck busy.
            if (_view.Controller.TemporaryExpandedNodeId >= 0
                && _view.Controller.ExpandNodeTemporarily(-1))
            {
                _view.Controller.Relayout(animate: false);
            }

            // Constructed on the UI thread, so Progress<T> captures the WinForms
            // synchronization context and delivers each report as a posted callback.
            IProgress<ScanProgress> progress = new Progress<ScanProgress>(tick => OnScanProgress(generation, tick));

            (bool relaunched, string? elevationNote) = await TryElevateAsync(rootPath, generation, cts);
            if (relaunched)
            {
                return;
            }

            // A probe failure that arrived after a cancel or a close must not start a
            // scan on a window that is gone or no longer wants one.
            cts.Token.ThrowIfCancellationRequested();
            if (!IsCurrent(generation))
            {
                throw new OperationCanceledException(cts.Token);
            }

            if (elevationNote is not null)
            {
                // Shown now, while the fallback begins, and retained after it finishes.
                _statusLabel.Text = elevationNote + " " + ScanStatusText.Scanning(rootPath);
            }

            // No scheduling token: a scan cancelled before it starts still runs and
            // throws from its own cancellation checks.
            ScanResult result = await Task.Run(
                () => _runner(rootPath, _publisher, options, progress, cts.Token),
                CancellationToken.None);

            if (IsCurrent(generation))
            {
                ShowResult(result);

                if (elevationNote is not null)
                {
                    _statusLabel.Text += " " + elevationNote;
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (IsCurrent(generation))
            {
                _backendLabel.Text = ScanStatusText.CancelledBackend;
                _progressLabel.Text = string.Empty;
                _statusLabel.Text = ScanStatusText.Cancelled;
                ResetProgressToZero();
            }
        }
        catch (OutOfMemoryException)
        {
            if (IsCurrent(generation))
            {
                _backendLabel.Text = ScanStatusText.NoBackend;
                _progressLabel.Text = string.Empty;
                _statusLabel.Text = ScanStatusText.OutOfMemory;
                ResetProgressToZero();
            }
        }
        catch (Exception exception)
        {
            if (IsCurrent(generation))
            {
                _backendLabel.Text = ScanStatusText.NoBackend;
                _progressLabel.Text = string.Empty;
                _statusLabel.Text = ScanStatusText.Failed(exception);
                ResetProgressToZero();
            }
        }
        finally
        {
            // Released only now, where the work has stopped: disposing a source whose
            // token a worker may still read turns a cancel into a crash. The bar is
            // deliberately untouched here: the outcome paths above already set it,
            // and a stale completion must not overwrite a newer scan's marquee.
            cts.Dispose();

            if (ReferenceEquals(_scanCts, cts))
            {
                _scanCts = null;

                // A disposed window has no controls to re-enable.
                if (!_disposed)
                {
                    SetBusy(false);
                }
            }
        }
    }

    /// <summary>
    /// True while <paramref name="generation"/> is still the running operation. A tick from
    /// a finished scan is dropped rather than re-filling a label that was cleared.
    /// </summary>
    private bool IsCurrent(int generation) => !_disposed && _scanCts is not null && generation == _generation;

    /// <summary>
    /// Probes raw NTFS access on a worker and relaunches elevated when it is denied.
    /// Returns true only after a successful launch, in which case the caller returns
    /// without scanning; the original window closes and the new process resumes the
    /// absolute root. A note explains a declined or failed launch before the regular
    /// fallback runs.
    /// </summary>
    private async Task<(bool relaunched, string? note)> TryElevateAsync(
        string rootPath,
        int generation,
        CancellationTokenSource cts)
    {
        if (_elevationDisabled || _isElevatedRetry)
        {
            return (false, null);
        }

        if (_options.Backend == ScanBackendPreference.Portable)
        {
            return (false, null);
        }

        if (!_useProductionScanner && !_hasCustomProbe)
        {
            return (false, null);
        }

        NtfsAccessResult access;
        try
        {
            access = await Task.Run(() => _accessProbe(rootPath, _options, cts.Token), CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A probe failure is an ordinary fallback, but only while the scan still
            // wants one: a cancel or close that landed first must win over the fallback.
            cts.Token.ThrowIfCancellationRequested();
            if (!IsCurrent(generation) || _disposed)
            {
                throw new OperationCanceledException(cts.Token);
            }

            return (false, null);
        }

        if (!IsCurrent(generation) || cts.IsCancellationRequested)
        {
            throw new OperationCanceledException(cts.Token);
        }

        if (access.Access != NtfsRawAccess.Denied)
        {
            return (false, null);
        }

        bool elevated;
        try
        {
            elevated = _isElevated();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            elevated = false;
        }

        if (elevated)
        {
            return (false, null);
        }

        string absolute;
        try
        {
            absolute = Path.GetFullPath(rootPath);
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException
            or System.Security.SecurityException)
        {
            return (false, null);
        }

        if (!IsCurrent(generation) || cts.IsCancellationRequested || _disposed)
        {
            throw new OperationCanceledException(cts.Token);
        }

        string? exe;
        try
        {
            exe = _trustedExe();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            exe = null;
        }

        if (exe is null)
        {
            return (false, "Elevation was unavailable; running without elevation.");
        }

        if (!IsCurrent(generation) || cts.IsCancellationRequested || _disposed)
        {
            throw new OperationCanceledException(cts.Token);
        }

        bool started;
        try
        {
            started = _launcher(exe, absolute, Elevation.ElevatedRetryFlag);
        }
        catch (System.ComponentModel.Win32Exception exception) when (exception.NativeErrorCode == Elevation.UacDeclined)
        {
            return (false, "Elevation was declined; running without elevation.");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return (false, $"Elevation failed ({exception.Message}); running without elevation.");
        }

        if (!started)
        {
            return (false, "Elevation failed to start; running without elevation.");
        }

        if (!_disposed && IsCurrent(generation))
        {
            Close();
        }

        return (true, null);
    }

    private void OnScanProgress(int generation, ScanProgress tick)
    {
        if (!IsCurrent(generation))
        {
            return;
        }

        // The scanner announces its backend on its ticks, so the label moves off
        // "choosing" as soon as the attempt begins, and a mid-scan fallback shows
        // here at the transition rather than only in the finished status line.
        if (tick.ActiveBackend.HasValue)
        {
            _backendLabel.Text = ScanStatusText.Backend(tick.ActiveBackend.Value, tick.FallbackFrom);
        }

        if (!string.IsNullOrEmpty(tick.FallbackReason)
            && !string.Equals(_liveFallbackReason, tick.FallbackReason, StringComparison.Ordinal))
        {
            _liveFallbackReason = tick.FallbackReason;
            _statusLabel.Text += ScanStatusText.FellBack(tick.FallbackReason);
        }

        // Determinate only while the scan reports a discovery estimate;
        // otherwise the bar runs marquee for the whole active scan.
        // The percentage label always matches the bar: a whole value while
        // determinate, an honest placeholder while the estimate is unknown.
        if (ScanStatusText.DisplayPercent(tick) is { } percent)
        {
            _progressBar.Style = ProgressBarStyle.Continuous;
            _progressBar.Value = percent;
            _percentLabel.Text = $"{percent}%";
        }
        else
        {
            _progressBar.Style = ProgressBarStyle.Marquee;
            _percentLabel.Text = "...";
        }

        _progressLabel.Text =
            $"{ScanStatusText.DescribePhase(tick.Phase)} - {tick.EntriesScanned:N0} entries, {SizeFormat.FormatBytes(tick.BytesScanned)}{DescribeMftTraversal(tick)}";
    }

    /// <summary>
    /// Native table position for the current pass, with its approximate remaining time.
    /// Shown only on table-walk ticks that carry it; building, publishing, finished and
    /// portable ticks carry none, so no stale estimate lingers. The byte span is traversal
    /// work through the table (vacant slots included), not file bytes or I/O bytes.
    /// </summary>
    internal static string DescribeMftTraversal(ScanProgress tick)
    {
        if (tick.MftTotalBytes is null || tick.MftBytesScanned is null)
        {
            return string.Empty;
        }

        if (tick.Phase != ScanPhase.IndexingFolders && tick.Phase != ScanPhase.Enumerating)
        {
            return string.Empty;
        }

        long scanned = Math.Clamp(tick.MftBytesScanned.Value, 0, Math.Max(0, tick.MftTotalBytes.Value));
        string text = $", MFT table {SizeFormat.FormatBytes(scanned)} of {SizeFormat.FormatBytes(tick.MftTotalBytes.Value)}";

        if (tick.EstimatedRemainingTime is { } remaining && remaining >= TimeSpan.Zero)
        {
            text += $", about {FormatRemaining(remaining)} left in this pass";
        }

        return text;
    }

    /// <summary>Coarse remaining time: whole seconds, minutes or hours, never false precision.</summary>
    internal static string FormatRemaining(TimeSpan remaining)
    {
        if (remaining < TimeSpan.FromMinutes(1))
        {
            return $"{Math.Max(1, (int)Math.Round(remaining.TotalSeconds, MidpointRounding.AwayFromZero))}s";
        }

        if (remaining < TimeSpan.FromHours(1))
        {
            double minutes = remaining.TotalMinutes;
            long whole = (long)Math.Round(minutes, MidpointRounding.AwayFromZero);
            return $"{Math.Max(1, whole)}m";
        }

        double hours = remaining.TotalHours;
        long wholeHours = (long)Math.Round(hours, MidpointRounding.AwayFromZero);
        return $"{Math.Max(1, wholeHours)}h";
    }

    /// <summary>
    /// Marquee from zero: nothing is known until the first estimate, and the
    /// prior run's 100 must not sit in the model beneath the new animation.
    /// </summary>
    private void ResetProgressForNewScan()
    {
        _progressBar.Style = ProgressBarStyle.Continuous;
        _progressBar.Value = 0;
        _percentLabel.Text = "0%";
        _progressBar.Style = ProgressBarStyle.Marquee;
    }

    /// <summary>Stops the bar at zero. Only non-success outcomes come here.</summary>
    private void ResetProgressToZero()
    {
        _progressBar.Style = ProgressBarStyle.Continuous;
        _progressBar.Value = 0;
        _percentLabel.Text = "0%";
    }

    /// <summary>Stops the bar at full. Only an accepted finish comes here.</summary>
    private void SetProgressComplete()
    {
        _progressBar.Style = ProgressBarStyle.Continuous;
        _progressBar.Value = 100;
        _percentLabel.Text = "100%";
    }

    /// <summary>
    /// Reports what the scan produced: which backend answered, why a faster one was
    /// abandoned, and how much is missing. Counts, not paths.
    /// </summary>
    private void ShowResult(ScanResult result)
    {
        _backendLabel.Text = ScanStatusText.Backend(result.Backend, result.FallbackFrom);
        _progressLabel.Text = string.Empty;

        // An accepted finish owns the bar at full, consistently with
        // ScanProgress.Finished: complete or incomplete, the scan ran to its
        // end, so the bar stops at 100. The incomplete warning and the residual
        // unaccounted block stay in the status line and the map. Only
        // cancellation and failure reset to zero, in their own handlers.
        SetProgressComplete();

        UpdateFilterInfo();

        _statusLabel.Text = ScanStatusText.Finished(result, $", {SizeFormat.FormatBytes(result.TotalLogicalSize)}.");
    }

    /// <summary>Asks the running scan to stop. It does not wait for it.</summary>
    internal void CancelScan()
    {
        if (_disposed || _scanCts is not { } cts)
        {
            return;
        }

        _statusLabel.Text = ScanStatusText.Cancelling;
        RequestCancel(cts);
    }

    private void SetBusy(bool busy)
    {
        // Readonly rather than disabled: the text stays legible and copyable, and
        // nothing can change what is being scanned underneath it.
        _pathBox.ReadOnly = busy;

        _browseButton.Enabled = !busy;
        _volumeBox.Enabled = !busy;
        _refreshButton.Enabled = !busy;
        _threadsBox.Enabled = !busy;
        _scanButton.Enabled = !busy;
        _cancelButton.Enabled = busy;
    }

    // ---- teardown ----

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Closing asks and carries on: a window that waits for a volume walk looks hung.
        RequestCancel(_scanCts);
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _view.Controller.Changed -= OnViewChanged;
            RequestCancel(_scanCts);
            _toolTip.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <summary>
    /// Cancellation only requests; the scan's own continuation disposes the source.
    /// </summary>
    private static void RequestCancel(CancellationTokenSource? source)
    {
        if (source is null)
        {
            return;
        }

        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The scan ended between the check and the call.
        }
    }

    // ---- helpers ----

    /// <summary>
    /// Cell label text, read out of the current snapshot, so no side table has to be
    /// kept in step with what was published.
    /// </summary>
    private string ResolveName(int id)
        => _publisher.Current.TryGetNode(id, out TreemapNode node)
            ? node.Name
            : id.ToString(CultureInfo.InvariantCulture);

    /// <summary>One entry in the volume picker, or the prompt above the list.</summary>
    private sealed record VolumeChoice(ScannableVolume? Volume)
    {
        public static VolumeChoice Prompt { get; } = new(Volume: null);

        public override string ToString()
            => Volume is { } volume
                ? $"{volume.Name}   {volume.Format}   {volume.DriveType}   " +
                  $"{SizeFormat.FormatBytes(volume.AvailableFreeSpace)} free of {SizeFormat.FormatBytes(volume.TotalSize)}"
                : "Ready volumes...";
    }
}
