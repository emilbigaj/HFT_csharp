//BEGIN_FILE HFT/Widget/PositionsWidget.axaml.cs
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using Data;
using Execution;
using Provider;
using Tools;

namespace Widget;

/// One instrument's row in the Positions grid: its profit, refreshed in place by the widget's timer thread. Cold path.
public sealed class WidgetPosition : INotifyPropertyChanged
{
    public Instrument Instrument => _position.Instrument;
    public string Symbol => _position.Instrument.Symbol;
    public string ShortSymbol => _position.Instrument.ShortSymbol;
    public int InstrumentId => _position.Instrument.InstrumentId;
    public string ProfitSeriesName => _position.ProfitSeriesName;   // its equity curve's series

    public int StrategyId => _position.PositionHeader.GetReadonlyRef().OrderHeader.OrderId.StrategyId;
    public AlgoStatus AlgoStatus => _position.AlgoStatus;
    public string AvgPriceStr => _profit.AvgPrice.ToString(_avgPriceFormat);
    public double AvgPrice => _profit.AvgPrice;   // the AvgPrice column's sort key: its text would sort 10,000 before 9,000
    public double Profit => _profit.Total;
    public double Floating => _profit.Floating;
    public Side Side => (Side)Math.Sign(_profit.Quantity);
    public double Realized => _profit.Realized;
    public int Quantity => _profit.Quantity;
    public int QuantityTraded => _position.PositionHeader.GetReadonlyRef().QuantityTraded;
    public double ExchangeFees => _position.PositionHeader.GetReadonlyRef().ExchangeFees;   // already taken out of Profit and Realized
    public double ClearingFees => _position.PositionHeader.GetReadonlyRef().ClearingFees;   // already taken out of Profit and Realized
    public double ProfitPerSide => QuantityTraded == 0 ? 0 : Profit / QuantityTraded;

    private readonly Position _position;
    private Profit _profit;
    private readonly string _avgPriceFormat;   // Why two more decimals than the instrument's PriceFormat: an average of fills falls between ticks

    public event PropertyChangedEventHandler? PropertyChanged;

    public WidgetPosition(Position position)
    {
        _position = position;
        _profit = _position.Profit;
        _avgPriceFormat = $"N{position.Instrument.TickDecimals + 2}";
    }

    /// Takes the position's latest profit and tells the grid every column changed.
    public void Refresh()
    {
        _profit = _position.Profit;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(""));
    }
}

/// The algo switch's symbols: resume ▶, reduce only ▼, stop ■, as text, not emoji (U+FE0E), so they take a colour. The title bar
/// shows them white on its coloured buttons, the menus in the same colours, so a status looks the same everywhere. UI thread; cold path.
public static class AlgoStatusIcons
{
    public const string s_resumeText = "▶︎";
    public const string s_reduceOnlyText = "▼︎";
    public const string s_stopText = "■";

    /// A menu item's icon: the status's symbol in its title-bar button's colour (ButtonStyles.axaml's).
    public static Control NewIcon(AlgoStatus algoStatus) => new TextBlock
    {
        Text = algoStatus switch { AlgoStatus.Live => s_resumeText, AlgoStatus.ReduceOnly => s_reduceOnlyText, _ => s_stopText },
        Foreground = new ImmutableSolidColorBrush(algoStatus switch { AlgoStatus.Live => Palette.SafeGreen, AlgoStatus.ReduceOnly => Palette.CautionOrange, _ => Palette.SolRed }),
        FontSize = 15,
    };
}

/// Lists the primary client's position on each allocated instrument, with algo stop, reduce only and resume, order entry, a
/// position order and a ladder on right-click, and Resume/Reduce Only/Stop All in the title bar. The rows are refreshed on a timer thread and applied
/// on the UI thread. Cold path (GUI).
public sealed partial class PositionsWidget : UserControl, IWidget, IDisposable
{
    private readonly WorkspaceContext _context;
    private readonly WidgetRefreshTimer _refreshTimer;
    private readonly Dictionary<int, WidgetPosition> _widgetPositionsByInstrumentId = new();   // timer thread only
    private readonly List<WidgetPosition> _activeWidgetPositions = new();   // timer thread writes; the UI post reads it before the next pass

