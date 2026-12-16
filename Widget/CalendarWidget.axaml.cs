using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using Calendar;
using Provider;
using Socket;
using Tools;

namespace Widget;

/// What a row shows beyond its event's header, by type: its kind, its impact (economic only), its name, what it touches and its details.
public readonly record struct CalendarEventColumns(string SubType, ImpactType? ImpactType, string Name, string Subject, string Details);

/// One event's latest version as the calendar shows it: when, how long until, what kind, its name, what it touches and when it
/// was last amended. Set on the widget's refresh timer thread; cold path.
public sealed class WidgetCalendarEvent : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private static readonly IBrush s_nextBrush = new ImmutableSolidColorBrush(Palette.Lighten(Palette.WarningYellow, 0.6));
    private static readonly IBrush s_pastBrush = new ImmutableSolidColorBrush(Colors.Gray);
    private static readonly IBrush s_upcomingBrush = new ImmutableSolidColorBrush(Colors.Black);

    private CalendarEventHeader _calendarEventHeader;
    private CalendarEventColumns _calendarEventColumns = new("", null, "", "", "");
    private Duration _countdown;   // the event's time less now; below zero once it has passed
    private bool _isNext;          // the first event at or after now (with any at the same time)

    public CalendarEventType CalendarEventType => _calendarEventHeader.Header.Type;
    public Timestamp Timestamp => _calendarEventHeader.Timestamp;
    public ImpactType? ImpactType => _calendarEventColumns.ImpactType;

    public string Time => Timestamp.ToString("yyyy-MM-dd HH:mm");
    public string Countdown => (_countdown < Duration.Zero ? "-" : "") + FormatDuration(_countdown < Duration.Zero ? -_countdown : _countdown);
    public double CountdownSeconds => _countdown.TotalSeconds;   // the Countdown column's sort key: its text would sort "10d" before "2d"
    public string Type => CalendarEventType.ToString();
    public string SubType => _calendarEventColumns.SubType;
    public string Impact => ImpactType?.ToString() ?? "";
    public string Name => _calendarEventColumns.Name;
    public string Subject => _calendarEventColumns.Subject;
    public string Details => _calendarEventColumns.Details;
    public string Updated => _calendarEventHeader.NicTimestamp == Timestamp.MinValue ? "" : _calendarEventHeader.NicTimestamp.ToString("yyyy-MM-dd HH:mm");

    public IBrush RowBackground => _isNext ? s_nextBrush : Palette.Flat;
    public IBrush RowForeground => _countdown < Duration.Zero ? s_pastBrush : s_upcomingBrush;

    /// Takes the event's latest version; Refresh shows it.
    public void Set(in CalendarEventHeader calendarEventHeader, CalendarEventColumns calendarEventColumns)
    {
        _calendarEventHeader = calendarEventHeader;
        _calendarEventColumns = calendarEventColumns;
    }

    /// Re-evaluates every binding against now.
    public void Refresh(Timestamp now, bool isNext)
    {
        _countdown = Timestamp - now;
        _isNext = isNext;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));   // null: every property
    }

    // "2d 03:15:00", or "03:15:00" under a day
    private static string FormatDuration(Duration duration) =>
        duration.Days > 0 ? $"{duration.Days}d {duration.ToTimeSpanLossy():hh\\:mm\\:ss}" : $"{duration.ToTimeSpanLossy():hh\\:mm\\:ss}";
}

/// One ring as the calendar shows it: each event's latest version (the one first seen last), a row per slot that holds one. Scans
/// every slot rather than reading in order, since a remote desk's copy carries the Mirror's sequences (see Spec.md "Calendar").
/// Refresh timer thread only; cold path.
public sealed class CalendarRingRows<TEvent> where TEvent : unmanaged, ICalendarEvent<TEvent>
{
    private readonly SharedArray<TEvent> _calendarEvents;
    private readonly Func<TEvent, CalendarEventColumns> _newCalendarEventColumns;
    private readonly TEvent[] _calendarEventsBySlot;           // each slot as last copied, kept while it is being written; default = unwritten
    private readonly WidgetCalendarEvent?[] _rowsBySlot;
    private readonly List<int> _latestSlots = new();           // the slot of each event's latest version; reused by AddRows

