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


/// One instrument's waiting risk-limit request in the grid: the principal's limits now and the limits asked for. Refreshed on the
/// widget's refresh timer thread; cold path.
public sealed class WidgetRiskLimitRequest : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private readonly Instrument _instrument;
    private RiskLimit _riskLimit;

    public RiskLimitRequest RiskLimitRequest { get; private set; }   // the request as last shown, which an answer copies

    public string Symbol => _instrument.Symbol;
    public string ShortSymbol => _instrument.ShortSymbol;
    public int InstrumentId => _instrument.InstrumentId;

    public int MaxOrderQuantity => _riskLimit.MaxOrderQuantity;
    public int RequestedMaxOrderQuantity => RiskLimitRequest.RiskLimit.MaxOrderQuantity;
    public int MaxPositionQuantity => _riskLimit.MaxPositionQuantity;
    public int RequestedMaxPositionQuantity => RiskLimitRequest.RiskLimit.MaxPositionQuantity;
    public int MaxFillsPerSession => _riskLimit.MaxFillsPerSession;
    public int RequestedMaxFillsPerSession => RiskLimitRequest.RiskLimit.MaxFillsPerSession;

    public string RequestTimestamp => RiskLimitRequest.RiskLimit.Timestamp.ToString("yyyy-MM-dd HH:mm:ss");

    public WidgetRiskLimitRequest(Instrument instrument) => _instrument = instrument;

    /// Takes the instrument's waiting request and current limits and re-evaluates every binding.
    public void Refresh(in RiskLimitRequest riskLimitRequest, in RiskLimit riskLimit)
    {
        RiskLimitRequest = riskLimitRequest;
        _riskLimit = riskLimit;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));   // null: every property
    }
}



/// Lists the principal's waiting risk-limit requests, one row per instrument, refreshed every 250 ms: a server workspace's are the
/// firm's, a strategy workspace's the strategy's own. A row's ✓ or ✗ answers its request, the buttons above answer every row shown;
/// the server clears an answered request, so it leaves the grid (see Spec.md "Risk limit requests"). UI thread and the refresh
/// timer's thread; cold path.
public sealed partial class RiskLimitRequestsWidget : UserControl, IWidget, IDisposable
{
    private readonly WorkspaceContext _context;
    private readonly WidgetRefreshTimer _refreshTimer;

    private readonly Dictionary<int, WidgetRiskLimitRequest> _rowsByInstrumentId = new();   // refresh timer thread only
    public ObservableCollection<WidgetRiskLimitRequest> Rows { get; } = new();

    public string Title { get; private set; } = "Risk Limit Requests";
    public double DefaultWidth => 820;
    public double DefaultHeight => 240;

    private Avalonia.Point _lastPointerPosition;

    public RiskLimitRequestsWidget()
    {
        _context = null!;
        _refreshTimer = null!;
        InitializeComponent();
        DataContext = this;
        Title = "Risk Limit Requests (Design)";
    }

    public RiskLimitRequestsWidget(WorkspaceContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        InitializeComponent();
        DataContext = this;
        RiskLimitRequestsGrid.ItemsSource = Rows;

        RiskLimitRequestsGrid.PointerMoved += (_, pointerEventArgs) => _lastPointerPosition = pointerEventArgs.GetPosition(RiskLimitRequestsGrid);
        // Why on the grid: a row's ✓ and ✗ live in a cell template, and their clicks bubble up here
        RiskLimitRequestsGrid.AddHandler(Button.ClickEvent, OnRowButtonClick);

        _refreshTimer = new WidgetRefreshTimer(nameof(RiskLimitRequestsWidget), 250, Refresh);
    }

    /// Refreshes the row of each allocated instrument with a request waiting, creating it on first sight, and posts them to the grid.
    private void Refresh()
    {
        // Step 1: each allocated instrument whose request is waiting
        List<WidgetRiskLimitRequest> activeRows = new(_rowsByInstrumentId.Count);
        foreach (int instrumentId in _context.Primary.PositionIds)
        {
            // Why the catch: an instrument not fully ready yet gets its row on a later pass
            try
            {
                RiskLimitRequest riskLimitRequest = _context.Primary.GetRiskLimitRequest(instrumentId).Read();
                if (riskLimitRequest.State != RiskLimitRequestState.Requested)
                    continue;
                RiskLimit riskLimit = _context.Primary.GetRiskLimit(instrumentId).Read();
                if (!_rowsByInstrumentId.TryGetValue(instrumentId, out WidgetRiskLimitRequest? widgetRiskLimitRequest))
                {
                    widgetRiskLimitRequest = new WidgetRiskLimitRequest(_context.Primary.GetInstrument(instrumentId));
                    _rowsByInstrumentId[instrumentId] = widgetRiskLimitRequest;
                }
                widgetRiskLimitRequest.Refresh(in riskLimitRequest, in riskLimit);
                activeRows.Add(widgetRiskLimitRequest);
            }
            catch { }
        }

        // Step 2: the grid shows exactly the waiting requests
        Dispatcher.UIThread.Post(() =>
        {
            if (!_refreshTimer.IsDisposed)
                Rows.ReconcileRows(activeRows);
        });
    }

    /// A row's ✓ or ✗: answers that row's request.
    private void OnRowButtonClick(object? sender, RoutedEventArgs e)
    {
        if (e.Source is not Button { DataContext: WidgetRiskLimitRequest widgetRiskLimitRequest } button)
            return;
        RiskLimitRequestState state = button.Tag is "Approved" ? RiskLimitRequestState.Approved : RiskLimitRequestState.Denied;
        SendAnswers([widgetRiskLimitRequest], state);
    }

    private void OnApproveAllClick(object? sender, RoutedEventArgs e) => SendAnswers(new List<WidgetRiskLimitRequest>(Rows), RiskLimitRequestState.Approved);

    private void OnDenyAllClick(object? sender, RoutedEventArgs e) => SendAnswers(new List<WidgetRiskLimitRequest>(Rows), RiskLimitRequestState.Denied);

    /// Sends this answer to each row's request as last shown, on the instrument's execution channel; logs a failure.
    private void SendAnswers(List<WidgetRiskLimitRequest> widgetRiskLimitRequests, RiskLimitRequestState state)
    {
        // Why the catch: a failed answer must not take down the GUI; it is logged and the request stays waiting
        try
        {
            foreach (WidgetRiskLimitRequest widgetRiskLimitRequest in widgetRiskLimitRequests)
            {
                _context.AllocatePositionToManualClient(widgetRiskLimitRequest.InstrumentId);
                RiskLimitRequest answer = widgetRiskLimitRequest.RiskLimitRequest.NewAnswer(state, _context.Manual.Context.ClientId);
                _context.Manual.OnRiskLimitRequest(in answer);
            }
        }
        catch (Exception exception)
        {
            Console.WriteLine($"RiskLimitRequestsWidget.SendAnswers: {exception.Message}");
        }
    }

    /// Fills the grid's right-click menu: column toggles on a header.
    private void OnContextMenuOpened(object? sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu contextMenu)
            return;
        contextMenu.Items.Clear();
        if (RiskLimitRequestsGrid.GetDataGridHit(_lastPointerPosition).IsColumnHeader)
            contextMenu.AddColumnVisibilityMenuItems(RiskLimitRequestsGrid);
    }

    public string? SaveStateJson() => DataGridWidgetState.NewStateJson(RiskLimitRequestsGrid);

    public void LoadStateJson(string? json) => DataGridWidgetState.LoadStateJson(RiskLimitRequestsGrid, json);

    public void Dispose() => _refreshTimer?.Dispose();
}
