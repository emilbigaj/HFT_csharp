using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Data;
using Provider;
using Tools;

namespace Widget;

/// One instrument header's grid row. All values are cached: identity (symbology strings) once via ServerContext.GetSymbolStrings,
/// state per Update. Nothing here constructs a Symbology or formats a string inside a binding getter: that was the multi-second
/// freeze on grids with thousands of spreads. Typed properties (int?) sort correctly and feed the column filters; a null renders
/// as a blank cell. UI thread, cold path.
public sealed class WidgetInstrumentHeader : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private InstrumentHeader _instrumentHeader;

    public int InstrumentHeaderId { get; }
    public string Symbol { get; }
    public string ShortSymbol { get; }

    // Strings throughout except where lexical sort would lie: ids stay int? (numeric sort),
    // sizes stay numeric. Enum names sort alphabetically, ISO dates sort chronologically.
    public string InstrumentType { get; private set; } = "";
    public int? InstrumentId { get; private set; }
    public string Allocated { get; private set; } = "";   // what the workspace's principal holds: "" nothing, "Instrument" its data only, "Position" a position in it
    public int ExchangeInstrumentId { get; private set; }
    public int CoreGroupId { get; private set; }
    public string Exchange { get; private set; } = "";
    public string Root { get; private set; } = "";
    public decimal TickSize { get; private set; }
    public double TickValue { get; private set; }
    public double PointValue { get; private set; }
    public double InverseTickSize { get; private set; }
    public string TradingStatus { get; private set; } = "";
    public decimal? LowerPriceLimit { get; private set; }   // the exchange's daily price limits now, in prices; null while a side has none
    public decimal? UpperPriceLimit { get; private set; }
    public decimal? PriceBandWidth { get; private set; }    // how far past its reference price the exchange takes an order; null when it sends none
    public double Multiplier { get; private set; }

    public string Contract { get; private set; } = "";             // a future's or option's contract month, its name's contract part
    public bool? IsFrontMonth { get; private set; }                 // a future's, now; null for any other type
    public string LastTradeDate { get; private set; } = "";        // when it stops trading, yyyy-MM-dd
    public string FirstPositionDate { get; private set; } = "";    // a physical future's first position day; blank when cash-settled
    public double? StrikePrice { get; private set; }
    public string OptionType { get; private set; } = "";
    public string TickSizeBands { get; private set; } = "";   // a variable tick size rule's bands in prices, "from:step" lowest first: "-inf:10 -500:5 505:10"

    // One display string per leg slot ("+ES Dec2025"); blank when the row has fewer legs.
    public string Leg0 { get; private set; } = "";
    public string Leg1 { get; private set; } = "";
    public string Leg2 { get; private set; } = "";
    public string Leg3 { get; private set; } = "";
    public string Leg4 { get; private set; } = "";
    public string Leg5 { get; private set; } = "";

    public string Currency { get; private set; } = "";

    public WidgetInstrumentHeader(int headerId, in InstrumentHeader instrumentHeader)
    {
        InstrumentHeaderId = headerId;
        SymbolStrings symbols = ContextManager.ServerContext.GetSymbolStrings(headerId);
        Symbol = symbols.Symbol;
        ShortSymbol = symbols.ShortSymbol;
        Update(in instrumentHeader);
    }

    /// What the workspace's principal holds of this instrument: nothing, the instrument (its data only) or a position in it.
    public void UpdateAllocated(string allocated)
    {
        if (Allocated == allocated)
            return;
        Allocated = allocated;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Allocated)));
    }

    /// Whether the row already shows this header, byte for byte.
    public bool IsShowing(in InstrumentHeader instrumentHeader) =>
        MemoryMarshal.AsBytes(new ReadOnlySpan<InstrumentHeader>(in instrumentHeader)).SequenceEqual(MemoryMarshal.AsBytes(new ReadOnlySpan<InstrumentHeader>(in _instrumentHeader)));

    /// Recomputes every cached value from the header and re-evaluates every binding.
    public void Update(in InstrumentHeader instrumentHeader)
    {
        _instrumentHeader = instrumentHeader;
        Data.InstrumentType instrumentType = _instrumentHeader.Definition.InstrumentType;

        InstrumentType = instrumentType.ToString();
        InstrumentId = _instrumentHeader.State.InstrumentId == -1 ? null : _instrumentHeader.State.InstrumentId;
        ExchangeInstrumentId = _instrumentHeader.Definition.ExchangeInstrumentId;
        CoreGroupId = _instrumentHeader.State.CoreGroupId;
        Exchange = _instrumentHeader.Definition.Exchange.ToString();
        Root = _instrumentHeader.Definition.Root.ToString();
        TickSize = (decimal)_instrumentHeader.State.TickSize;
        TickValue = _instrumentHeader.TickValue;
        PointValue = _instrumentHeader.Definition.PointValue;
        InverseTickSize = _instrumentHeader.State.InverseTickSize;
        TradingStatus = _instrumentHeader.State.TradingStatus.ToString();
        LowerPriceLimit = _instrumentHeader.State.LowerTicksBound == int.MinValue ? null : _instrumentHeader.State.LowerTicksBound * TickSize;
        UpperPriceLimit = _instrumentHeader.State.UpperTicksBound == int.MaxValue ? null : _instrumentHeader.State.UpperTicksBound * TickSize;
        PriceBandWidth = _instrumentHeader.State.TickBandWidth == int.MaxValue ? null : _instrumentHeader.State.TickBandWidth * TickSize;
        Currency = _instrumentHeader.Definition.Currency.ToString();
        Multiplier = _instrumentHeader.Definition.Multiplier;
        TickSizeBands = NewTickSizeBandsText(in ContextManager.ServerContext.GetTickSizeBands(_instrumentHeader.Definition.TickSizeRuleType).GetReadonlyRef(), _instrumentHeader.State.TickSize);

        Contract = ""; IsFrontMonth = null; LastTradeDate = ""; FirstPositionDate = ""; StrikePrice = null; OptionType = "";
        Leg0 = ""; Leg1 = ""; Leg2 = ""; Leg3 = ""; Leg4 = ""; Leg5 = "";

        if (instrumentType == Data.InstrumentType.Future)
        {
            ref readonly FutureDefinition future = ref _instrumentHeader.AsFuture().Future;
            Contract = future.Contract.ToString();
            IsFrontMonth = _instrumentHeader.AsFuture().IsFrontMonth;
            LastTradeDate = future.LastTradeTimestamp.ToDateString();
            FirstPositionDate = future.FirstPositionTimestamp == Timestamp.MinValue ? "" : future.FirstPositionTimestamp.ToDateString();
        }
        else if (instrumentType == Data.InstrumentType.Spread)
        {
            ref LeggedHeader leggedHeader = ref _instrumentHeader.AsLegged();
            string[] legTexts = new string[] { "", "", "", "", "", "" };
            int legIndex = 0;
            foreach (ref readonly LegHeader legHeader in leggedHeader.Legs)
            {
                legTexts[legIndex++] = LeggedSymbology.GetSignedWeight(legHeader.Weight) + ContextManager.ServerContext.GetSymbolStrings(legHeader.InstrumentHeaderId).ShortSymbol;
            }
            Leg0 = legTexts[0]; Leg1 = legTexts[1]; Leg2 = legTexts[2]; Leg3 = legTexts[3]; Leg4 = legTexts[4]; Leg5 = legTexts[5];
        }
        else if (instrumentType == Data.InstrumentType.Option)
        {
            ref readonly OptionDefinition option = ref _instrumentHeader.AsOption().Option;
            Contract = option.Contract.ToString();
            LastTradeDate = option.LastTradeTimestamp.ToDateString();
            StrikePrice = option.StrikePrice;
            OptionType = option.OptionType.ToString();
        }
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));   // null: every property
    }

    // The bands as a person reads them, in prices; blank on a fixed grid
    private static string NewTickSizeBandsText(in Data.TickSizeBands tickSizeBands, double tickSize)
    {
        List<string> bandTexts = new List<string>(Data.TickSizeBands.s_capacity);
        foreach (ref readonly TickSizeBand tickSizeBand in tickSizeBands.Bands)
        {
            if (tickSizeBand.StepTicks == 0)
                break;
            string fromText = tickSizeBand.FromTicks == int.MinValue ? "-inf" : (tickSizeBand.FromTicks * tickSize).ToString("G");
            bandTexts.Add($"{fromText}:{(tickSizeBand.StepTicks * tickSize).ToString("G")}");
        }
        return string.Join(' ', bandTexts);
    }
}

