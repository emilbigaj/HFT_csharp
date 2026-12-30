using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Data;
using Execution;
using Provider;
using Tools;

namespace Widget;


/// One instrument's risk-limit grid row: the principal's limits, working risk and position for it. Refreshed on the widget's
/// refresh timer thread; cold path.
public sealed class WidgetRiskLimit : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private readonly Instrument _instrument;
    private RiskLimit _riskLimit;
    private WorkingRisk _workingRisk;
    private int _positionQuantity;

    public string Symbol => _instrument.Symbol;
    public string ShortSymbol => _instrument.ShortSymbol;
    public int InstrumentId => _instrument.InstrumentId;
    public string RiskLimitFileName => _instrument.Symbol + ".risklimit";

    public int PositionQuantity => _positionQuantity;
    public int MaxOrderQuantity => _riskLimit.MaxOrderQuantity;
    public int MaxPositionQuantity => _riskLimit.MaxPositionQuantity;
    public int MaxFillsPerSession => _riskLimit.MaxFillsPerSession;

    public int LongQuantityAllowance => _riskLimit.GetLongQuantityAllowance(in _workingRisk);
    public int ShortQuantityAllowance => _riskLimit.GetShortQuantityAllowance(in _workingRisk);

    public int FillsThisSession => _workingRisk.FillsThisSession;
    public int WorstWorkingLongQuantity => _workingRisk.WorstWorkingLongQuantity;
    public int WorstWorkingLongPosition => _positionQuantity + _workingRisk.WorstWorkingLongQuantity;     // the position if every working buy filled
    public int WorstWorkingShortQuantity => _workingRisk.WorstWorkingShortQuantity;
    public int WorstWorkingShortPosition => _positionQuantity + _workingRisk.WorstWorkingShortQuantity;   // the position if every working sell filled
    public int WorstWorkingFills => _workingRisk.WorstWorkingFills;
    public int WorstWorkingFillsThisSession => _workingRisk.FillsThisSession + _workingRisk.WorstWorkingFills;   // the session's fills if every working algo lot filled

    public string Timestamp => _riskLimit.Timestamp == Tools.Timestamp.MinValue ? "—" : _riskLimit.Timestamp.ToString("yyyy-MM-dd HH:mm:ss");

    public WidgetRiskLimit(Instrument instrument) => _instrument = instrument;

    /// Takes the instrument's latest limits, working risk and position and re-evaluates every binding.
    public void Refresh(in RiskLimit riskLimit, in WorkingRisk workingRisk, int positionQuantity)
    {
        _riskLimit = riskLimit;
        _workingRisk = workingRisk;
        _positionQuantity = positionQuantity;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));   // null: every property
    }
}


/// One instrument's waiting risk-limit request in the Requests tab: only the limits asked for, the Limits tab shows the limits now.
/// Refreshed on the widget's refresh timer thread; cold path.
public sealed class WidgetRiskLimitRequest : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private readonly Instrument _instrument;

    public RiskLimitRequest RiskLimitRequest { get; private set; }   // the request as last shown, which an answer copies

    public string Symbol => _instrument.Symbol;
    public string ShortSymbol => _instrument.ShortSymbol;
    public int InstrumentId => _instrument.InstrumentId;

    public int MaxOrderQuantity => RiskLimitRequest.RiskLimit.MaxOrderQuantity;
    public int MaxPositionQuantity => RiskLimitRequest.RiskLimit.MaxPositionQuantity;
    public int MaxFillsPerSession => RiskLimitRequest.RiskLimit.MaxFillsPerSession;

    public string RequestTimestamp => RiskLimitRequest.RiskLimit.Timestamp.ToString("yyyy-MM-dd HH:mm:ss");

    public WidgetRiskLimitRequest(Instrument instrument) => _instrument = instrument;

    /// Takes the instrument's waiting request and re-evaluates every binding.
    public void Refresh(in RiskLimitRequest riskLimitRequest)
    {
        RiskLimitRequest = riskLimitRequest;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));   // null: every property
    }
}


/// The Risk Limits widget's saved state: each tab's columns. Columns keeps the name a Limits-only widget saved it under, so an older layout keeps its columns. Cold path: a workspace's save and load.
[RegisterJson]
public sealed class RiskLimitsWidgetState
{
    public List<DataGridColumnState> Columns { get; set; } = new();          // the Limits tab's
    public List<DataGridColumnState> RequestColumns { get; set; } = new();   // the Requests tab's
}


