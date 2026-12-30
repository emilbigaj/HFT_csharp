using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Data;
using Execution;
using Provider;
using Tools;

namespace Widget;

/// One of my working orders at a price: working quantity (negative for a sell) and quantity ahead; OrderId 0 is an empty cell.
public record struct OrderQuantity(ulong OrderId, int Quantity, int Ahead)
{
    /// The working quantity as the ladder shows it, unsigned; empty for no order.
    public readonly string QuantityText => OrderId == 0 ? "" : Math.Abs(Quantity).ToString();

    /// The quantity ahead as the ladder shows it; empty for no order, "?" when the exchange does not know it (-1).
    public readonly string AheadText => OrderId == 0 ? "" : Ahead < 0 ? "?" : Ahead.ToString();

    /// The ladder's order within a price and side: fewest ahead first, unknown (-1) last as the algo sorts it.
    public static int CompareByAhead(OrderQuantity leftOrderQuantity, OrderQuantity rightOrderQuantity) => ((uint)leftOrderQuantity.Ahead).CompareTo((uint)rightOrderQuantity.Ahead);
}

/// Which implied volume a ladder shows. The title bar's link button steps through them in this order; saved by name in the layout.
public enum LadderImpliedMode
{
    WhileMatching = 0,   // what the exchange is matching now, so it can be traded
    Hidden = 1,
    Always = 2,          // also what the exchange is not matching now, which nobody can trade
}

/// Which empty prices a ladder shows: a price with volume or an order of mine always has a row, an empty one only at these multiples of the
/// tick size. The title bar's second button steps through them in this order; saved by name in the layout.
public enum LadderCollapse
{
    EveryPrice = 1,
    EveryFifth = 5,
    EveryTenth = 10,
    Full = 0,   // no empty price at all
}

/// A ladder's saved state. Files saved with former keys (Symbol, the two implied buttons') still load: unknown keys are ignored.
[RegisterJson]
public sealed class LadderWidgetState
{
    public int InstrumentId { get; set; }
    public bool ShowMyOrders { get; set; } = true;
    public LadderImpliedMode ImpliedMode { get; set; } = LadderImpliedMode.WhileMatching;
    public LadderCollapse Collapse { get; set; } = LadderCollapse.EveryPrice;
}

/// A price ladder on one instrument: the server's book with my working orders beside their prices, its implied volume on rows of its own
/// (see Spec.md "Implied volume"; one title-bar button picks which, another collapses the empty prices), the instrument's trading status, my position, PnL and floating PnL in the header, and order entry,
/// cancel and amend on right-click. Rows are built on a timer thread into one of two row caches and applied on the UI thread. Cold path (GUI).
public sealed partial class LadderWidget : UserControl, IWidget, IDisposable
{
    private const int s_shownTicksDepth = 64;   // prices with a row, empty or not, above the best ask and below the best bid

