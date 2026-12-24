using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Data;
using Execution;
using Provider;
using Tools;

namespace Widget;


/// One instrument's algo grid row: the risk switch on the workspace strategy's algo, the behaviours its code has labelled with their
/// reasons, and its position order. Refreshed on the widget's refresh timer thread; cold path.
public sealed class WidgetAlgo : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private readonly Instrument _instrument;
    private AlgoStatus _algoStatus;
    private AlgoState _algoState = new();
    private string _positionOrderStatusText = "";

    public Instrument Instrument => _instrument;
    public string Symbol => _instrument.Symbol;
    public string ShortSymbol => _instrument.ShortSymbol;
    public int InstrumentId => _instrument.InstrumentId;

    public AlgoStatus AlgoStatus => _algoStatus;
    public string Behaviours => _algoState.BehavioursString;
    public string PositionOrderStatusText => _positionOrderStatusText;

    public string Timestamp => _algoState.Timestamp == Tools.Timestamp.MinValue ? "—" : _algoState.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff");   // Why milliseconds: behaviours flip faster than a second

    public WidgetAlgo(Instrument instrument) => _instrument = instrument;

    /// Takes the algo's latest switch, behaviours and position order and re-evaluates every binding; a row being written keeps its last value.
    public void Refresh(AlgoStatus algoStatus, in AlgoState algoState, bool isAlgoStateCopied, string? positionOrderStatusText)
    {
        _algoStatus = algoStatus;
        if (isAlgoStateCopied)
            _algoState = algoState;
        if (positionOrderStatusText != null)
            _positionOrderStatusText = positionOrderStatusText;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));   // null: every property
    }
}



/// Lists what the workspace strategy's algo is doing on each allocated instrument, refreshed every 250 ms: its risk switch, the
/// behaviours the strategy's code labelled with their reasons (Pull(InvalidQuote) and the like), and its position order. Empty in a
/// server workspace: strategy 0 has no algo. The right-click menu toggles columns on a header, and on a row opens a position
/// order or the ladder for that instrument. UI thread and the refresh timer's thread; cold path.
public sealed partial class AlgoWidget : UserControl, IWidget, IDisposable
{
    private readonly WorkspaceContext _context;
    private readonly WidgetRefreshTimer _refreshTimer;

    private readonly Dictionary<int, WidgetAlgo> _rowsByInstrumentId = new();   // refresh timer thread only
    public ObservableCollection<WidgetAlgo> Rows { get; } = new();

    public string Title { get; private set; } = "Algos";
    public double DefaultWidth => 1280;   // Why: the behaviours with their reasons run long, and they are what the widget is for
    public double DefaultHeight => 240;

    private Avalonia.Point _lastPointerPosition;

    public AlgoWidget()
    {
        _context = null!;
        _refreshTimer = null!;
        InitializeComponent();
        DataContext = this;
        Title = "Algos (Design)";
    }

    public AlgoWidget(WorkspaceContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        InitializeComponent();
        DataContext = this;
        AlgosGrid.ItemsSource = Rows;

        AlgosGrid.PointerMoved += (_, pointerEventArgs) => _lastPointerPosition = pointerEventArgs.GetPosition(AlgosGrid);

        _refreshTimer = new WidgetRefreshTimer(nameof(AlgoWidget), 250, Refresh);
    }

    /// Refreshes each allocated instrument's row in place, creating it on first sight, and posts the active rows to the grid.
    private void Refresh()
    {
        // Step 1: each allocated instrument's row; none in a server workspace, as strategy 0 has no algo
        if (_context.Primary is not ClientContext)
            return;
        List<WidgetAlgo> activeRows = new(_rowsByInstrumentId.Count);
        foreach (int instrumentId in _context.Primary.PositionInstrumentIds)
        {
            _rowsByInstrumentId.TryGetValue(instrumentId, out WidgetAlgo? widgetAlgo);
            // Why the catch: an instrument not fully ready yet gets its row, or its row's new values, on a later pass
            try
            {
                AlgoStatus algoStatus = _context.Primary.GetPosition(instrumentId).AlgoStatus;
                bool isAlgoStateCopied = _context.Primary.GetAlgoState(_context.Primary.GetPositionId(instrumentId)).TryCopy(out AlgoState algoState);
                string? positionOrderStatusText = _context.Primary.NewPositionOrderStatusText(instrumentId);
                if (widgetAlgo == null)
                {
                    widgetAlgo = new WidgetAlgo(_context.Primary.GetInstrument(instrumentId));
                    _rowsByInstrumentId[instrumentId] = widgetAlgo;
                }
                widgetAlgo.Refresh(algoStatus, in algoState, isAlgoStateCopied, positionOrderStatusText);
            }
            catch { }
            if (widgetAlgo != null)
                activeRows.Add(widgetAlgo);
        }

        // Step 2: the grid shows exactly the active rows
        Dispatcher.UIThread.Post(() =>
        {
            if (!_refreshTimer.IsDisposed)
                Rows.ReconcileRows(activeRows);
        });
    }

    /// Fills the grid's right-click menu: column toggles on a header, the algo's items on a row.
    private void OnContextMenuOpened(object? sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu contextMenu)
            return;
        contextMenu.Items.Clear();

        DataGridHit dataGridHit = AlgosGrid.GetDataGridHit(_lastPointerPosition);
        if (dataGridHit.IsColumnHeader)
            contextMenu.AddColumnVisibilityMenuItems(AlgosGrid);
        else if (dataGridHit.RowItem is WidgetAlgo widgetAlgo)
            AddAlgoMenuItems(contextMenu, widgetAlgo);
    }

    /// The algo's title, a position order for its algo to work, and the ladder.
    private void AddAlgoMenuItems(ContextMenu contextMenu, WidgetAlgo widgetAlgo)
    {
        contextMenu.Items.Add(WidgetMenus.NewTitleMenuItem(widgetAlgo.ShortSymbol));
        contextMenu.Items.Add(new Separator());
        contextMenu.Items.Add(WidgetMenus.NewPositionOrderMenuItem(this, _context, widgetAlgo.Instrument));
        contextMenu.Items.Add(WidgetMenus.NewOpenLadderMenuItem(this, _context, widgetAlgo.InstrumentId));
    }

    public string? SaveStateJson() => DataGridWidgetState.NewStateJson(AlgosGrid);

    public void LoadStateJson(string? json) => DataGridWidgetState.LoadStateJson(AlgosGrid, json);

    public void Dispose() => _refreshTimer?.Dispose();
}