/// Lists the principal's risk limits for each instrument allocated in the workspace's principal in its Limits tab, and their waiting
/// risk-limit requests in its Requests tab, refreshed every 250 ms: a server workspace's are the firm's, a strategy workspace's the
/// strategy's own. The Requests tab, a server workspace's only, shows a red "!" while a request waits and Limits is shown. The
/// right-click menu toggles columns on a header, edits or requests the limits on a Limits row, and anywhere on Limits imports
/// .risklimit files matched to the rows by symbol: requests in a server workspace, edits applied at once in a strategy workspace. A
/// request row's ✅ or ❌ answers it, the buttons above answer every row shown; the server clears an answered request, so it leaves the
/// grid (see Spec.md "Risk limit requests"). UI thread and the refresh timer's thread; cold path.
public sealed partial class RiskLimitsWidget : UserControl, IWidget, IDisposable
{
    private readonly WorkspaceContext _context;
    private readonly WidgetRefreshTimer _refreshTimer;

    private readonly Dictionary<int, WidgetRiskLimit> _rowsByInstrumentId = new();                 // refresh timer thread only
    private readonly Dictionary<int, WidgetRiskLimitRequest> _requestRowsByInstrumentId = new();   // refresh timer thread only
    public ObservableCollection<WidgetRiskLimit> Rows { get; } = new();
    public ObservableCollection<WidgetRiskLimitRequest> RequestRows { get; } = new();

    public string Title { get; private set; } = "Risk Limits";
    public double DefaultWidth => 820;
    public double DefaultHeight => 320;

    private Avalonia.Point _lastPointerPosition;

    public RiskLimitsWidget()
    {
        _context = null!;
        _refreshTimer = null!;
        InitializeComponent();
        DataContext = this;
        Title = "Risk Limits (Design)";
    }

    public RiskLimitsWidget(WorkspaceContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        InitializeComponent();
        DataContext = this;
        RiskLimitsGrid.ItemsSource = Rows;
        RiskLimitRequestsGrid.ItemsSource = RequestRows;
        RequestsTabItem.IsVisible = IsServerWorkspace;

        // Why one position for both grids: only the shown tab's grid gets the pointer
        RiskLimitsGrid.PointerMoved += (_, pointerEventArgs) => _lastPointerPosition = pointerEventArgs.GetPosition(RiskLimitsGrid);
        RiskLimitRequestsGrid.PointerMoved += (_, pointerEventArgs) => _lastPointerPosition = pointerEventArgs.GetPosition(RiskLimitRequestsGrid);
        // Why on the grid: a row's ✓ and ✗ live in a cell template, and their clicks bubble up here
        RiskLimitRequestsGrid.AddHandler(Button.ClickEvent, OnRowButtonClick);

        _refreshTimer = new WidgetRefreshTimer(nameof(RiskLimitsWidget), 250, Refresh);
    }

    // Requests are for the firm's limits only: a strategy workspace edits its strategy's own at once (see Spec.md "Risk limit requests").
    private bool IsServerWorkspace => _context.Primary is ServerContext;

    // The import's menu item and dialog title: what a picked file becomes here.
    private string ImportName => IsServerWorkspace ? "Import Requests" : "Import Risk Limits";

    // The principal's own rows, as its RiskLayer checks them: the firm's limit against the firm's exposure, or a strategy's against its own.
    private RiskLimit GetRiskLimit(int instrumentId) => _context.Primary.GetRiskLimit(instrumentId).Read();

    private WorkingRisk GetWorkingRisk(int instrumentId) => _context.Primary.GetWorkingRisk(instrumentId).Read();

    private int GetPositionQuantity(int instrumentId) => _context.Primary.GetPositionHeader(instrumentId).Read().Quantity;