    public CalendarRingRows(SharedArray<TEvent> calendarEvents, Func<TEvent, CalendarEventColumns> newCalendarEventColumns)
    {
        _calendarEvents = calendarEvents;
        _newCalendarEventColumns = newCalendarEventColumns;
        _calendarEventsBySlot = new TEvent[calendarEvents.Capacity];
        _rowsBySlot = new WidgetCalendarEvent?[calendarEvents.Capacity];
    }

    /// Adds a row for each event whose latest version is not cancelled and happens from windowStart on.
    public void AddRows(Timestamp windowStart, List<WidgetCalendarEvent> windowRows)
    {
        // Step 1: each slot's copy; one being written keeps the last, one cleared (a new backtest) is unwritten again
        for (int slot = 0; slot < _calendarEvents.Capacity; slot++)
        {
            ref SharedArrayEntry<TEvent> entry = ref _calendarEvents.GetEntry(slot);
            if (entry.TryCopy(out TEvent calendarEvent))
                _calendarEventsBySlot[slot] = calendarEvent;
            else if (entry.GetSeq() == 0)
                _calendarEventsBySlot[slot] = default;
        }

        // Step 2: each event's latest version
        _latestSlots.Clear();
        for (int slot = 0; slot < _calendarEvents.Capacity; slot++)
        {
            ref readonly CalendarEventHeader calendarEventHeader = ref CalendarEvents.GetReadonlyHeader(in _calendarEventsBySlot[slot]);
            if (calendarEventHeader.Header.Type == CalendarEventType.None)
                continue;
            int latestIndex = GetLatestIndex(in _calendarEventsBySlot[slot]);
            if (latestIndex < 0)
                _latestSlots.Add(slot);
            else if (calendarEventHeader.NicTimestamp > CalendarEvents.GetReadonlyHeader(in _calendarEventsBySlot[_latestSlots[latestIndex]]).NicTimestamp)
                _latestSlots[latestIndex] = slot;
        }

        // Step 3: a row for each one to show
        foreach (int slot in _latestSlots)
        {
            ref readonly CalendarEventHeader calendarEventHeader = ref CalendarEvents.GetReadonlyHeader(in _calendarEventsBySlot[slot]);
            if (calendarEventHeader.IsCancelled || calendarEventHeader.Timestamp < windowStart)
                continue;
            WidgetCalendarEvent widgetCalendarEvent = _rowsBySlot[slot] ??= new WidgetCalendarEvent();
            widgetCalendarEvent.Set(in calendarEventHeader, _newCalendarEventColumns(_calendarEventsBySlot[slot]));
            windowRows.Add(widgetCalendarEvent);
        }
    }

    // The index in _latestSlots of another version of the event; -1 when none
    private int GetLatestIndex(in TEvent calendarEvent)
    {
        for (int latestIndex = 0; latestIndex < _latestSlots.Count; latestIndex++)
        {
            if (_calendarEventsBySlot[_latestSlots[latestIndex]].IsSameEvent(in calendarEvent))
                return latestIndex;
        }
        return -1;
    }
}

/// The Calendar widget's saved state: its columns' layout, its column filters, and the types and impacts toggled off. Cold path:
/// a workspace's save and load.
[RegisterJson]
public sealed class CalendarWidgetState
{
    public List<DataGridColumnState> Columns { get; set; } = new();
    public List<ColumnRegexFilterState> Filters { get; set; } = new();
    public List<CalendarEventType> HiddenCalendarEventTypes { get; set; } = new();   // the hidden ones, so a type added later shows
    public List<ImpactType> HiddenImpactTypes { get; set; } = new();
}