    public string Title { get; private set; }
    public ObservableCollection<WidgetPosition> Rows { get; } = new();

    public double DefaultWidth => 715;
    public double DefaultHeight => 185;

    public object? TitleBarContent => Resources["TitleBarButtons"];

    private Avalonia.Point _lastPointerPosition;   // the pointer over the grid, where a right-click menu was asked for

    public PositionsWidget()
    {
        _context = null!;
        _refreshTimer = null!;
        InitializeComponent();
        DataContext = this;
        Title = "Positions (Design)";
    }

    public PositionsWidget(WorkspaceContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        Title = "Positions";
        InitializeComponent();
        DataContext = this;
        PositionsGrid.ItemsSource = Rows;
        PositionsGrid.PointerMoved += (_, pointerEventArgs) => _lastPointerPosition = pointerEventArgs.GetPosition(PositionsGrid);
        _refreshTimer = new WidgetRefreshTimer(nameof(PositionsWidget), 100, Refresh);
    }

    /// Fills the grid's right-click menu: the all-algo items and column toggles on a header, the selection's algo items on a row
    /// that is one of several selected (Ctrl or Shift), the position's items on any other row, the all-algo items elsewhere.
    private void OnContextMenuOpened(object? sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu contextMenu)
            return;
        contextMenu.Items.Clear();