    /// Refreshes each allocated outright's row in place, and its request row while a request waits, creating each on first sight,
    /// and posts the active rows to the grids. A spread has no row.
    private void Refresh()
    {
        // Step 1: each allocated instrument's row, and its request row while its request waits
        List<WidgetRiskLimit> activeRows = new(_rowsByInstrumentId.Count);
        List<WidgetRiskLimitRequest> activeRequestRows = new(_requestRowsByInstrumentId.Count);
        foreach (int instrumentId in _context.Primary.PositionInstrumentIds)
        {
            _rowsByInstrumentId.TryGetValue(instrumentId, out WidgetRiskLimit? widgetRiskLimit);
            // Why the catch: an instrument not fully ready yet gets its rows, or their new values, on a later pass
            try
            {
                if (_context.Primary.GetInstrument(instrumentId).IsLegged)
                    continue;   // Why: a spread's own limits are never read: its legs' are
                RiskLimit riskLimit = GetRiskLimit(instrumentId);
                WorkingRisk workingRisk = GetWorkingRisk(instrumentId);
                int positionQuantity = GetPositionQuantity(instrumentId);
                if (widgetRiskLimit == null)
                {
                    widgetRiskLimit = new WidgetRiskLimit(_context.Primary.GetInstrument(instrumentId));
                    _rowsByInstrumentId[instrumentId] = widgetRiskLimit;
                }
                widgetRiskLimit.Refresh(in riskLimit, in workingRisk, positionQuantity);

                RiskLimitRequest riskLimitRequest = IsServerWorkspace ? _context.Primary.GetRiskLimitRequest(_context.Primary.GetPositionId(instrumentId)).Read() : new RiskLimitRequest();
                if (riskLimitRequest.State == RiskLimitRequestState.Requested)
                {
                    if (!_requestRowsByInstrumentId.TryGetValue(instrumentId, out WidgetRiskLimitRequest? widgetRiskLimitRequest))
                    {
                        widgetRiskLimitRequest = new WidgetRiskLimitRequest(_context.Primary.GetInstrument(instrumentId));
                        _requestRowsByInstrumentId[instrumentId] = widgetRiskLimitRequest;
                    }
                    widgetRiskLimitRequest.Refresh(in riskLimitRequest);
                    activeRequestRows.Add(widgetRiskLimitRequest);
                }
            }
            catch { }
            if (widgetRiskLimit != null)
                activeRows.Add(widgetRiskLimit);
        }

        // Step 2: the grids show exactly the active rows, and the Requests tab its "!" while one waits unseen
        Dispatcher.UIThread.Post(() =>
        {
            if (_refreshTimer.IsDisposed)
                return;
            Rows.ReconcileRows(activeRows);
            RequestRows.ReconcileRows(activeRequestRows);
            bool isLimitsTabShown = RiskLimitsTabControl.SelectedIndex == 0;
            RequestsWaitingText.IsVisible = RequestRows.Count > 0 && isLimitsTabShown;
        });
    }

    /// A request row's ✓ or ✗: answers that row's request.
    private void OnRowButtonClick(object? sender, RoutedEventArgs e)
    {
        if (e.Source is not Button { DataContext: WidgetRiskLimitRequest widgetRiskLimitRequest } button)
            return;
        RiskLimitRequestState state = button.Tag is "Approved" ? RiskLimitRequestState.Approved : RiskLimitRequestState.Denied;
        SendAnswers([widgetRiskLimitRequest], state);
    }

    private void OnApproveAllClick(object? sender, RoutedEventArgs e) => SendAnswers(new List<WidgetRiskLimitRequest>(RequestRows), RiskLimitRequestState.Approved);

    private void OnDenyAllClick(object? sender, RoutedEventArgs e) => SendAnswers(new List<WidgetRiskLimitRequest>(RequestRows), RiskLimitRequestState.Denied);

    /// Sends this answer to each row's request as last shown, on the instrument's execution channel; logs a failure.
    private void SendAnswers(List<WidgetRiskLimitRequest> widgetRiskLimitRequests, RiskLimitRequestState state)
    {
        // Why the catch: a failed answer must not take down the GUI; it is logged and the request stays waiting
        try
        {
            foreach (WidgetRiskLimitRequest widgetRiskLimitRequest in widgetRiskLimitRequests)
            {
                RiskLimitRequest answer = widgetRiskLimitRequest.RiskLimitRequest.NewAnswer(state, _context.NewOrderId(widgetRiskLimitRequest.InstrumentId));
                _context.Manual.OnRiskLimitRequest(in answer);
            }
        }
        catch (Exception exception)
        {
            Console.WriteLine($"RiskLimitsWidget.SendAnswers: {exception.Message}");
        }
    }

    /// Fills the shown grid's right-click menu: column toggles on a header, on a Limits row its edit and request, and anywhere
    /// else on Limits the import of .risklimit files.
    private void OnContextMenuOpened(object? sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu contextMenu)
            return;
        contextMenu.Items.Clear();

