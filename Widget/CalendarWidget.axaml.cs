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
using Data;
using Provider;
using Tools;

namespace Widget;

/// One calendar window row: when, how long until, what kind, its name and what it touches. Refreshed on the widget's refresh
/// timer thread; cold path.
public sealed class WidgetCalendarEvent : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private static readonly IBrush s_nextBrush = new ImmutableSolidColorBrush(Palette.Lighten(Palette.WarningYellow, 0.6));
    private static readonly IBrush s_pastBrush = new ImmutableSolidColorBrush(Colors.Gray);
    private static readonly IBrush s_upcomingBrush = new ImmutableSolidColorBrush(Colors.Black);

    private CalendarEvent128 _calendarEvent128;
    private Duration _countdown;   // the event's time less now; below zero once it has passed
    private bool _isNext;          // the first event at or after now (with any at the same time)

    public CalendarEventType CalendarEventType => _calendarEvent128.CalendarEvent.CalendarEventType;
    public bool IsEconomic => CalendarEventType == CalendarEventType.Economic;
    public ImpactType ImpactType => IsEconomic ? _calendarEvent128.AsEconomic().ImpactType : ImpactType.Low;

    public string Time => _calendarEvent128.CalendarEvent.Timestamp.ToString("yyyy-MM-dd HH:mm");
    public string Countdown => (_countdown < Duration.Zero ? "-" : "") + FormatDuration(_countdown < Duration.Zero ? -_countdown : _countdown);
    public double CountdownSeconds => _countdown.TotalSeconds;   // the Countdown column's sort key: its text would sort "10d" before "2d"
    public string Type => CalendarEventType.ToString();
    public string Impact => IsEconomic ? ImpactType.ToString() : "";
    public string Name => _calendarEvent128.CalendarEvent.Name.ToString();

    public string SubType => CalendarEventType switch
    {
        CalendarEventType.Economic => _calendarEvent128.AsEconomic().EconomicEventType.ToString(),
        CalendarEventType.Holiday => _calendarEvent128.AsHoliday().HolidayType.ToString(),
        CalendarEventType.Corporate => $"{_calendarEvent128.AsCorporate().CorporateEventType} {_calendarEvent128.AsCorporate().TimeOfDay}",
        CalendarEventType.Index => _calendarEvent128.AsIndex().IndexEventType.ToString(),
        CalendarEventType.Contract => _calendarEvent128.AsContract().ContractEventType.ToString(),
        _ => "",
    };

    // What it touches: a currency and its central bank, an exchange, a stock, an index, a contract
    public string Subject => CalendarEventType switch
    {
        CalendarEventType.Economic => $"{_calendarEvent128.AsEconomic().Currency} {_calendarEvent128.AsEconomic().Institution}".TrimEnd(),
        CalendarEventType.Holiday => $"{_calendarEvent128.AsHoliday().Exchange} until {_calendarEvent128.AsHoliday().EndTimestamp.ToString("yyyy-MM-dd HH:mm")}",
        CalendarEventType.Corporate => $"{_calendarEvent128.AsCorporate().Exchange} {_calendarEvent128.AsCorporate().Root}",
        CalendarEventType.Index => $"{_calendarEvent128.AsIndex().IndexName} {_calendarEvent128.AsIndex().Root}".TrimEnd(),
        CalendarEventType.Contract => $"{_calendarEvent128.AsContract().Exchange} {_calendarEvent128.AsContract().Root} {_calendarEvent128.AsContract().Contract}",
        _ => "",
    };

    public IBrush RowBackground => _isNext ? s_nextBrush : Palette.Flat;
    public IBrush RowForeground => _countdown < Duration.Zero ? s_pastBrush : s_upcomingBrush;

    /// Takes the row's event as the window holds it now and re-evaluates every binding.
    public void Refresh(in CalendarEvent128 calendarEvent128, Timestamp now, bool isNext)
    {
        _calendarEvent128 = calendarEvent128;
        _countdown = calendarEvent128.CalendarEvent.Timestamp - now;
        _isNext = isNext;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));   // null: every property
    }

    // "2d 03:15:00", or "03:15:00" under a day
    private static string FormatDuration(Duration duration) =>
        duration.Days > 0 ? $"{duration.Days}d {duration.ToTimeSpanLossy():hh\\:mm\\:ss}" : $"{duration.ToTimeSpanLossy():hh\\:mm\\:ss}";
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

/// Lists the server's calendar window (<server>/CalendarEvents): every event from yesterday to 14 days ahead, refreshed every second
/// with its countdown, past events dimmed and the next one highlighted. A row's right-click menu toggles event types and economic
/// impacts; a header's filters its column by regex and toggles columns. Works on a remote desk, whose Mirror copies the window
/// like any array. UI thread and the refresh timer's thread; cold path.
public sealed partial class CalendarWidget : UserControl, IWidget, IDisposable
{
    private static readonly CalendarEventType[] s_calendarEventTypes = [CalendarEventType.Economic, CalendarEventType.Holiday, CalendarEventType.Corporate, CalendarEventType.Index, CalendarEventType.Contract];

    private readonly WorkspaceContext _context;
    private readonly WidgetRefreshTimer _refreshTimer;

    private readonly WidgetCalendarEvent?[] _rowsByIndex = new WidgetCalendarEvent?[CalendarEvents.s_capacity];   // refresh timer thread only
    private List<WidgetCalendarEvent> _windowRows = new();   // the window's rows at the last refresh, which the filters pick from; UI thread only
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
    };

    public string Title { get; private set; } = "Calendar";
    public double DefaultWidth => 900;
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

        _refreshTimer = new WidgetRefreshTimer(nameof(CalendarWidget), 1000, Refresh);
    }

    /// Refreshes each window row in place against now and posts them to the grid through the filters.
    private void Refresh()
    {
        // Step 1: now as the desk shows it: the wall clock live, the replayed books' newest time in a simulation
        Timestamp now = Clock.Mode == ClockMode.Realtime ? Clock.Now : _context.Primary.GetLatestMarketDataTimestamp();

        // Step 2: each window row, in time order, until the first unused one; a row being written keeps what it showed
        List<WidgetCalendarEvent> windowRows = new();
        Timestamp _nextTimestamp = Timestamp.MaxValue;
        for (int index = 0; index < CalendarEvents.s_capacity; index++)
        {
            if (!_context.Primary.CalendarEvents.TryCopy(index, out CalendarEvent128 calendarEvent128))
            {
                if (_rowsByIndex[index] is WidgetCalendarEvent writtenRow)
                    windowRows.Add(writtenRow);
                continue;
            }
            if (calendarEvent128.CalendarEvent.CalendarEventType == CalendarEventType.None)
                break;
            Timestamp eventTimestamp = calendarEvent128.CalendarEvent.Timestamp;
            if (_nextTimestamp == Timestamp.MaxValue && eventTimestamp >= now)
                _nextTimestamp = eventTimestamp;
            WidgetCalendarEvent widgetCalendarEvent = _rowsByIndex[index] ??= new WidgetCalendarEvent();
            widgetCalendarEvent.Refresh(in calendarEvent128, now, isNext: eventTimestamp == _nextTimestamp);
            windowRows.Add(widgetCalendarEvent);
        }

        // Step 3: the grid shows the rows the filters pass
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
        if (widgetCalendarEvent.IsEconomic && !_visibleImpactTypes.Contains(widgetCalendarEvent.ImpactType))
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