        DataGridHit dataGridHit = PositionsGrid.GetDataGridHit(_lastPointerPosition);
        if (dataGridHit.IsColumnHeader)
        {
            AddAllAlgoStatusMenuItems(contextMenu);
            contextMenu.Items.Add(new Separator());
            contextMenu.AddColumnVisibilityMenuItems(PositionsGrid);
        }
        else if (dataGridHit.RowItem is WidgetPosition widgetPosition)
        {
            bool isInMultipleSelection = PositionsGrid.SelectedItems.Count > 1 && PositionsGrid.SelectedItems.Contains(widgetPosition);
            if (isInMultipleSelection)
                AddSelectedAlgoStatusMenuItems(contextMenu, new List<WidgetPosition>(PositionsGrid.SelectedItems.OfType<WidgetPosition>()));
            else
                AddPositionMenuItems(contextMenu, widgetPosition);
        }
        else
            AddAllAlgoStatusMenuItems(contextMenu);
    }

    /// Stop All Algos, Reduce Only All Algos and Resume All Algos. Why Rows: only the UI thread writes it, so a click mid-refresh sees a whole list
    private void AddAllAlgoStatusMenuItems(ContextMenu contextMenu)
    {
        contextMenu.Items.Add(NewAlgoStatusMenuItem("Stop All Algos", AlgoStatus.Stopped, Rows));
        contextMenu.Items.Add(NewAlgoStatusMenuItem("Reduce Only All Algos", AlgoStatus.ReduceOnly, Rows));
        contextMenu.Items.Add(NewAlgoStatusMenuItem("Resume All Algos", AlgoStatus.Live, Rows));
    }

    /// The selection's title and its Stop, Reduce Only and Resume, each for every selected position.
    private void AddSelectedAlgoStatusMenuItems(ContextMenu contextMenu, List<WidgetPosition> selectedWidgetPositions)
    {
        int selectedCount = selectedWidgetPositions.Count;
        contextMenu.Items.Add(WidgetMenus.NewTitleMenuItem($"{selectedCount} positions"));
        contextMenu.Items.Add(new Separator());
        contextMenu.Items.Add(NewAlgoStatusMenuItem($"Stop {selectedCount} Algos", AlgoStatus.Stopped, selectedWidgetPositions));
        contextMenu.Items.Add(NewAlgoStatusMenuItem($"Reduce Only {selectedCount} Algos", AlgoStatus.ReduceOnly, selectedWidgetPositions));
        contextMenu.Items.Add(NewAlgoStatusMenuItem($"Resume {selectedCount} Algos", AlgoStatus.Live, selectedWidgetPositions));
    }

    /// The item that sets the switch on each of these positions, under the status's title-bar symbol.
    private MenuItem NewAlgoStatusMenuItem(string header, AlgoStatus targetAlgoStatus, IReadOnlyList<WidgetPosition> widgetPositions) =>
        WidgetMenus.NewMenuItem(header, AlgoStatusIcons.NewIcon(targetAlgoStatus), () => PerformChangeAlgoStatus(widgetPositions, targetAlgoStatus));

    /// The position's title, its algo's switch, order entry and the ladder.
    private void AddPositionMenuItems(ContextMenu contextMenu, WidgetPosition widgetPosition)
    {
        // Step 1: title and the algo's switch, one item for each status it is not in
        contextMenu.Items.Add(WidgetMenus.NewTitleMenuItem(widgetPosition.ShortSymbol));
        contextMenu.Items.Add(new Separator());
        if (widgetPosition.AlgoStatus != AlgoStatus.Stopped)
            contextMenu.Items.Add(NewAlgoStatusMenuItem("Stop Algo", AlgoStatus.Stopped, [widgetPosition]));
        if (widgetPosition.AlgoStatus != AlgoStatus.ReduceOnly)
            contextMenu.Items.Add(NewAlgoStatusMenuItem("Reduce Only", AlgoStatus.ReduceOnly, [widgetPosition]));
        if (widgetPosition.AlgoStatus != AlgoStatus.Live)
            contextMenu.Items.Add(NewAlgoStatusMenuItem("Resume Algo", AlgoStatus.Live, [widgetPosition]));

        // Step 2: order entry
        contextMenu.Items.Add(new Separator());
        contextMenu.Items.Add(WidgetMenus.NewMenuItem("Create Order", "📝", () => this.AddToHost(SendOrderWidget.NewCreateOrder(_context, widgetPosition.Instrument))));
        contextMenu.Items.Add(WidgetMenus.NewMenuItem("Create Close Order", "❌", () => this.AddToHost(SendOrderWidget.NewCreateOrder(_context, widgetPosition.Instrument, quantity: -widgetPosition.Quantity))));
        // Why only a strategy workspace: a position order is worked by the strategy's algo, and the ServerStrategy has none
        if (_context.Primary is ClientContext)
            contextMenu.Items.Add(WidgetMenus.NewPositionOrderMenuItem(this, _context, widgetPosition.Instrument));

        // Step 3: a transfer between books, which only a server workspace sees
        if (_context.Primary is ServerContext serverContext)
            contextMenu.Items.Add(WidgetMenus.NewMenuItem("Transfer Position…", "↔️", () => _ = TransferPosition(serverContext, widgetPosition)));

        // Step 4: the ladder, and the equity curve the strategy records (greyed in a server workspace, which records none)
        contextMenu.Items.Add(new Separator());
        contextMenu.Items.Add(WidgetMenus.NewOpenLadderMenuItem(this, _context, widgetPosition.InstrumentId));
        string equityCurveFilePath = _context.Primary.GetSeriesFilePath<Data.Point>(widgetPosition.ProfitSeriesName);
        contextMenu.Items.Add(WidgetMenus.NewMenuItem("Open Equity Curve", "📈", () => this.AddToHost(ChartWidget.NewChart(_context.Primary, equityCurveFilePath)), isEnabled: File.Exists(equityCurveFilePath)));
    }

    /// Sends the control that sets the workspace's switch on this position's instrument (the master switch from a server workspace).
    private void PerformChangeAlgoStatus(WidgetPosition widgetPosition, AlgoStatus targetAlgoStatus)
    {
        // Step 1: the server polls the control's execution channel only once the manual client holds the instrument
        _context.AllocatePositionToManualClient(widgetPosition.InstrumentId);

        // Step 2: send the control
        ControlAlgoStatus controlAlgoStatus = new ControlAlgoStatus()
        {
            AlgoStatus = targetAlgoStatus,
            InstrumentId = widgetPosition.InstrumentId,
            StrategyId = _context.Primary.StrategyId,
            ClientId = _context.Manual.Context.ClientId
        };
        _context.Manual.OnControlAlgoStatus(controlAlgoStatus);
    }

    /// Opens the transfer dialog on the position's instrument and sends the transfer it closes with; logs a failure.
    private async System.Threading.Tasks.Task TransferPosition(ServerContext serverContext, WidgetPosition widgetPosition)
    {
        // Why the catch: a failed transfer must not take down the GUI; it is logged and the positions stay as they were
        try
        {
            // Step 1: the dialog, on the books as they are now
            if (TopLevel.GetTopLevel(this) is not Window window)
                return;
            TransferPositionDialog transferPositionDialog = new(serverContext, widgetPosition.Instrument);
            ControlTransferPosition? typedControlTransferPosition = await transferPositionDialog.ShowDialog<ControlTransferPosition?>(window);
            if (typedControlTransferPosition == null)
                return;

            // Step 2: send it on the instrument's execution channel; the server moves both rows, the grid shows them on its next refresh
            _context.AllocatePositionToManualClient(widgetPosition.InstrumentId);
            ControlTransferPosition controlTransferPosition = typedControlTransferPosition.Value;
            controlTransferPosition.ClientId = _context.Manual.Context.ClientId;
            _context.Manual.OnControlTransferPosition(in controlTransferPosition);
        }
        catch (Exception exception)
        {
            Console.WriteLine($"PositionsWidget.TransferPosition: {exception.Message}");
        }
    }

    /// Stops, reduces or resumes the algo of each of these positions: every row for the All items and buttons, the selected rows for the selection's menu.
    private void PerformChangeAlgoStatus(IReadOnlyList<WidgetPosition> widgetPositions, AlgoStatus targetAlgoStatus)
    {
        foreach (WidgetPosition widgetPosition in widgetPositions)
            PerformChangeAlgoStatus(widgetPosition, targetAlgoStatus);
    }

    // Why Rows: only the UI thread writes it, so a click mid-refresh sees a whole list
    public void OnStopAllClick(object? sender, RoutedEventArgs e) => PerformChangeAlgoStatus(Rows, AlgoStatus.Stopped);

    public void OnReduceOnlyAllClick(object? sender, RoutedEventArgs e) => PerformChangeAlgoStatus(Rows, AlgoStatus.ReduceOnly);

    public void OnResumeAllClick(object? sender, RoutedEventArgs e) => PerformChangeAlgoStatus(Rows, AlgoStatus.Live);

    /// Adds a row for each instrument newly allocated to the primary client, refreshes every row and posts them to the grid with
    /// their total profit, total realized profit and total floating profit in the title bar. Timer thread.
    private void Refresh()
    {
        // Step 1: a row for each newly allocated instrument
        Bitset64 instrumentIds = _context.Primary.PositionIds;
        foreach (int instrumentId in instrumentIds)
        {
            if (!_widgetPositionsByInstrumentId.ContainsKey(instrumentId))
                _widgetPositionsByInstrumentId.Add(instrumentId, new WidgetPosition(_context.Primary.GetPosition(instrumentId)));
        }

        // Step 2: refresh every row and add up their profit, realized profit and floating profit
        _activeWidgetPositions.Clear();
        double _totalProfit = 0;
        double _totalRealized = 0;
        double _totalFloating = 0;
        foreach (WidgetPosition widgetPosition in _widgetPositionsByInstrumentId.Values)
        {
            widgetPosition.Refresh();
            _activeWidgetPositions.Add(widgetPosition);
            _totalProfit += widgetPosition.Profit;
            _totalRealized += widgetPosition.Realized;
            _totalFloating += widgetPosition.Floating;
        }

        // Step 3: post the rows to the grid and the totals to the title bar, each coloured by its sign as the ladder's are
        double totalProfit = _totalProfit;
        double totalRealized = _totalRealized;
        double totalFloating = _totalFloating;
        Dispatcher.UIThread.Post(() =>
        {
            if (_refreshTimer.IsDisposed)
                return;
            Rows.ReconcileRows(_activeWidgetPositions);
            Widgets.ShowProfit(TotalProfitValue, totalProfit);
            Widgets.ShowProfit(TotalRealizedValue, totalRealized);
            Widgets.ShowProfit(TotalFloatingValue, totalFloating);
        });
    }

    public string? SaveStateJson() => null;
    public void LoadStateJson(string? json) { }

    public void Dispose() => _refreshTimer?.Dispose();
}
//END_FILE HFT/Widget/PositionsWidget.axaml.cs