        // Step 1: a header lists the columns to toggle
        DataGrid shownDataGrid = RiskLimitsTabControl.SelectedIndex == 0 ? RiskLimitsGrid : RiskLimitRequestsGrid;
        DataGridHit dataGridHit = shownDataGrid.GetDataGridHit(_lastPointerPosition);
        if (dataGridHit.IsColumnHeader)
        {
            contextMenu.AddColumnVisibilityMenuItems(shownDataGrid);
            return;
        }

        // Step 2: a row names its instrument and edits its limits
        if (dataGridHit.RowItem is WidgetRiskLimit widgetRiskLimit)
        {
            contextMenu.Items.Add(WidgetMenus.NewTitleMenuItem(widgetRiskLimit.ShortSymbol));
            contextMenu.Items.Add(new Separator());
            contextMenu.Items.Add(WidgetMenus.NewMenuItem("Edit RiskLimit", "✏️", async () => await EditRiskLimit(widgetRiskLimit, isRequest: false)));
            if (IsServerWorkspace)
                contextMenu.Items.Add(WidgetMenus.NewMenuItem("Request RiskLimit", "✉️", async () => await EditRiskLimit(widgetRiskLimit, isRequest: true)));
            contextMenu.Items.Add(new Separator());
        }

        // Step 3: anywhere on Limits, a request or an edit per picked .risklimit file
        if (shownDataGrid == RiskLimitsGrid)
        {
            MenuItem importRiskLimitsMenuItem = new() { Header = ImportName, Icon = WidgetMenus.NewEmojiIcon("📥") };
            importRiskLimitsMenuItem.Items.Add(WidgetMenus.NewMenuItem("Files…", "📄", async () => await ImportRiskLimits(isFolder: false)));
            importRiskLimitsMenuItem.Items.Add(WidgetMenus.NewMenuItem("Folder…", "📁", async () => await ImportRiskLimits(isFolder: true)));
            contextMenu.Items.Add(importRiskLimitsMenuItem);
        }
    }

    private static readonly FilePickerFileType[] s_riskLimitFileTypes = [new("Risk limit files") { Patterns = ["*.risklimit"] }];

    /// Requests the limits in each picked .risklimit file, or each one directly in the picked folder, whose file name is a Limits
    /// row's symbol, and skips the rest; a strategy workspace applies them at once instead (see Spec.md "Risk limit requests"). Logs a failure.
    private async Task ImportRiskLimits(bool isFolder)
    {
        // Why the catch: a bad file must not take down the GUI; it is logged and the files after it are not sent
        try
        {
            // Step 1: the picked files
            if (TopLevel.GetTopLevel(this) is not Window window)
                return;
            List<string> riskLimitPaths = await PickRiskLimitPaths(window.StorageProvider, isFolder);

            // Step 2: a request or an edit per file whose symbol is a row, with the limits on its last line, as the server loads it
            foreach (string riskLimitPath in riskLimitPaths)
            {
                bool isRow = TryGetRow(Path.GetFileNameWithoutExtension(riskLimitPath), out WidgetRiskLimit? widgetRiskLimit);
                string? riskLimitLine = Tools.Tools.ReadLastLine(riskLimitPath);
                if (!isRow || riskLimitLine == null)
                    continue;
                RiskLimit riskLimit = Json.Deserialize<RiskLimit>(riskLimitLine);
                SendRiskLimit(ControlRiskLimit.FromRiskLimit(in riskLimit, _context.NewOrderId(widgetRiskLimit!.InstrumentId)), widgetRiskLimit.InstrumentId, isRequest: IsServerWorkspace);
            }
        }
        catch (Exception exception)
        {
            Console.WriteLine($"RiskLimitsWidget.ImportRiskLimits: {exception.Message}");
        }
    }

    /// The picked .risklimit files' paths, or those directly in the picked folder, the dialog opening in the principal's
    /// directory (a strategy workspace's strategy folder); none if the dialog is cancelled.
    private async Task<List<string>> PickRiskLimitPaths(IStorageProvider storageProvider, bool isFolder)
    {
        List<string> _riskLimitPaths = new();
        IStorageFolder? startStorageFolder = await storageProvider.TryGetFolderFromPathAsync(_context.Primary.DirectoryPath);
        if (isFolder)
        {
            IReadOnlyList<IStorageFolder> storageFolders = await storageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = $"{ImportName} from Folder",
                SuggestedStartLocation = startStorageFolder,
            });
            foreach (IStorageFolder storageFolder in storageFolders)
                _riskLimitPaths.AddRange(Directory.GetFiles(storageFolder.Path.LocalPath, "*.risklimit"));
            return _riskLimitPaths;
        }
        IReadOnlyList<IStorageFile> storageFiles = await storageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"{ImportName} from Files",
            AllowMultiple = true,
            SuggestedStartLocation = startStorageFolder,
            FileTypeFilter = s_riskLimitFileTypes,
        });
        foreach (IStorageFile storageFile in storageFiles)
            _riskLimitPaths.Add(storageFile.Path.LocalPath);
        return _riskLimitPaths;
    }

    /// The Limits row whose instrument has this symbol; false if none. UI thread.
    private bool TryGetRow(string symbol, out WidgetRiskLimit? widgetRiskLimit)
    {
        foreach (WidgetRiskLimit candidateWidgetRiskLimit in Rows)
        {
            if (candidateWidgetRiskLimit.Symbol != symbol)
                continue;
            widgetRiskLimit = candidateWidgetRiskLimit;
            return true;
        }
        widgetRiskLimit = null;
        return false;
    }

    /// Sends the limits of the principal's position on the instrument's execution channel: applied at once as a ControlRiskLimit, or left
    /// waiting for an answer as a RiskLimitRequest. The server stamps and applies it, the logging server appends the .risklimit line.
    private void SendRiskLimit(ControlRiskLimit controlRiskLimit, int instrumentId, bool isRequest)
    {
        if (isRequest)
            _context.Manual.OnRiskLimitRequest(controlRiskLimit.NewRiskLimitRequest(instrumentId));
        else
            _context.Manual.OnControlRiskLimit(in controlRiskLimit);
    }

    /// Opens the edit dialog on the instrument's current limits and sends the edit to the server: applied at once as a
    /// ControlRiskLimit, or left waiting for an answer as a RiskLimitRequest; logs a failure.
    private async Task EditRiskLimit(WidgetRiskLimit widgetRiskLimit, bool isRequest)
    {
        // Why the catch: a failed edit must not take down the GUI; it is logged and the limits stay as they were
        try
        {
            // Step 1: the dialog, on a fresh read rather than the row's cached limits, which can be one refresh stale
            if (TopLevel.GetTopLevel(this) is not Window window)
                return;
            RiskLimit riskLimit = GetRiskLimit(widgetRiskLimit.InstrumentId);
            RiskLimitEditDialog riskLimitEditDialog = new(widgetRiskLimit.ShortSymbol, riskLimit, _context.NewOrderId(widgetRiskLimit.InstrumentId)) { Title = isRequest ? "Request Risk Limit" : "Edit Risk Limit" };
            ControlRiskLimit? editedControlRiskLimit = await riskLimitEditDialog.ShowDialog<ControlRiskLimit?>(window);
            if (editedControlRiskLimit == null)
                return;

            // Step 2: send it; the grid shows it on its next refresh
            SendRiskLimit(editedControlRiskLimit.Value, widgetRiskLimit.InstrumentId, isRequest);
        }
        catch (Exception exception)
        {
            Console.WriteLine($"RiskLimitsWidget.EditRiskLimit: {exception.Message}");
        }
    }

    public string? SaveStateJson() => Json.Serialize(new RiskLimitsWidgetState
    {
        Columns = DataGridColumnState.NewDataGridColumnStates(RiskLimitsGrid, DataGridColumnState.GetHeader),
        RequestColumns = DataGridColumnState.NewDataGridColumnStates(RiskLimitRequestsGrid, DataGridColumnState.GetHeader),
    });

    /// Applies each tab's saved columns. Why the catch: a layout file that no longer parses must not stop the widget opening; it keeps its defaults
    public void LoadStateJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return;
        try
        {
            RiskLimitsWidgetState? riskLimitsWidgetState = Json.Deserialize<RiskLimitsWidgetState>(json);
            if (riskLimitsWidgetState == null)
                return;
            DataGridColumnState.ApplyDataGridColumnStates(RiskLimitsGrid, riskLimitsWidgetState.Columns, DataGridColumnState.GetHeader);
            DataGridColumnState.ApplyDataGridColumnStates(RiskLimitRequestsGrid, riskLimitsWidgetState.RequestColumns, DataGridColumnState.GetHeader);
        }
        catch { }
    }

    public void Dispose() => _refreshTimer?.Dispose();
}