/// The Instrument Headers widget's saved state: its columns' layout and its column filters. Cold path: a workspace's save and load.
[RegisterJson]
public sealed class InstrumentHeadersWidgetState
{
    public List<DataGridColumnState> Columns { get; set; } = new();
    public List<ColumnRegexFilterState> Filters { get; set; } = new();
}

/// Lists every instrument header in the workspace's principal, regex-filterable per column, and keeps the rows of the instruments the
/// server has in use current: their ids, trading status and price limits. The right-click menu filters and toggles columns on a header, and allocates, opens order entry or
/// opens a ladder on a row. UI thread and the refresh timer's thread; cold path.
public sealed partial class InstrumentHeadersWidget : UserControl, IWidget, IDisposable
{
    private readonly WorkspaceContext _context;
    private readonly WidgetRefreshTimer _refreshTimer;
    private readonly Dictionary<int, string> _allocatedByInstrumentId = new();   // each one's Allocated text at the last pass, once it was not empty; refresh timer thread only

    public string Title { get; private set; } = "Instrument Headers";
    public double DefaultWidth => 900;
    public double DefaultHeight => 400;

    // The grid binds a DataGridCollectionView over _allHeaders: its Filter drives row visibility
    // (Refresh() on change, never rebuild a collection) and native header-click sorting comes free.
    private DataGridCollectionView? _view;
    private readonly List<WidgetInstrumentHeader> _allHeaders = new();
    private readonly Dictionary<int, WidgetInstrumentHeader> _headersById = new();