    // The trading status's traffic light, as the Message Efficiency widget keeps its own: these are text, so full strength rather than Lighten()ed
    private static readonly IBrush s_tradingStatusOpenBrush = new ImmutableSolidColorBrush(Palette.SafeGreen);
    private static readonly IBrush s_tradingStatusAuctionBrush = new ImmutableSolidColorBrush(Palette.CautionOrange);
    private static readonly IBrush s_tradingStatusHaltedBrush = new ImmutableSolidColorBrush(Palette.CriticalRed);
    private static readonly IBrush s_tradingStatusClosedBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x80, 0x80, 0x80));

    // The link button's colours: only what can be traded, nothing, and also what cannot
    private static readonly IBrush s_impliedWhileMatchingBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x1E, 0x88, 0xE5));
    private static readonly IBrush s_impliedHiddenBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x80, 0x80, 0x80));
    private static readonly IBrush s_impliedAlwaysBrush = new ImmutableSolidColorBrush(Color.FromRgb(0xFB, 0x8C, 0x00));

    // The other button's icons: evenly spaced rows, and arrows closing up
    private static readonly Geometry s_everyPriceGeometry = Geometry.Parse("M2,2 H14 M2,6 H14 M2,10 H14 M2,14 H14");
    private static readonly Geometry s_fullCollapseGeometry = Geometry.Parse("M2,6.5 H14 M2,9.5 H14 M8,0.5 V4 M5.5,2 L8,4.5 L10.5,2 M8,15.5 V12 M5.5,14 L8,11.5 L10.5,14");

    private readonly WorkspaceContext _context;
    private readonly WidgetRefreshTimer _refreshTimer;

    public Instrument Instrument { get; private set; } = null!;
    private readonly ObservableCollection<Instrument> _pickerInstruments = new();   // the header picker's items: the primary client's instruments
    private bool _isShowingMyOrders = true;
    private LadderImpliedMode _impliedMode = LadderImpliedMode.WhileMatching;
    private LadderCollapse _collapse = LadderCollapse.EveryPrice;
    private bool _isAutoScrollPending;   // re-center once the rows overflow the view, then clear
    private int _shownMiddleRowIndex;    // the row of the market's middle in the rows on screen; UI thread only

    private readonly List<RenderedLadderRow> _renderedLadderRows = new();   // this pass's rows, handed to LadderControl by the UI post
    // Why two caches: LadderControl keeps drawing the last pass's rows while this pass rewrites the other cache
    private readonly List<RenderedLadderRow>[] _renderedLadderRowCaches = new[]
    {
        new List<RenderedLadderRow>(),
        new List<RenderedLadderRow>()
    };
    private int _writeCacheIndex = 0;

    private readonly Dictionary<int, List<OrderQuantity>> _myOrderQuantitiesByTicks = new();

    // One price's orders by side, fewest ahead first
    private readonly List<OrderQuantity> _buyOrderQuantities = new();
    private readonly List<OrderQuantity> _sellOrderQuantities = new();

    public string Title { get; private set; } = "Ladder";

    public object? TitleBarContent => Resources["TitleBarButtons"];

    public double DefaultWidth => 275;
    public double DefaultHeight => 548;   // two stacked fill a maximized workspace on a 1920x1200 monitor at 100%: 1097 under the menu

    public LadderWidget()
    {
        _context = null!;
        _refreshTimer = null!;
        InitializeComponent();
    }

    public LadderWidget(WorkspaceContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        InitializeComponent();
        _refreshTimer = new WidgetRefreshTimer(nameof(LadderWidget), 100, Refresh, isStarted: false);
        ShowTitleBarButtons();
        LadderControl.RightClick += OnLadderRightClick;
        InstrumentPicker.ItemsSource = _pickerInstruments;
        FillInstrumentPicker();
    }

    /// Adds the primary client's instruments the picker does not list yet (one allocated since it last opened). Why the server's
    /// Instrument objects: they are the ladder's own, so the pick and the ladder's Instrument are one object.
    private void FillInstrumentPicker()
    {
        foreach (int instrumentId in _context.Primary.InstrumentIds)
        {
            Instrument instrument = ContextManager.ServerContext.GetInstrument(instrumentId);
            if (!_pickerInstruments.Contains(instrument))
                _pickerInstruments.Add(instrument);
        }
    }

    private void OnInstrumentPickerOpened(object? sender, EventArgs e) => FillInstrumentPicker();

    /// The picked instrument becomes the ladder's (the pick SetInstrument itself made already is).
    private void OnInstrumentPicked(object? sender, SelectionChangedEventArgs e)
    {
        if (InstrumentPicker.SelectedItem is Instrument instrument && instrument != Instrument)
            SetInstrument(instrument.InstrumentId);
    }

    /// A ladder on this instrument (shown only if it is allocated to the workspace's principal).
    public static LadderWidget NewLadder(WorkspaceContext context, int instrumentId)
    {
        LadderWidget ladderWidget = new(context);
        ladderWidget.SetInstrument(instrumentId);
        return ladderWidget;
    }

    /// Shows this instrument (selected in the header picker) and starts refreshing, if it is allocated to the workspace's primary client; otherwise does nothing.
    public void SetInstrument(int instrumentId)
    {
        if (!_context.Primary.InstrumentIds[instrumentId])
            return;

        // Why the server's instrument: the book is read from the server's authoritative order book; positions and orders stay per-client
        Instrument = ContextManager.ServerContext.GetInstrument(instrumentId);
        Title = Instrument.ShortSymbol;
        this.FindAncestorOfType<WidgetContainer>()?.ShowTitle();   // a desk's frame; none on the phone
        FillInstrumentPicker();
        InstrumentPicker.SelectedItem = Instrument;
        ShowTitleBarButtons();   // the price step is this instrument's
        _isAutoScrollPending = true;
        _refreshTimer.Start();
    }

    /// The title bar's menu: the Show My Orders toggle, applied by the next refresh.
    public IEnumerable<MenuItem> GetTitleBarMenuItems()
    {
        MenuItem showMyOrdersMenuItem = new() { Header = "Show My Orders", ToggleType = MenuItemToggleType.CheckBox, IsChecked = _isShowingMyOrders };
        showMyOrdersMenuItem.Click += (_, _) => _isShowingMyOrders = !_isShowingMyOrders;
        yield return showMyOrdersMenuItem;
    }

    /// The next implied mode, from the next refresh on.
    private void OnImpliedClick(object? sender, RoutedEventArgs e)
    {
        _impliedMode = (LadderImpliedMode)(((int)_impliedMode + 1) % Enum.GetValues<LadderImpliedMode>().Length);
        ShowTitleBarButtons();
    }

    /// The next multiple of the tick size at which empty prices are shown, from the next refresh on.
    private void OnCollapseClick(object? sender, RoutedEventArgs e)
    {
        _collapse = _collapse switch
        {
            LadderCollapse.EveryPrice => LadderCollapse.EveryFifth,
            LadderCollapse.EveryFifth => LadderCollapse.EveryTenth,
            LadderCollapse.EveryTenth => LadderCollapse.Full,
            _ => LadderCollapse.EveryPrice,
        };
        _isAutoScrollPending |= _collapse == LadderCollapse.EveryPrice;   // Why: fully collapsed rows can all fit, with no scroll to hold the middle by
        ShowTitleBarButtons();
    }

    /// Draws the two title-bar buttons as what the ladder shows now, and says it in their tooltips.
    private void ShowTitleBarButtons()
    {
        // Step 1: the link, white on its mode's colour, or a gray outline while the implied volume is hidden
        (IBrush impliedBrush, string impliedToolTip) = _impliedMode switch
        {
            LadderImpliedMode.WhileMatching => (s_impliedWhileMatchingBrush, "Implied volume: only while the exchange is matching it"),
            LadderImpliedMode.Always => (s_impliedAlwaysBrush, "Implied volume: always, also while the exchange is not matching it, when it cannot be traded"),
            _ => (s_impliedHiddenBrush, "Implied volume: hidden"),
        };
        bool isImpliedHidden = _impliedMode == LadderImpliedMode.Hidden;
        ImpliedButton.BorderBrush = impliedBrush;
        ImpliedButton.Background = isImpliedHidden ? Brushes.Transparent : impliedBrush;
        ImpliedIcon.Stroke = isImpliedHidden ? impliedBrush : Brushes.White;
        ToolTip.SetTip(ImpliedButton, impliedToolTip);

        // Step 2: the prices, evenly spaced rows for every one, arrows closing up for no empty one, else the price step between the empty ones
        bool isPriceStep = _collapse is LadderCollapse.EveryFifth or LadderCollapse.EveryTenth;
        CollapseIcon.IsVisible = !isPriceStep;
        CollapseIcon.Data = _collapse == LadderCollapse.Full ? s_fullCollapseGeometry : s_everyPriceGeometry;
        CollapseText.IsVisible = isPriceStep;
        CollapseText.Text = isPriceStep ? Instrument.TicksToPriceString((int)_collapse) : "";
        ToolTip.SetTip(CollapseButton, _collapse switch
        {
            LadderCollapse.EveryPrice => "Prices: every one",
            LadderCollapse.Full => "Prices: only those with a quantity",
            _ => $"Prices: empty ones only every {CollapseText.Text} ({(int)_collapse} ticks)",
        });
    }

    /// Opens the title bar's menu on a right-click on the header.
    private void OnHeaderPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsRightButtonPressed)
            return;
        if (sender is Control control)
            control.OpenMenu(GetTitleBarMenuItems());
        e.Handled = true;
    }

    /// Opens the right-click menu on a price: create an order there, and cancel or amend my active order in the clicked cell.
    private void OnLadderRightClick(object? sender, LadderRightClickEventArgs e)
    {
        bool isPrice = !e.IsHeader && e.Row != null;   // not below the last row
        if (!isPrice || Instrument == null)
            return;

        // Step 1: title and order entry at the clicked price
        ContextMenu contextMenu = new();
        contextMenu.Items.Add(WidgetMenus.NewTitleMenuItem(Instrument.ShortSymbol));
        contextMenu.Items.Add(new Separator());
        int clickedTicks = e.Tick;
        contextMenu.Items.Add(WidgetMenus.NewMenuItem($"Create Order @ {Instrument.TicksToPriceString(clickedTicks)}", "📝",
            () => this.AddToHost(SendOrderWidget.NewCreateOrder(_context, Instrument, tick: clickedTicks, quantity: 0)), isEnabled: _context.Primary.HasPosition(Instrument.InstrumentId)));

        // Step 2: cancel and amend for my active order in the clicked My Buy (column 0) or My Sell (column 4) cell
        ulong clickedOrderId = e.ColumnIndex switch
        {
            0 => e.Row?.BuyOrderId ?? 0,
            4 => e.Row?.SellOrderId ?? 0,
            _ => 0,
        };
        if (clickedOrderId != 0)
        {
            try
            {
                OrderState orderState = ContextManager.ServerContext.GetOrderState(clickedOrderId).Read();
                bool isClickedOrderActive = orderState.OrderHeader.OrderId == clickedOrderId && orderState.OrderStateStatus == OrderStateStatus.Active;
                if (isClickedOrderActive)
                {
                    contextMenu.Items.Add(new Separator());
                    contextMenu.Items.Add(WidgetMenus.NewTitleMenuItem($"Order | Px: {Instrument.TicksToPriceString(orderState.OrderProfile.Ticks)} Qty: {orderState.WorkingQuantity}"));
                    contextMenu.AddOrderMenuItems(this, _context, in orderState);
                }
            }
            catch (Exception exception)
            {
                System.Diagnostics.Debug.WriteLine($"Error retrieving order state: {exception.Message}");
            }
        }

        // Why not OpenMenu: the menu holds Separators, which OpenMenu's MenuItem list cannot carry
        LadderControl.ContextMenu = contextMenu;
        contextMenu.Open(LadderControl);
    }

    /// Builds the rows from the server's book and my active orders on this instrument, and posts them with the instrument's
    /// trading status, my position, PnL and floating PnL to the UI thread. Timer thread.
    private void Refresh()
    {
        // Step 1: the book, then the next row cache. Why the book first: an empty one skips the pass, and must not flip the cache the screen shows
        if (!ContextManager.ServerContext.TryReadMarketByPrice64(Instrument.InstrumentId, out MarketByPrice64 marketByPrice))
            return;
        _writeCacheIndex = (_writeCacheIndex + 1) % 2;
        List<RenderedLadderRow> writeCache = _renderedLadderRowCaches[_writeCacheIndex];

        // Step 2: my active orders on this instrument, by price
        _myOrderQuantitiesByTicks.Clear();
        foreach ((OrderState orderState, OrderTarget orderTarget) in _context.EnumerateOrders(Instrument.InstrumentId))
        {
            if (orderState.OrderStateStatus != OrderStateStatus.Active)
                continue;
            if (!_myOrderQuantitiesByTicks.TryGetValue(orderState.OrderProfile.Ticks, out List<OrderQuantity>? myOrderQuantities))
                _myOrderQuantitiesByTicks[orderState.OrderProfile.Ticks] = myOrderQuantities = new List<OrderQuantity>();
            myOrderQuantities.Add(new OrderQuantity(orderState.OrderHeader.OrderId, orderState.WorkingQuantity, orderState.QuantityAhead));
        }

        // Step 3: each price's rows, top to bottom, the implied volume among them
        MarketByPrice64 impliedMarketByPrice = ReadImpliedMarketByPrice();
        LadderCollapse collapse = _collapse;   // one read: a click can change it during the pass
        (int bestBidTicks, int bestAskTicks) = GetBestTicks(in marketByPrice, in impliedMarketByPrice);
        int middleTicks = (int)Math.Floor((bestBidTicks + bestAskTicks) / 2.0);
        int depthTicks = s_shownTicksDepth * (int)(collapse == LadderCollapse.Full ? LadderCollapse.EveryTenth : collapse);
        int _middleRowIndex = 0;
        _renderedLadderRows.Clear();
        for (int ticks = bestAskTicks + depthTicks; ticks >= bestBidTicks - depthTicks; ticks--)
        {
            if (ticks == middleTicks)
                _middleRowIndex = _renderedLadderRows.Count;
            AddPriceRows(writeCache, in marketByPrice, in impliedMarketByPrice, ticks, isAlwaysShown: collapse != LadderCollapse.Full && ticks % (int)collapse == 0);
        }

        // Step 4: the exchange's status for the instrument, and my position, PnL and floating PnL on it, for the header
        TradingStatus tradingStatus = Instrument.Header.State.TradingStatus;
        IBrush tradingStatusBrush = GetTradingStatusBrush(tradingStatus);
        // Why it may have none: a workspace ladders an instrument its principal only reads
        Profit profit = _context.Primary.HasPosition(Instrument.InstrumentId) ? _context.Primary.GetPosition(Instrument.InstrumentId).ImpliedProfit : new Profit();
        int positionQuantity = profit.Quantity;
        double profitTotal = profit.Total;
        double profitFloating = profit.Floating;
        IBrush positionQuantityBrush = Palette.GetSignBrush(positionQuantity, Palette.BidActiveBlue, Palette.AskActivePurple);

        // Step 5: apply on the UI thread, re-centering after layout when asked
        Dispatcher.UIThread.Post(() =>
        {
            if (_refreshTimer.IsDisposed)
                return;

            TradingStatusValue.Text = tradingStatus.ToString();
            TradingStatusValue.Foreground = tradingStatusBrush;
            PositionValue.Text = $"{positionQuantity}";
            PositionValue.Foreground = positionQuantityBrush;
            Widgets.ShowProfit(PnLValue, profitTotal);
            Widgets.ShowProfit(FloatingValue, profitFloating);

            LadderControl.IsCompactMode = !_isShowingMyOrders;
            LadderControl.UpdateRows(_renderedLadderRows);

            // Why: rows come and go above the view (implied volume, empty prices), and each would push every price on screen down a row
            if (_middleRowIndex != _shownMiddleRowIndex)
            {
                Vector heldOffset = LadderScroller.Offset + new Vector(0, (_middleRowIndex - _shownMiddleRowIndex) * FastLadderControl.RowHeight);
                LadderScroller.UpdateLayout();   // Why: an offset is cut to the height last laid out, too short for the rows just added
                LadderScroller.Offset = heldOffset;
                _shownMiddleRowIndex = _middleRowIndex;
            }

            if (_isAutoScrollPending)
                Dispatcher.UIThread.Post(CenterLadder, DispatcherPriority.Input);
        });
    }

    /// The brush a trading status shows in: green open, red halted, paused or suspended, amber in an auction, gray closed or never stamped.
    private static IBrush GetTradingStatusBrush(TradingStatus tradingStatus) => tradingStatus switch
    {
        TradingStatus.Open => s_tradingStatusOpenBrush,
        TradingStatus.Halted or TradingStatus.Paused or TradingStatus.Suspended => s_tradingStatusHaltedBrush,
        _ when tradingStatus.IsAuction() => s_tradingStatusAuctionBrush,
        _ => s_tradingStatusClosedBrush,
    };

    /// Scrolls the ladder to the market's middle once its rows overflow the view, clearing the one-time request when it does.
    private void CenterLadder()
    {
        if (_refreshTimer.IsDisposed || !_isAutoScrollPending)
            return;

        if (LadderScroller.Extent.Height > LadderScroller.Bounds.Height)
        {
            double scrollCenter = (_shownMiddleRowIndex + 0.5) * FastLadderControl.RowHeight - LadderScroller.Bounds.Height / 2.0;
            LadderScroller.Offset = new Vector(0, Math.Max(0, scrollCenter));
            _isAutoScrollPending = false;
        }
    }

    /// The implied book the link button asks for, from the server's books: a spread's from its legs, a month's from each calendar it is in and that one's other month.
    private MarketByPrice64 ReadImpliedMarketByPrice()
    {
        // Step 1: a spread, from its legs
        if (Instrument is Spread spread)
            return IsShowingImplied(spread) ? spread.NewImpliedMarketByPrice(ReadMarketsByPrice(spread.LegInstruments)) : new MarketByPrice64();

        // Step 2: an outright. Why no lot counts twice: each of its calendars has a different other month
        MarketByPrice64 _impliedMarketByPrice = new();
        ContextManager.ServerContext.BuildInstruments();
        foreach (Spread calendar in Instrument.Spreads)
        {
            if (IsShowingImplied(calendar))
                calendar.AddImpliedMarketByPrice(Instrument, ReadMarketsByPrice([calendar, calendar.GetOtherLeg(Instrument)]), ref _impliedMarketByPrice);
        }
        return _impliedMarketByPrice;
    }

    /// Whether what this spread makes here is shown: always, or while the exchange matches implied prices both in the spread and here.
    private bool IsShowingImplied(Spread spread)
    {
        bool isMatching = Instrument.Header.State.IsImpliedMatching && spread.Header.State.IsImpliedMatching;
        return _impliedMode == LadderImpliedMode.Always || (_impliedMode == LadderImpliedMode.WhileMatching && isMatching);
    }

    /// These instruments' books on the server, in their order; one not written yet reads as empty, and implies nothing.
    private static MarketByPrice64[] ReadMarketsByPrice(Instrument[] instruments)
    {
        MarketByPrice64[] marketsByPrice = new MarketByPrice64[instruments.Length];
        for (int instrumentIndex = 0; instrumentIndex < instruments.Length; instrumentIndex++)
            ContextManager.ServerContext.TryReadMarketByPrice64(instruments[instrumentIndex].InstrumentId, out marketsByPrice[instrumentIndex]);
        return marketsByPrice;
    }

    /// Adds one price's rows. The price row holds the regular quantities and my first buy and sell. Behind it, sells upwards and buys downwards, come my
    /// further orders, then the implied volume. A price with implied volume only has no price row, and one with nothing on it a row only if it is always shown.
    private void AddPriceRows(List<RenderedLadderRow> writeCache, in MarketByPrice64 marketByPrice, in MarketByPrice64 impliedMarketByPrice, int ticks, bool isAlwaysShown)
    {
        // Step 1: my orders at this price by side, fewest ahead first
        _buyOrderQuantities.Clear();
        _sellOrderQuantities.Clear();
        if (_isShowingMyOrders && _myOrderQuantitiesByTicks.TryGetValue(ticks, out List<OrderQuantity>? myOrderQuantities))
        {
            foreach (OrderQuantity orderQuantity in myOrderQuantities)
            {
                if (orderQuantity.Quantity > 0)
                    _buyOrderQuantities.Add(orderQuantity);
                else if (orderQuantity.Quantity < 0)
                    _sellOrderQuantities.Add(orderQuantity);
            }
            _buyOrderQuantities.Sort(OrderQuantity.CompareByAhead);
            _sellOrderQuantities.Sort(OrderQuantity.CompareByAhead);
        }

        // Step 2: what is at this price
        int bidQuantity = marketByPrice.GetBidQuantity(ticks);
        int askQuantity = marketByPrice.GetAskQuantity(ticks);
        int impliedBidQuantity = impliedMarketByPrice.GetBidQuantity(ticks);
        int impliedAskQuantity = impliedMarketByPrice.GetAskQuantity(ticks);
        bool hasRegular = bidQuantity > 0 || askQuantity > 0 || _buyOrderQuantities.Count > 0 || _sellOrderQuantities.Count > 0;
        bool hasImplied = impliedBidQuantity > 0 || impliedAskQuantity > 0;
        if (!isAlwaysShown && !hasRegular && !hasImplied)
            return;
        string priceText = Instrument.TicksToPriceString(ticks);

        // Step 3: the implied offers on top, then my further sells above the price row, the furthest back on top
        if (impliedAskQuantity > 0)
            AddRow(writeCache, ticks, priceText, "", impliedAskQuantity.ToString(), default, default, isImplied: true);
        for (int sellOrderIndex = _sellOrderQuantities.Count - 1; sellOrderIndex > 0; sellOrderIndex--)
            AddRow(writeCache, ticks, "", "", "", default, _sellOrderQuantities[sellOrderIndex]);

        // Step 4: the price row
        OrderQuantity firstBuyOrderQuantity = _buyOrderQuantities.Count > 0 ? _buyOrderQuantities[0] : default;
        OrderQuantity firstSellOrderQuantity = _sellOrderQuantities.Count > 0 ? _sellOrderQuantities[0] : default;
        if (hasRegular || !hasImplied)
            AddRow(writeCache, ticks, priceText, bidQuantity > 0 ? bidQuantity.ToString() : "", askQuantity > 0 ? askQuantity.ToString() : "", firstBuyOrderQuantity, firstSellOrderQuantity);

        // Step 5: my further buys below it, then the implied bids
        for (int buyOrderIndex = 1; buyOrderIndex < _buyOrderQuantities.Count; buyOrderIndex++)
            AddRow(writeCache, ticks, "", "", "", _buyOrderQuantities[buyOrderIndex], default);
        if (impliedBidQuantity > 0)
            AddRow(writeCache, ticks, priceText, impliedBidQuantity.ToString(), "", default, default, isImplied: true);
    }

    /// Writes one row into the write cache's next slot (adding the slot the first time the ladder grows this long) and lists it for the UI post.
    private void AddRow(List<RenderedLadderRow> writeCache, int ticks, string priceText, string bidQuantityText, string askQuantityText, OrderQuantity myBuyOrderQuantity, OrderQuantity mySellOrderQuantity, bool isImplied = false)
    {
        int rowIndex = _renderedLadderRows.Count;
        if (rowIndex == writeCache.Count)
            writeCache.Add(new RenderedLadderRow());
        RenderedLadderRow renderedLadderRow = writeCache[rowIndex];

        // Why quantity and ahead apart: FastLadderControl draws them either side of a fixed chevron
        renderedLadderRow.Update(ticks, priceText, bidQuantityText, askQuantityText, myBuyOrderQuantity.QuantityText, myBuyOrderQuantity.AheadText,
            mySellOrderQuantity.QuantityText, mySellOrderQuantity.AheadText, myBuyOrderQuantity.OrderId, mySellOrderQuantity.OrderId, isImplied);
        _renderedLadderRows.Add(renderedLadderRow);
    }

    /// The best bid and offer, regular or implied: both the one side there is, or 0 for an empty book.
    private static (int BestBidTicks, int BestAskTicks) GetBestTicks(in MarketByPrice64 marketByPrice, in MarketByPrice64 impliedMarketByPrice)
    {
        int bestBidTicks = Math.Max(marketByPrice.Bids.IsEmpty ? int.MinValue : marketByPrice.Bids.BestTicks, impliedMarketByPrice.Bids.IsEmpty ? int.MinValue : impliedMarketByPrice.Bids.BestTicks);
        int bestAskTicks = Math.Min(marketByPrice.Asks.IsEmpty ? int.MaxValue : marketByPrice.Asks.BestTicks, impliedMarketByPrice.Asks.IsEmpty ? int.MaxValue : impliedMarketByPrice.Asks.BestTicks);
        bool hasBid = bestBidTicks != int.MinValue;
        bool hasAsk = bestAskTicks != int.MaxValue;
        if (!hasBid && !hasAsk)
            return (0, 0);
        return (hasBid ? bestBidTicks : bestAskTicks, hasAsk ? bestAskTicks : bestBidTicks);
    }

    public string? SaveStateJson() =>
        Instrument == null ? null : Json.Serialize(new LadderWidgetState { InstrumentId = Instrument.InstrumentId, ShowMyOrders = _isShowingMyOrders, ImpliedMode = _impliedMode, Collapse = _collapse });

    /// Restores the instrument, the Show My Orders toggle and the two title-bar buttons. Why the catch: a layout that no longer parses or names an instrument no longer allocated must not stop the widget opening
    public void LoadStateJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return;
        try
        {
            LadderWidgetState? ladderWidgetState = Json.Deserialize<LadderWidgetState>(json);
            if (ladderWidgetState != null && ladderWidgetState.InstrumentId >= 0 && _context != null)
            {
                SetInstrument(ladderWidgetState.InstrumentId);
                _isShowingMyOrders = ladderWidgetState.ShowMyOrders;
                _impliedMode = ladderWidgetState.ImpliedMode;
                _collapse = ladderWidgetState.Collapse;
                ShowTitleBarButtons();
            }
        }
        catch { }
    }

    public void Dispose() => _refreshTimer?.Dispose();
}