/// Lists the server's calendar (its five rings, <server>/EconomicEvents and the rest): each event's latest version from yesterday on,
/// refreshed every second with its countdown, past events dimmed and the next one highlighted; cancelled events drop out. A row's
/// right-click menu toggles event types and economic impacts; a header's filters its column by regex and toggles columns. Works on
/// a remote desk, whose Mirror copies the rings like any array. UI thread and the refresh timer's thread; cold path.
public sealed partial class CalendarWidget : UserControl, IWidget, IDisposable
{
    private static readonly CalendarEventType[] s_calendarEventTypes = [CalendarEventType.Economic, CalendarEventType.Report, CalendarEventType.Contract, CalendarEventType.Weather, CalendarEventType.Session];

    private readonly WorkspaceContext _context;
    private readonly WidgetRefreshTimer _refreshTimer;
    private readonly List<Action<Timestamp, List<WidgetCalendarEvent>>> _addRingRowsByType = new();   // each ring's AddRows; refresh timer thread only

    private List<WidgetCalendarEvent> _windowRows = new();   // the rows at the last refresh, which the filters pick from; UI thread only
    public ObservableCollection<WidgetCalendarEvent> Rows { get; } = new();

    private readonly HashSet<CalendarEventType> _visibleCalendarEventTypes = new(s_calendarEventTypes);   // UI thread only
    private readonly HashSet<ImpactType> _visibleImpactTypes = new(Enum.GetValues<ImpactType>());        // UI thread only; filters economic rows, the only ones with an impact

    // Regex filtering (shared machinery in ColumnRegexFilters): rows must pass every active column filter (AND)
    private readonly ColumnRegexFilters<WidgetCalendarEvent> _columnRegexFilters;

    // Filterable text per column
    private static readonly Dictionary<string, Func<WidgetCalendarEvent, string>> s_columnText = new()
    {
        ["Time (UTC)"] = row => row.Time,
        ["Countdown"] = row => row.Countdown,
        ["Type"] = row => row.Type,
        ["SubType"] = row => row.SubType,
        ["Impact"] = row => row.Impact,
        ["Name"] = row => row.Name,
        ["Subject"] = row => row.Subject,
        ["Details"] = row => row.Details,
        ["Updated (UTC)"] = row => row.Updated,
    };

    public string Title { get; private set; } = "Calendar";
    public double DefaultWidth => 1100;
    public double DefaultHeight => 400;

    private Avalonia.Point _lastPointerPosition;

    public CalendarWidget()
    {
        _context = null!;
        _refreshTimer = null!;
        InitializeComponent();
        DataContext = this;
        _columnRegexFilters = new ColumnRegexFilters<WidgetCalendarEvent>(CalendarGrid, s_columnText, ApplyFilter);
        Title = "Calendar (Design)";
    }

    public CalendarWidget(WorkspaceContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        InitializeComponent();
        DataContext = this;
        CalendarGrid.ItemsSource = Rows;
        _columnRegexFilters = new ColumnRegexFilters<WidgetCalendarEvent>(CalendarGrid, s_columnText, ApplyFilter);

        CalendarGrid.PointerMoved += (_, pointerEventArgs) => _lastPointerPosition = pointerEventArgs.GetPosition(CalendarGrid);

        CalendarRings calendarRings = new(context.Primary, Access.Read);
        _addRingRowsByType.Add(new CalendarRingRows<EconomicEvent>(calendarRings.EconomicEvents, NewEconomicColumns).AddRows);
        _addRingRowsByType.Add(new CalendarRingRows<ReportEvent>(calendarRings.ReportEvents, NewReportColumns).AddRows);
        _addRingRowsByType.Add(new CalendarRingRows<ContractEvent>(calendarRings.ContractEvents, NewContractColumns).AddRows);
        _addRingRowsByType.Add(new CalendarRingRows<WeatherEvent>(calendarRings.WeatherEvents, NewWeatherColumns).AddRows);
        _addRingRowsByType.Add(new CalendarRingRows<SessionEvent>(calendarRings.SessionEvents, NewSessionColumns).AddRows);

        _refreshTimer = new WidgetRefreshTimer(nameof(CalendarWidget), 1000, Refresh);
    }