    // Regex filtering (shared machinery in ColumnRegexFilters): rows must pass every active column
    // filter (AND). Enum columns filter on their display text like any other — "Future|Spread".
    private readonly ColumnRegexFilters<WidgetInstrumentHeader> _columnRegexFilters;

    // Filterable text per column — cached row fields only, no symbology or formatting work.
    private static readonly Dictionary<string, Func<WidgetInstrumentHeader, string>> s_columnText = new()
    {
        ["ShortSymbol"] = r => r.ShortSymbol,
        ["Symbol"] = r => r.Symbol,
        ["InstrumentType"] = r => r.InstrumentType,
        ["CoreGroupId"] = r => r.CoreGroupId.ToString(),
        ["InstrumentHeaderId"] = r => r.InstrumentHeaderId.ToString(),
        ["InstrumentId"] = r => r.InstrumentId?.ToString() ?? "",
        ["Allocated"] = r => r.Allocated,
        ["ExchangeInstrumentId"] = r => r.ExchangeInstrumentId.ToString(),
        ["Exchange"] = r => r.Exchange,
        ["Root"] = r => r.Root,
        ["TradingStatus"] = r => r.TradingStatus,
        ["LowerPriceLimit"] = r => r.LowerPriceLimit?.ToString() ?? "",
        ["UpperPriceLimit"] = r => r.UpperPriceLimit?.ToString() ?? "",
        ["PriceBandWidth"] = r => r.PriceBandWidth?.ToString() ?? "",
        ["TickSize"] = r => r.TickSize.ToString(),
        ["TickValue"] = r => r.TickValue.ToString(),
        ["PointValue"] = r => r.PointValue.ToString(),
        ["InverseTickSize"] = r => r.InverseTickSize.ToString(),
        ["Multiplier"] = r => r.Multiplier.ToString(),
        ["Contract"] = r => r.Contract,
        ["IsFrontMonth"] = r => r.IsFrontMonth?.ToString() ?? "",
        ["LastTradeDate"] = r => r.LastTradeDate,
        ["FirstPositionDate"] = r => r.FirstPositionDate,
        ["StrikePrice"] = r => r.StrikePrice?.ToString() ?? "",
        ["OptionType"] = r => r.OptionType,
        ["TickSizeBands"] = r => r.TickSizeBands,
        ["Leg0"] = r => r.Leg0,
        ["Leg1"] = r => r.Leg1,
        ["Leg2"] = r => r.Leg2,
        ["Leg3"] = r => r.Leg3,
        ["Leg4"] = r => r.Leg4,
        ["Leg5"] = r => r.Leg5,
        ["Currency"] = r => r.Currency,
    };

    private Avalonia.Point _lastPointerPosition;

    public InstrumentHeadersWidget()
    {
        _context = null!;
        _refreshTimer = null!;
        InitializeComponent();
        DataContext = this;
        _columnRegexFilters = new ColumnRegexFilters<WidgetInstrumentHeader>(HeadersGrid, s_columnText, () => _view?.Refresh());
        Title = "Instrument Headers (Design)";
    }