    // A holiday shows only its impact, title and currency: its type and values are a release's defaults
    private static CalendarEventColumns NewEconomicColumns(EconomicEvent economicEvent) => economicEvent.ImpactType == ImpactType.Holiday
        ? new("", economicEvent.ImpactType, economicEvent.Title.ToString(), economicEvent.Currency.ToString(), "")
        : new(economicEvent.EconomicEventType.ToString(), economicEvent.ImpactType, economicEvent.Title.ToString(), economicEvent.Currency.ToString(), $"Forecast {economicEvent.Forecast}, previous {economicEvent.Previous}");

    private static CalendarEventColumns NewReportColumns(ReportEvent reportEvent) =>
        new(reportEvent.ReportType.ToString(), null, "", string.Join(", ", Enumerable.Range(0, 64).Where(index => reportEvent.Commodities[index]).Select(index => ((Commodity)index).ToString())), "");

    private static CalendarEventColumns NewContractColumns(ContractEvent contractEvent) =>
        new(contractEvent.ContractEventType.ToString(), null, $"{contractEvent.Root} {contractEvent.Contract}", "", "");

    private static CalendarEventColumns NewWeatherColumns(WeatherEvent weatherEvent) =>
        new(weatherEvent.WeatherModel.ToString(), null, "", $"{weatherEvent.RunTimestamp.Hour:00}z run", $"last data {weatherEvent.EndTimestamp.ToString("HH:mm")}");

    // A segment's change has no root and no trade date
    private static CalendarEventColumns NewSessionColumns(SessionEvent sessionEvent) => sessionEvent.ProductGroupRoot == default
        ? new(sessionEvent.TradingStatus.ToString(), null, $"Segment {sessionEvent.MarketSegmentId}", "", "")
        : new(sessionEvent.TradingStatus.ToString(), null, sessionEvent.ProductGroupRoot.ToString(), $"segment {sessionEvent.MarketSegmentId}", $"trade date {sessionEvent.TradeDate.ToString("yyyy-MM-dd")}");

    /// Refreshes each ring's rows against now and posts them, in time order, to the grid through the filters.
    private void Refresh()
    {
        // Step 1: now as the desk shows it: the wall clock live, the replayed books' newest time in a simulation
        Timestamp now = Clock.Mode == ClockMode.Realtime ? Clock.Now : _context.Primary.GetLatestMarketDataTimestamp();

        // Step 2: each ring's rows from yesterday on, in time order. Why OrderBy: it is stable, so rows at one time keep their places
        List<WidgetCalendarEvent> _windowRowsInRings = new();
        foreach (Action<Timestamp, List<WidgetCalendarEvent>> addRingRows in _addRingRowsByType)
            addRingRows(now.Date.AddDays(-1), _windowRowsInRings);
        List<WidgetCalendarEvent> windowRows = _windowRowsInRings.OrderBy(widgetCalendarEvent => widgetCalendarEvent.Timestamp).ToList();

        // Step 3: each against now, the first at or after now highlighted with any at the same time
        Timestamp nextTimestamp = windowRows.FirstOrDefault(widgetCalendarEvent => widgetCalendarEvent.Timestamp >= now)?.Timestamp ?? Timestamp.MaxValue;
        foreach (WidgetCalendarEvent widgetCalendarEvent in windowRows)
            widgetCalendarEvent.Refresh(now, isNext: widgetCalendarEvent.Timestamp == nextTimestamp);

        // Step 4: the grid shows the rows the filters pass
        Dispatcher.UIThread.Post(() =>
        {
            if (_refreshTimer.IsDisposed)
                return;
            _windowRows = windowRows;
            ApplyFilter();
        });
    }