    public InstrumentHeadersWidget(WorkspaceContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        InitializeComponent();
        DataContext = this;

        LoadAllHeaders();

        // Before the view: setting Filter refreshes synchronously, which runs FilterRow.
        _columnRegexFilters = new ColumnRegexFilters<WidgetInstrumentHeader>(HeadersGrid, s_columnText, () => _view?.Refresh());

        _view = new DataGridCollectionView(_allHeaders)
        {
            Filter = FilterRow
        };
        HeadersGrid.ItemsSource = _view;

        HeadersGrid.PointerMoved += (_, pointerEventArgs) => _lastPointerPosition = pointerEventArgs.GetPosition(HeadersGrid);

        _refreshTimer = new WidgetRefreshTimer(nameof(InstrumentHeadersWidget), 100, Refresh);
    }

    /// Builds one row per instrument header in the principal.
    private void LoadAllHeaders()
    {
        foreach (InstrumentHeader instrumentHeader in _context.Primary.EnumerateInstrumentHeaders())
        {
            int instrumentHeaderId = instrumentHeader.State.InstrumentHeaderId;
            WidgetInstrumentHeader widgetInstrumentHeader = new(instrumentHeaderId, in instrumentHeader);
            _allHeaders.Add(widgetInstrumentHeader);
            _headersById[instrumentHeaderId] = widgetInstrumentHeader;
        }
    }