    // Rows must pass the type toggles, an economic row the impact toggles, and every active column regex (AND)
    private bool IsRowVisible(WidgetCalendarEvent widgetCalendarEvent)
    {
        if (!_visibleCalendarEventTypes.Contains(widgetCalendarEvent.CalendarEventType))
            return false;
        if (widgetCalendarEvent.ImpactType is ImpactType impactType && !_visibleImpactTypes.Contains(impactType))
            return false;
        return _columnRegexFilters.Matches(widgetCalendarEvent);
    }

    private void ApplyFilter() => Rows.ReconcileRows(_windowRows.Where(IsRowVisible).ToList());

    /// Fills the grid's right-click menu: filters and column toggles on a header; the type and impact toggles elsewhere.
    private void OnContextMenuOpened(object? sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu contextMenu)
            return;
        contextMenu.Items.Clear();

        // Step 1: a header filters its column and lists the columns to toggle
        DataGridHit dataGridHit = CalendarGrid.GetDataGridHit(_lastPointerPosition);
        if (dataGridHit.IsColumnHeader)
        {
            _columnRegexFilters.AddMenuItems(contextMenu, dataGridHit.ColumnHeaderText);
            contextMenu.AddColumnVisibilityMenuItems(CalendarGrid);
            return;
        }

        // Step 2: the event types
        contextMenu.Items.Add(WidgetMenus.NewTitleMenuItem("Filter Types"));
        contextMenu.Items.Add(new Separator());
        foreach (CalendarEventType calendarEventType in s_calendarEventTypes)
            contextMenu.Items.Add(WidgetMenus.NewFilterMenuItem(calendarEventType.ToString(), _visibleCalendarEventTypes, calendarEventType, ApplyFilter));

        // Step 3: the economic impacts
        contextMenu.Items.Add(new Separator());
        contextMenu.Items.Add(WidgetMenus.NewTitleMenuItem("Filter Economic Impact"));
        contextMenu.Items.Add(new Separator());
        foreach (ImpactType impactType in Enum.GetValues<ImpactType>())
            contextMenu.Items.Add(WidgetMenus.NewFilterMenuItem(impactType.ToString(), _visibleImpactTypes, impactType, ApplyFilter));
    }

    /// The columns' layout, under their base names, the column filters, and the types and impacts toggled off.
    public string? SaveStateJson() => Json.Serialize(new CalendarWidgetState
    {
        Columns = DataGridColumnState.NewDataGridColumnStates(CalendarGrid, _columnRegexFilters.GetBaseName),
        Filters = _columnRegexFilters.NewColumnRegexFilterStates(),
        HiddenCalendarEventTypes = s_calendarEventTypes.Where(calendarEventType => !_visibleCalendarEventTypes.Contains(calendarEventType)).ToList(),
        HiddenImpactTypes = Enum.GetValues<ImpactType>().Where(impactType => !_visibleImpactTypes.Contains(impactType)).ToList(),
    });

    /// Applies a saved state. Why the catch: a layout file that no longer parses must not stop the widget opening; it keeps its defaults
    public void LoadStateJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return;
        try
        {
            CalendarWidgetState? calendarWidgetState = Json.Deserialize<CalendarWidgetState>(json);
            if (calendarWidgetState == null)
                return;
            DataGridColumnState.ApplyDataGridColumnStates(CalendarGrid, calendarWidgetState.Columns, _columnRegexFilters.GetBaseName);
            _columnRegexFilters.ApplyColumnRegexFilterStates(calendarWidgetState.Filters ?? new());
            _visibleCalendarEventTypes.ExceptWith(calendarWidgetState.HiddenCalendarEventTypes ?? new());
            _visibleImpactTypes.ExceptWith(calendarWidgetState.HiddenImpactTypes ?? new());
            ApplyFilter();
        }
        catch { }
    }

    public void Dispose() => _refreshTimer?.Dispose();
}