    /// Re-reads the header of each instrument the server has in use and posts the rows that changed to the UI thread.
    private void Refresh()
    {
        // Step 1: the instruments in use. Why the server's: every instrument it allocated, not just the principal's, so a GUI's own allocation (on a remote desk too) shows here
        int instrumentIdsCount = ContextManager.ServerContext.ServerHeader.GetReadonlyRef().InstrumentIdsCount;

        // Step 2: each one's header, applied on the UI thread when it changed; one being written is left for the next pass
        List<Action> rowUpdates = new();
        for (int instrumentId = 0; instrumentId < instrumentIdsCount; instrumentId++)
        {
            // Why the catch: an instrument this principal cannot resolve must not stop the others updating
            try
            {
                int instrumentHeaderId = _context.Primary.GetInstrumentHeaderIdByInstrumentId(instrumentId).GetReadonlyRef();
                bool isHeaderCopied = _context.Primary.GetInstrumentHeader(instrumentHeaderId).TryCopy(out InstrumentHeader instrumentHeader);
                if (isHeaderCopied && _headersById.TryGetValue(instrumentHeaderId, out WidgetInstrumentHeader? widgetInstrumentHeader) && !widgetInstrumentHeader.IsShowing(in instrumentHeader))
                    rowUpdates.Add(() => widgetInstrumentHeader.Update(in instrumentHeader));
            }
            catch { }
        }

        // Step 3: the rows whose instrument or position the principal took or lost since the last pass
        bool _isAllocatedChanged = false;
        for (int instrumentId = 0; instrumentId < instrumentIdsCount; instrumentId++)
        {
            string allocated = _context.Primary.HasPosition(instrumentId) ? "Position" : _context.Primary.HasInstrument(instrumentId) ? "Instrument" : "";
            if (allocated == _allocatedByInstrumentId.GetValueOrDefault(instrumentId, ""))
                continue;
            _allocatedByInstrumentId[instrumentId] = allocated;
            _isAllocatedChanged = true;
            // Why the catch: as Step 2
            try
            {
                int instrumentHeaderId = ContextManager.ServerContext.GetInstrumentHeaderIdByInstrumentId(instrumentId).GetReadonlyRef();
                if (_headersById.TryGetValue(instrumentHeaderId, out WidgetInstrumentHeader? widgetInstrumentHeader))
                    rowUpdates.Add(() => widgetInstrumentHeader.UpdateAllocated(allocated));
            }
            catch { }
        }
        bool isAllocatedChanged = _isAllocatedChanged;

        if (rowUpdates.Count > 0)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_refreshTimer.IsDisposed)
                    return;
                foreach (Action rowUpdate in rowUpdates)
                    rowUpdate();
                // Why: a row that just changed must enter or leave a filter on its Allocated column
                if (isAllocatedChanged)
                    _view?.Refresh();
            });
        }
    }

    /// Fills the grid's right-click menu: filters and column toggles on a header; allocate, order entry and ladder on a row.
    private void OnContextMenuOpened(object? sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu contextMenu)
            return;
        contextMenu.Items.Clear();

        // Step 1: a header filters its column (a regex over its display text, enum columns included: "Future|Spread") and lists the columns to toggle
        DataGridHit dataGridHit = HeadersGrid.GetDataGridHit(_lastPointerPosition);
        if (dataGridHit.IsColumnHeader)
        {
            _columnRegexFilters.AddMenuItems(contextMenu, dataGridHit.ColumnHeaderText);
            contextMenu.AddColumnVisibilityMenuItems(HeadersGrid);
            return;
        }

        // Step 2: allocate, to the GUI client. Why two actions: the instrument alone makes the server open its data feed, so any header can be lit up and laddered from here; a position is what orders and controls on it need. Both idempotent.
        // Why the position from a server workspace only: a strategy's is made by the strategy itself, with the order rows it asks for (see Spec.md "Two pools of positions")
        bool isServerWorkspace = _context.Primary is ServerContext;
        WidgetInstrumentHeader? widgetInstrumentHeader = dataGridHit.RowItem as WidgetInstrumentHeader ?? HeadersGrid.SelectedItem as WidgetInstrumentHeader;
        contextMenu.Items.Add(WidgetMenus.NewMenuItem(widgetInstrumentHeader != null ? $"Allocate Instrument {widgetInstrumentHeader.Symbol}" : "Allocate Instrument", icon: "",
            () => _context.Manual.OnAllocateInstrument(widgetInstrumentHeader!.InstrumentHeaderId), isEnabled: widgetInstrumentHeader != null));
        contextMenu.Items.Add(WidgetMenus.NewMenuItem(widgetInstrumentHeader != null ? $"Allocate Position {widgetInstrumentHeader.Symbol}" : "Allocate Position", icon: "",
            () => _context.Manual.OnAllocatePosition(widgetInstrumentHeader!.InstrumentHeaderId), isEnabled: widgetInstrumentHeader != null && isServerWorkspace));

        // Step 3: order entry and the ladder. Why only when allocated: the ladder needs the instrument's id in this workspace's principal, an order its position
        int instrumentId = -1;
        bool isAllocated = widgetInstrumentHeader != null && _context.Primary.TryGetInstrumentId(widgetInstrumentHeader.InstrumentHeaderId, out instrumentId);
        bool isPositionAllocated = isAllocated && _context.Primary.HasPosition(instrumentId);
        contextMenu.Items.Add(new Separator());
        contextMenu.Items.Add(WidgetMenus.NewMenuItem("Create Order", "📝", () => this.AddToHost(SendOrderWidget.NewCreateOrder(_context, _context.Primary.GetInstrument(instrumentId))), isPositionAllocated));
        contextMenu.Items.Add(WidgetMenus.NewOpenLadderMenuItem(this, _context, instrumentId, isAllocated));
    }

    private bool FilterRow(object item) => item is WidgetInstrumentHeader widgetInstrumentHeader && _columnRegexFilters.Matches(widgetInstrumentHeader);

    /// The columns' layout, under their base names (a filter active at save time must not change a column's saved identity), and the filters.
    public string? SaveStateJson() => Json.Serialize(new InstrumentHeadersWidgetState
    {
        Columns = DataGridColumnState.NewDataGridColumnStates(HeadersGrid, _columnRegexFilters.GetBaseName),
        Filters = _columnRegexFilters.NewColumnRegexFilterStates(),
    });

    /// Applies a saved state's column layout and filters. Why the catch: a layout file that no longer parses must not stop the widget opening; it keeps its defaults
    public void LoadStateJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return;
        try
        {
            InstrumentHeadersWidgetState? instrumentHeadersWidgetState = Json.Deserialize<InstrumentHeadersWidgetState>(json);
            if (instrumentHeadersWidgetState == null)
                return;
            DataGridColumnState.ApplyDataGridColumnStates(HeadersGrid, instrumentHeadersWidgetState.Columns, _columnRegexFilters.GetBaseName);
            _columnRegexFilters.ApplyColumnRegexFilterStates(instrumentHeadersWidgetState.Filters ?? new());
        }
        catch { }
    }

    public void Dispose() => _refreshTimer?.Dispose();
}
