using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Data;
using Execution;
using Provider;
using Tools;

namespace Widget;

/// An item in one of the order widget's lists: the line the list shows, which tells the list only when its text changes, so an
/// item updated in place on each refresh keeps the ComboBox's selection. UI thread, cold path.
public abstract class ComboBoxLine : INotifyPropertyChanged
{
    private string _displayString = "";

    public string DisplayString
    {
        get => _displayString;
        protected set
        {
            if (_displayString == value)
                return;
            _displayString = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayString)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// One instrument in the Create and Position tabs' list: the instrument and its line, "Symbol | Pos: quantity", the position the
/// workspace's principal holds (a strategy's, or the firm's in a server workspace). UI thread, cold path.
public sealed class InstrumentPositionWrapper : ComboBoxLine
{
    public Instrument Instrument { get; }

    public InstrumentPositionWrapper(Instrument instrument, int positionQuantity)
    {
        Instrument = instrument;
        Update(positionQuantity);
    }

    /// Takes the position now.
    public void Update(int positionQuantity) => DisplayString = $"{Instrument.ShortSymbol} | Pos: {positionQuantity}";
}

/// One active order in the Amend tab's list: the order, its instrument and the line the list shows. UI thread, cold path.
public sealed class AmendOrderWrapper : ComboBoxLine
{
    private OrderState _orderState;

    public OrderState OrderState => _orderState;
    public Instrument Instrument { get; private set; }

    public Side Side => _orderState.OrderProfile.Side;
    public ulong ClientOrderId => _orderState.OrderHeader.OrderId;
    public bool IsAmendable => !_orderState.OrderHeader.OrderId.IsAlgoOrder();   // the algo owns its orders' targets

    public AmendOrderWrapper(OrderState orderState, Instrument instrument)
    {
        Instrument = instrument;
        Update(orderState, instrument);
    }

    /// Takes the order's latest state; the list's line is "Symbol | Px: price  Qty: working quantity".
    public void Update(OrderState orderState, Instrument instrument)
    {
        _orderState = orderState;
        Instrument = instrument;
        DisplayString = $"{instrument.ShortSymbol} | Px: {instrument.TicksToPriceString(orderState.OrderProfile.Ticks)}  Qty: {orderState.WorkingQuantity}";
    }
}

/// The order-entry widget's tabs, by tab index.
public enum SendOrderMode
{
    Create = 0,
    Amend = 1,
    Position = 2,   // a PositionOrderTarget for the workspace strategy's algo (see Spec.md "Position orders")
}

/// The order-entry widget's state: the mode (the Create, Amend or Position tab), the instrument or order chosen, the price and
/// quantity typed (each tab keeps its own), the Position tab's target, and the send buttons' look. UI thread, cold path.
public sealed class SendOrderViewModel : INotifyPropertyChanged
{
    /// One tab's typed price (in ticks) and quantity, kept while another tab is shown.
    private readonly record struct OrderInputs(int? TicksInput, int? QuantityInput);

    // --- Backing Fields (Source of Truth is INT) ---
    private int? _ticksInput = null;
    private int? _quantityInput = null;
    private readonly OrderInputs[] _savedOrderInputsByTabIndex = new OrderInputs[Enum.GetValues<SendOrderMode>().Length];   // indexed by SelectedTabIndex
    private string? _revertingInputPropertyName;   // the input string being shown again after a refused edit; null when none

    // --- Tab / Mode State ---
    private SendOrderMode _sendOrderMode = SendOrderMode.Create;

    public int SelectedTabIndex
    {
        get => (int)_sendOrderMode;
        set => SendOrderMode = (SendOrderMode)value;
    }

    public bool IsCreateMode => _sendOrderMode == SendOrderMode.Create;
    public bool IsAmendMode => _sendOrderMode == SendOrderMode.Amend;
    public bool IsPositionMode => _sendOrderMode == SendOrderMode.Position;

    // --- Position tab: the PositionOrderTarget being typed ---
    private int _targetPositionQuantity;
    private int _quantityPerLevel = 1;
    private int _ticksFrom = 3;
    private double _creepIntervalSeconds = 60;
    private ReferencePriceType _referencePriceType = ReferencePriceType.Best;
    private string _positionOrderStatusText = "";

    public bool IsPositionTabEnabled { get; init; }   // false in a server workspace: strategy 0 has no algo
    public ReferencePriceType[] ReferencePriceTypes { get; } = Enum.GetValues<ReferencePriceType>();

    public int TargetPositionQuantity { get => _targetPositionQuantity; set { _targetPositionQuantity = value; OnPositionOrderInputChanged(); } }
    public int QuantityPerLevel { get => _quantityPerLevel; set { _quantityPerLevel = value; OnPositionOrderInputChanged(); } }
    public int TicksFrom { get => _ticksFrom; set { _ticksFrom = value; OnPositionOrderInputChanged(); } }
    public double CreepIntervalSeconds { get => _creepIntervalSeconds; set { _creepIntervalSeconds = value; OnPositionOrderInputChanged(); } }
    public ReferencePriceType ReferencePriceType { get => _referencePriceType; set { _referencePriceType = value; OnPositionOrderInputChanged(); } }
    public string PositionOrderStatusText { get => _positionOrderStatusText; set { _positionOrderStatusText = value; OnPropertyChanged(); } }

    /// True when the typed target is one the algo could work: Send Target is greyed out otherwise, as the server would drop it.
    public bool IsPositionOrderTargetValid => NewPositionOrderTarget(default, OrderStateStatus.Active).IsValid();

    /// The PositionOrderTarget the Position tab describes, under this template id (sender, strategy, instrument) and with this status;
    /// the server numbers and stamps it.
    public PositionOrderTarget NewPositionOrderTarget(OrderId orderId, OrderStateStatus positionOrderTargetStatus) => new()
    {
        OrderHeader = new() { OrderId = orderId },
        PositionOrderType = PositionOrderType.Pegged,
        ReferencePriceType = ReferencePriceType,
        PositionOrderTargetStatus = positionOrderTargetStatus,
        TargetPositionQuantity = TargetPositionQuantity,
        QuantityPerLevel = QuantityPerLevel,
        TicksFrom = TicksFrom,
        CreepInterval = Duration.FromSeconds(CreepIntervalSeconds),
    };

    /// Shows a working target's terms in the Position tab, to amend it.
    public void LoadPositionOrderTarget(in PositionOrderTarget positionOrderTarget)
    {
        TargetPositionQuantity = positionOrderTarget.TargetPositionQuantity;
        QuantityPerLevel = positionOrderTarget.QuantityPerLevel;
        TicksFrom = positionOrderTarget.TicksFrom;
        CreepIntervalSeconds = positionOrderTarget.CreepInterval.TotalSeconds;
        ReferencePriceType = positionOrderTarget.ReferencePriceType;
    }

    // A Position tab input changed: Send Target's check reads every one of them.
    private void OnPositionOrderInputChanged([CallerMemberName] string? propName = null)
    {
        OnPropertyChanged(propName);
        OnPropertyChanged(nameof(IsPositionOrderTargetValid));
    }

    // --- Collections ---
    public ObservableCollection<InstrumentPositionWrapper> InstrumentPositions { get; } = new();
    public ObservableCollection<AmendOrderWrapper> ActiveOrders { get; } = new();

    // --- Selections ---
    private InstrumentPositionWrapper? _selectedInstrumentPosition;
    private AmendOrderWrapper? _selectedOrderToAmend;

    // --- Visual Properties ---
    private string _createButtonText = "Create Buy";
    private IBrush _createButtonBrush = Palette.BidActiveBlue;
    private IBrush _amendButtonBrush = Brushes.Gray;

    // --- Public Properties ---

    public int? TicksInput
    {
        get => _ticksInput;
        set
        {
            if (_ticksInput != value)
            {
                _ticksInput = value;
                OnPropertyChanged(nameof(TicksInputAsString)); // Refresh string view
            }
        }
    }

    public int? QuantityInput
    {
        get => _quantityInput;
        set
        {
            if (_quantityInput != value)
            {
                _quantityInput = value;
                OnPropertyChanged(nameof(QuantityInputAsString)); // Refresh string view
                UpdateButtonStates();
            }
        }
    }

    public void AdjustTicks(int delta)
    {
        int newTicks = (TicksInput ?? 0) + delta;
        TicksInput = newTicks;
    }

    /// Steps the quantity by delta; no effect when the step would flip an amended order's side.
    public void AdjustQuantity(int delta)
    {
        int quantity = (QuantityInput ?? 0) + delta;
        if (IsQuantityAllowed(quantity))
            QuantityInput = quantity;
    }

    /// False when an amend would flip the order's side: a buy's quantity stays at or above 0, a sell's at or below 0.
    private bool IsQuantityAllowed(int quantity)
    {
        if (!IsAmendMode || SelectedOrderToAmend == null)
            return true;
        Side side = SelectedOrderToAmend.Side;
        bool isSideFlipped = (side == Side.Buy && quantity < 0) || (side == Side.Sell && quantity > 0);
        return !isSideFlipped;
    }

    /// Switches tab, keeping the tab being left's inputs and restoring the other's.
    public SendOrderMode SendOrderMode
    {
        get => _sendOrderMode;
        set
        {
            if (_sendOrderMode == value)
                return;

            // Step 1: keep the inputs of the tab being left
            _savedOrderInputsByTabIndex[SelectedTabIndex] = new OrderInputs(TicksInput, QuantityInput);

            // Step 2: switch mode; the tab strip follows a switch made in code
            _sendOrderMode = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedTabIndex));
            OnPropertyChanged(nameof(IsCreateMode));
            OnPropertyChanged(nameof(IsAmendMode));
            OnPropertyChanged(nameof(IsPositionMode));
            OnPropertyChanged(nameof(ActiveLadderInstrument));

            // Step 3: restore the inputs of the tab being shown
            OrderInputs savedOrderInputs = _savedOrderInputsByTabIndex[SelectedTabIndex];
            TicksInput = savedOrderInputs.TicksInput;
            QuantityInput = savedOrderInputs.QuantityInput;

            // Step 4: the strings follow the new mode's instrument even when the numbers are unchanged
            RefreshInputViews();
        }
    }

    public InstrumentPositionWrapper? SelectedInstrumentPosition
    {
        get => _selectedInstrumentPosition;
        set
        {
            if (_selectedInstrumentPosition == value)
                return;
            _selectedInstrumentPosition = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ActiveLadderInstrument));

            // Step 1: a new instrument starts at quantity 0 and the book's centre (even one-sided); no instrument clears both
            if (value != null && IsCreateMode)
            {
                QuantityInput = 0;
                int centreTicks = ContextManager.ServerContext.TryReadMarketByPrice64(value.Instrument.InstrumentId, out MarketByPrice64 marketByPrice64) ? GetCentreTicks(in marketByPrice64) : 0;
                if (centreTicks != 0)
                    TicksInput = centreTicks;
            }
            else if (value == null)
            {
                QuantityInput = null;
                TicksInput = null;
            }

            // Step 2: the price string follows the new instrument's format even when the ticks are unchanged
            RefreshInputViews();
        }
    }

    public AmendOrderWrapper? SelectedOrderToAmend
    {
        get => _selectedOrderToAmend;
        set
        {
            if (value == _selectedOrderToAmend)
                return;
            _selectedOrderToAmend = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ActiveLadderInstrument));

            // Step 1: the inputs start at the order's working quantity and price, or clear with no order
            QuantityInput = value?.OrderState.WorkingQuantity;
            TicksInput = value?.OrderState.OrderProfile.Ticks;

            // Step 2: the price string follows the order's instrument's format even when the ticks are unchanged
            RefreshInputViews();
        }
    }

    public Instrument? ActiveLadderInstrument => IsAmendMode ? SelectedOrderToAmend?.Instrument : SelectedInstrumentPosition?.Instrument;   // the Position tab shares the Create tab's instrument

    public string QuantityInputAsString
    {
        get => ToShownInputString(nameof(QuantityInputAsString), QuantityInput?.ToString() ?? string.Empty);
        set
        {
            // Step 1: a lone minus starts a sell quantity
            if (value == "-")
            {
                QuantityInput = 0;
                return;
            }
            if (string.IsNullOrEmpty(value))
                QuantityInput = null;

            // Step 2: take a quantity the order's side allows, else show the kept one again
            if (int.TryParse(value, out int quantity) && IsQuantityAllowed(quantity))
                QuantityInput = quantity;
            else
                ForceRevertInputString(nameof(QuantityInputAsString));
        }
    }

    public string TicksInputAsString
    {
        get => ToShownInputString(nameof(TicksInputAsString), ActiveLadderInstrument != null && TicksInput.HasValue ? ActiveLadderInstrument.TicksToPriceString(TicksInput.Value) : string.Empty);
        set
        {
            if (!double.TryParse(value, out double price))
                ForceRevertInputString(nameof(TicksInputAsString));
            else if (ActiveLadderInstrument != null)
                TicksInput = ActiveLadderInstrument.RoundToTicks(price);
        }
    }

    /// The input string the TextBox gets: with a leading space while ForceRevertInputString re-sends it.
    private string ToShownInputString(string propertyName, string inputString) =>
        propertyName == _revertingInputPropertyName ? " " + inputString : inputString;

    /// Puts the kept value back over a refused edit: it is re-sent once with a leading space, so the TextBox replaces its text even when the kept string is the same.
    private void ForceRevertInputString(string propertyName)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _revertingInputPropertyName = propertyName;
            OnPropertyChanged(propertyName);
            _revertingInputPropertyName = null;
        }, DispatcherPriority.Default);
    }

    /// Re-reads both input strings and the buttons, for a change of mode or instrument that alters them without changing the numbers.
    private void RefreshInputViews()
    {
        OnPropertyChanged(nameof(TicksInputAsString));
        OnPropertyChanged(nameof(QuantityInputAsString));
        UpdateButtonStates();
    }

    // --- Visual Properties ---

    public string CreateButtonText
    {
        get => _createButtonText;
        set { _createButtonText = value; OnPropertyChanged(); }
    }

    public IBrush CreateButtonBrush
    {
        get => _createButtonBrush;
        set { _createButtonBrush = value; OnPropertyChanged(); }
    }

    public IBrush AmendButtonBrush
    {
        get => _amendButtonBrush;
        set { _amendButtonBrush = value; OnPropertyChanged(); }
    }

    // --- Methods ---

    public void UpdateButtonStates()
    {
        if (IsCreateMode)
        {
            if (SelectedInstrumentPosition == null)
            {
                CreateButtonText = "Select Instrument";
                CreateButtonBrush = Brushes.Gray;
                return;
            }

            if (_quantityInput >= 0)
            {
                CreateButtonText = $"Create Buy {_quantityInput}";
                CreateButtonBrush = Palette.BidActiveBlue;
            }
            else
            {
                CreateButtonText = $"Create Sell {-_quantityInput}";
                CreateButtonBrush = Palette.AskActivePurple;
            }
        }
        else if (SelectedOrderToAmend != null)
        {
            Side side = SelectedOrderToAmend.Side;
            AmendButtonBrush = side == Side.Buy ? Palette.BidActiveBlue : Palette.AskActivePurple;
        }
        else
        {
            AmendButtonBrush = Brushes.Gray;
        }
    }

    /// The book's centre in ticks: the mid when both sides show, else the one best price, else 0. Centres the ladder and a new order's price.
    public static int GetCentreTicks(in MarketByPrice64 marketByPrice64)
    {
        if (marketByPrice64.BidsCount > 0 && marketByPrice64.AsksCount > 0)
            return (int)((marketByPrice64.BestBid.Ticks + marketByPrice64.BestAsk.Ticks) * 0.5);
        if (marketByPrice64.BidsCount > 0)
            return marketByPrice64.BestBid.Ticks;
        if (marketByPrice64.AsksCount > 0)
            return marketByPrice64.BestAsk.Ticks;
        return 0;
    }

    // --- INotifyPropertyChanged ---
    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? propName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
}

/// The order-entry widget: creates an order on an instrument, amends or cancels an active one, or sends the workspace strategy's
/// algo a position to trade to, beside a compact ladder of the instrument's book. The ladder rows and the Position tab's status
/// line are built on the refresh timer's thread; everything else runs on the UI thread. Cold path (GUI).
public partial class SendOrderWidget : UserControl, IWidget, IDisposable
{
    public string Title => "Send Order";

    public double DefaultWidth => 600;
    public double DefaultHeight => 277;

    private readonly WorkspaceContext _context;
    private readonly SendOrderViewModel _viewModel;
    private readonly WidgetRefreshTimer _refreshTimer;

    private const int s_maxAlgoOrderCount = 64;   // Algo.s_maxOrders (private to Strategy): the list capacity that stops the algo's ladder

    private int _ladderScrollOffset = 0;   // ticks the ladder's centre sits off the book's centre; the wheel writes it, the next refresh pass reads it

    private readonly List<RenderedLadderRow> _renderedLadderRows = new();       // this pass's rows, handed to the ladder (timer thread, read by the UI post)
    private readonly List<RenderedLadderRow> _renderedLadderRowCache = new();   // every row built so far, reused so unchanged text keeps its layout

    public SendOrderWidget()
    {
        _context = null!; _viewModel = null!; _refreshTimer = null!;
        InitializeComponent();
    }

    public SendOrderWidget(WorkspaceContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _viewModel = new SendOrderViewModel() { IsPositionTabEnabled = context.Primary is ClientContext };
        DataContext = _viewModel;
        InitializeComponent();

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;

        // Manual Wiring for Events
        LadderControl.TickSelected += OnLadderTickSelected;
        LadderControl.PointerWheelChanged += OnLadderPointerWheelChanged;
        LadderControl.PointerPressed += OnLadderPointerPressed;

        // Why tunnelling: the filter sees typed text before the TextBox takes it
        PriceTextBox.AddHandler(TextInputEvent, (_, textInputEventArgs) => FilterTextInput(textInputEventArgs, isDecimalAllowed: true), RoutingStrategies.Tunnel);
        QtyTextBox.AddHandler(TextInputEvent, (_, textInputEventArgs) => FilterTextInput(textInputEventArgs, isDecimalAllowed: false), RoutingStrategies.Tunnel);

        PopulateInstruments();

        _refreshTimer = new WidgetRefreshTimer(nameof(SendOrderWidget), intervalMilliseconds: 100, Refresh);
    }

    /// Swallows typed text holding anything but digits and a minus, or a decimal point where allowed.
    private static void FilterTextInput(TextInputEventArgs textInputEventArgs, bool isDecimalAllowed)
    {
        if (string.IsNullOrEmpty(textInputEventArgs.Text))
            return;
        foreach (char typedCharacter in textInputEventArgs.Text)
        {
            bool isAllowed = char.IsDigit(typedCharacter) || typedCharacter == '-' || (isDecimalAllowed && typedCharacter == '.');
            if (!isAllowed)
            {
                textInputEventArgs.Handled = true;
                return;
            }
        }
    }

    // The Create and Position tabs' instrument lists
    private void OnInstrumentComboDropDownOpened(object? sender, EventArgs e) => CalculateMaxDropDownHeight((ComboBox)sender!);

    private void OnOrderComboDropDownOpened(object? sender, EventArgs e)
    {
        RefreshActiveOrders();
        CalculateMaxDropDownHeight(OrderCombo);
    }

    private void CalculateMaxDropDownHeight(ComboBox cb)
    {
        var point = cb.TranslatePoint(new Avalonia.Point(0, 0), this);
        if (point.HasValue)
        {
            double bottomOfCombo = point.Value.Y + cb.Bounds.Height;
            double availableHeight = this.Bounds.Height - bottomOfCombo;
            // Subtracting a small margin (e.g. 5px) ensures it doesn't touch the very edge
            // or get clipped by the widget's own bottom border/padding.
            cb.MaxDropDownHeight = Math.Max(0, availableHeight - 5);
        }
    }

    /// An order-entry widget set to create an order on this instrument, at this price and quantity when given.
    public static SendOrderWidget NewCreateOrder(WorkspaceContext context, Instrument instrument, int? tick = null, int? quantity = null)
    {
        SendOrderWidget sendOrderWidget = new(context);
        sendOrderWidget.SetInstrument(instrument, SendOrderMode.Create, tick, quantity);
        return sendOrderWidget;
    }

    /// An order-entry widget on the Position tab, for the workspace strategy's position in this instrument.
    public static SendOrderWidget NewPositionOrder(WorkspaceContext context, Instrument instrument)
    {
        SendOrderWidget sendOrderWidget = new(context);
        sendOrderWidget.SetInstrument(instrument, SendOrderMode.Position);
        return sendOrderWidget;
    }

    /// An order-entry widget set to amend this order.
    public static SendOrderWidget NewAmendOrder(WorkspaceContext context, ulong clientOrderId)
    {
        SendOrderWidget sendOrderWidget = new(context);
        sendOrderWidget.SetOrderToAmend(clientOrderId);
        return sendOrderWidget;
    }

    public void SetOrderToAmend(ulong clientOrderId)
    {
        // Must run on dispatcher to modify Bound Properties and Collections
        Dispatcher.UIThread.Post(() =>
        {
            _viewModel.SendOrderMode = SendOrderMode.Amend;
            RefreshActiveOrders(clientOrderId);
        });
    }

    /// Shows the Create or Position tab on this instrument, at this price and quantity when given (the Create tab's inputs).
    public void SetInstrument(Instrument instrument, SendOrderMode sendOrderMode, int? tick = null, int? quantity = null)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _viewModel.SendOrderMode = sendOrderMode;
            // Why the listed instance: the ComboBox selects by reference
            InstrumentPositionWrapper? instrumentPositionWrapper = _viewModel.InstrumentPositions.FirstOrDefault(candidateInstrumentPositionWrapper => candidateInstrumentPositionWrapper.Instrument.InstrumentId == instrument.InstrumentId);
            _viewModel.SelectedInstrumentPosition = instrumentPositionWrapper ?? new InstrumentPositionWrapper(instrument, GetPositionQuantity(instrument.InstrumentId));

            if (tick.HasValue)
                _viewModel.TicksInput = tick.Value;

            if (quantity.HasValue)
                _viewModel.QuantityInput = quantity.Value;
        });
    }

    private void PopulateInstruments()
    {
        foreach (Instrument instrument in _context.Primary.EnumerateInstruments())
        {
            // Subscription set comes from the client, but the book is read from the server's authoritative order book.
            _viewModel.InstrumentPositions.Add(new InstrumentPositionWrapper(ContextManager.ServerContext.GetInstrument(instrument.InstrumentId), GetPositionQuantity(instrument.InstrumentId)));
        }
        _viewModel.SelectedInstrumentPosition = null;
    }

    /// Brings the Create and Position list's positions up to date; a line notifies only when its text changes. UI thread.
    private void RefreshInstrumentPositions()
    {
        foreach (InstrumentPositionWrapper instrumentPositionWrapper in _viewModel.InstrumentPositions)
            instrumentPositionWrapper.Update(GetPositionQuantity(instrumentPositionWrapper.Instrument.InstrumentId));
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SendOrderViewModel.ActiveLadderInstrument))
        {
            ScrollToMiddle();
            LoadPositionOrderInputs();
        }
    }

    /// On the Position tab, fills the inputs from the position's working target to amend it, or else sets the target to the
    /// position now, so a stray Send Target changes nothing. UI thread.
    private void LoadPositionOrderInputs()
    {
        // Step 1: only the Position tab, on an instrument
        Instrument? instrument = _viewModel.SelectedInstrumentPosition?.Instrument;
        if (!_viewModel.IsPositionMode || instrument == null)
            return;

        // Step 2: the working target's terms, else the position as the target
        bool isPositionOrderTargetActive = _context.Primary.GetPositionOrderTarget(_context.Primary.StrategyId, instrument.InstrumentId).TryCopy(out PositionOrderTarget positionOrderTarget)
            && positionOrderTarget.PositionOrderTargetStatus == OrderStateStatus.Active;
        if (isPositionOrderTargetActive)
            _viewModel.LoadPositionOrderTarget(in positionOrderTarget);
        else
            _viewModel.TargetPositionQuantity = GetPositionQuantity(instrument.InstrumentId);
    }

    /// The workspace strategy's position in the instrument now.
    private int GetPositionQuantity(int instrumentId) => _context.Primary.GetPosition(instrumentId).PositionHeader.GetReadonlyRef().Quantity;

    private void ScrollToMiddle()
    {
        _ladderScrollOffset = 0;
    }

    /// One refresh pass, on the timer thread: builds the ladder rows and the Position tab's status line, then posts them and the
    /// Amend list's or the instrument list's refresh to the UI thread.
    private void Refresh()
    {
        // Step 1: the ladder rows of the instrument being entered, or none; its empty book skips the pass, as in LadderWidget
        Instrument? activeLadderInstrument = _viewModel.ActiveLadderInstrument;
        MarketByPrice64 marketByPrice64 = default;
        if (activeLadderInstrument != null && !ContextManager.ServerContext.TryReadMarketByPrice64(activeLadderInstrument.InstrumentId, out marketByPrice64))
            return;
        _renderedLadderRows.Clear();
        if (activeLadderInstrument != null)
            AddLadderRows(activeLadderInstrument, in marketByPrice64);

        // Step 2: the Position tab's status line (null keeps the last one while a row is being written) and ladder marks
        bool isPositionLadder = _viewModel.IsPositionMode && activeLadderInstrument != null;
        string? positionOrderStatusText = isPositionLadder ? _context.Primary.NewPositionOrderStatusText(activeLadderInstrument!.InstrumentId) : null;
        LadderMarks ladderMarks = isPositionLadder ? NewLadderMarks(activeLadderInstrument!.InstrumentId, in marketByPrice64) : default;

        // Step 3: the Amend list or the instrument list's positions, the status line and the ladder, on the UI thread
        Dispatcher.UIThread.Post(() =>
        {
            if (_refreshTimer.IsDisposed)
                return;
            if (_viewModel.IsAmendMode && (_viewModel.SelectedOrderToAmend != null || OrderCombo.IsDropDownOpen))
                RefreshActiveOrders(_viewModel.SelectedOrderToAmend?.ClientOrderId ?? 0);
            if (!_viewModel.IsAmendMode)
                RefreshInstrumentPositions();
            if (positionOrderStatusText != null)
                _viewModel.PositionOrderStatusText = positionOrderStatusText;
            LadderControl.UpdateRows(_renderedLadderRows, ladderMarks);
        });
    }

    /// The typed target as if sent now, with the position and limit the algo would trade it against.
    private PositionOrderTarget NewTypedPositionOrderTarget(int instrumentId, out int positionQuantity, out int maxPositionQuantity)
    {
        positionQuantity = GetPositionQuantity(instrumentId);
        maxPositionQuantity = _context.Primary.GetRiskLimit(instrumentId).GetReadonlyRef().MaxPositionQuantity;
        return _viewModel.NewPositionOrderTarget(default, OrderStateStatus.Active);
    }

    /// The typed target's side still to trade (+1 buys, -1 sells) and its reference now, as the algo computes them; false at the
    /// target or while that side of the book is empty.
    private bool TryGetPositionOrderReference(int instrumentId, in MarketByPrice64 marketByPrice64, out int sign, out int referenceTicks)
    {
        PositionOrderTarget positionOrderTarget = NewTypedPositionOrderTarget(instrumentId, out int positionQuantity, out int maxPositionQuantity);
        sign = Math.Sign(positionOrderTarget.GetRemainingQuantity(positionQuantity, maxPositionQuantity));
        referenceTicks = 0;
        return sign != 0 && positionOrderTarget.TryGetReferenceTicks(sign, in marketByPrice64, out referenceTicks);
    }

    /// The Position tab's ladder marks: the reference (a Mid at the true midpoint, in half ticks) and the prices the algo would put
    /// orders at for the typed target; none at the target or while that side is empty. Timer thread.
    private LadderMarks NewLadderMarks(int instrumentId, in MarketByPrice64 marketByPrice64)
    {
        // Step 1: the algo's own ladder for the typed target, stamped now so before any creep
        PositionOrderTarget positionOrderTarget = NewTypedPositionOrderTarget(instrumentId, out int positionQuantity, out int maxPositionQuantity);
        StackList<Target> targets = new(stackalloc Target[s_maxAlgoOrderCount]);
        positionOrderTarget.NewTargets(positionQuantity, maxPositionQuantity, in marketByPrice64, positionOrderTarget.OrderHeader.NicTimestamp, ref targets);
        if (targets.Count == 0)
            return default;

        // Step 2: the reference it pegs to (there is one, as the ladder has orders) and the run of prices they cover
        int sign = Math.Sign(targets[0].WorkingQuantity);
        positionOrderTarget.TryGetReferenceTicks(sign, in marketByPrice64, out int referenceTicks);
        bool isMid = _viewModel.ReferencePriceType == ReferencePriceType.Mid;
        int referenceHalfTicks = isMid ? marketByPrice64.BestBid.Ticks + marketByPrice64.BestAsk.Ticks : 2 * referenceTicks;   // Why: the mark shows the true mid; the algo's rounded one counts Ticks From
        int nearestTicks = targets[0].Ticks;
        int farthestTicks = targets[targets.Count - 1].Ticks;
        return new LadderMarks(IsShown: true, referenceHalfTicks, sign > 0 ? Side.Buy : Side.Sell, Math.Min(nearestTicks, farthestTicks), Math.Max(nearestTicks, farthestTicks));
    }

    /// Adds one row per tick the ladder's height shows, around the book's centre moved by the scroll offset. Timer thread.
    private void AddLadderRows(Instrument instrument, in MarketByPrice64 marketByPrice64)
    {
        // Step 1: the centre, moved by the scroll offset
        int centreTicks = SendOrderViewModel.GetCentreTicks(in marketByPrice64) + _ladderScrollOffset;

        // Step 2: the ticks the ladder's height shows (24 px rows; 400 px until it is laid out)
        double availableHeight = LadderControl.Bounds.Height;
        if (availableHeight < 50) availableHeight = 400;
        int visibleRowCount = (int)(availableHeight / 24.0);
        int startTicks = centreTicks + visibleRowCount / 2;
        int endTicks = startTicks - visibleRowCount - 1;

        // Step 3: one cached row per tick; Update rebuilds only the text layouts whose text changed
        while (_renderedLadderRowCache.Count < startTicks - endTicks + 1) _renderedLadderRowCache.Add(new RenderedLadderRow());
        int rowIndex = 0;
        for (int ticks = startTicks; ticks >= endTicks; ticks--)
        {
            int bidQuantity = marketByPrice64.GetBidQuantity(ticks);
            int askQuantity = marketByPrice64.GetAskQuantity(ticks);
            RenderedLadderRow renderedLadderRow = _renderedLadderRowCache[rowIndex++];
            renderedLadderRow.Update(ticks, instrument.TicksToPriceString(ticks), bidQuantity > 0 ? bidQuantity.ToString() : "", askQuantity > 0 ? askQuantity.ToString() : "",
                myBuyQty: "", myBuyAhead: "", mySellQty: "", mySellAhead: "", buyOrderId: 0, sellOrderId: 0);
            _renderedLadderRows.Add(renderedLadderRow);
        }
    }

    /// Brings the Amend list in step with the active orders, in the order lists' order, and selects this order (none when 0 or gone). UI thread.
    private void RefreshActiveOrders(ulong selectedClientOrderId = 0)
    {
        // Step 1: a row per active order, reusing its existing row so the ComboBox keeps its selection
        Dictionary<ulong, AmendOrderWrapper> amendOrderWrappersByClientOrderId = _viewModel.ActiveOrders.ToDictionary(amendOrderWrapper => amendOrderWrapper.ClientOrderId);
        List<AmendOrderWrapper> activeAmendOrderWrappers = new();
        foreach ((OrderState orderState, OrderTarget _) in _context.EnumerateOrders())
        {
            if (orderState.OrderStateStatus != OrderStateStatus.Active)
                continue;
            Instrument instrument = _context.Primary.GetInstrument(orderState.OrderHeader.OrderId.InstrumentId);
            ulong clientOrderId = orderState.OrderHeader.OrderId;
            if (amendOrderWrappersByClientOrderId.TryGetValue(clientOrderId, out AmendOrderWrapper? amendOrderWrapper))
                amendOrderWrapper.Update(orderState, instrument);
            else
                amendOrderWrapper = new AmendOrderWrapper(orderState, instrument);
            activeAmendOrderWrappers.Add(amendOrderWrapper);
        }

        // Step 2: sorted as the order lists are, then reconciled into the bound collection
        activeAmendOrderWrappers.Sort((leftAmendOrderWrapper, rightAmendOrderWrapper) => DataGridRows.CompareOrders(
            leftAmendOrderWrapper.Instrument.Symbol, leftAmendOrderWrapper.OrderState.OrderProfile.Ticks,
            rightAmendOrderWrapper.Instrument.Symbol, rightAmendOrderWrapper.OrderState.OrderProfile.Ticks));
        _viewModel.ActiveOrders.ReconcileRows(activeAmendOrderWrappers);

        // Step 3: the asked selection; the same row again changes nothing
        _viewModel.SelectedOrderToAmend = _viewModel.ActiveOrders.FirstOrDefault(amendOrderWrapper => amendOrderWrapper.ClientOrderId == selectedClientOrderId);
    }

    /// A ladder click: on the Position tab sets Ticks From to the price's distance from the reference (0 at or past it), else the price.
    private void OnLadderTickSelected(int ticks)
    {
        // Step 1: Create and Amend take the price
        if (!_viewModel.IsPositionMode)
        {
            _viewModel.TicksInput = ticks;
            return;
        }

        // Step 2: the Position tab takes the distance, when there is a side and a reference
        Instrument? activeLadderInstrument = _viewModel.ActiveLadderInstrument;
        if (activeLadderInstrument != null && ContextManager.ServerContext.TryReadMarketByPrice64(activeLadderInstrument.InstrumentId, out MarketByPrice64 marketByPrice64)
            && TryGetPositionOrderReference(activeLadderInstrument.InstrumentId, in marketByPrice64, out int sign, out int referenceTicks))
            _viewModel.TicksFrom = Math.Max(0, sign * (referenceTicks - ticks));
    }

    /// Scrolls the ladder; the next refresh pass (within 100 ms) draws it.
    private void OnLadderPointerWheelChanged(object? sender, PointerWheelEventArgs pointerWheelEventArgs)
    {
        _ladderScrollOffset += (int)pointerWheelEventArgs.Delta.Y;
        pointerWheelEventArgs.Handled = true;
    }

    /// A middle click centres the ladder on the book; the next refresh pass (within 100 ms) draws it.
    private void OnLadderPointerPressed(object? sender, PointerPressedEventArgs pointerPressedEventArgs)
    {
        if (!pointerPressedEventArgs.GetCurrentPoint(LadderControl).Properties.IsMiddleButtonPressed)
            return;
        ScrollToMiddle();
        pointerPressedEventArgs.Handled = true;
    }

    // --- Buttons ---
    private void OnPriceUp(object? sender, RoutedEventArgs e) => _viewModel.AdjustTicks(1);
    private void OnPriceDown(object? sender, RoutedEventArgs e) => _viewModel.AdjustTicks(-1);
    private void OnQtyUp(object? sender, RoutedEventArgs e) => _viewModel.AdjustQuantity(1);
    private void OnQtyDown(object? sender, RoutedEventArgs e) => _viewModel.AdjustQuantity(-1);
    private void OnTargetPositionQuantityUp(object? sender, RoutedEventArgs e) => _viewModel.TargetPositionQuantity++;
    private void OnTargetPositionQuantityDown(object? sender, RoutedEventArgs e) => _viewModel.TargetPositionQuantity--;
    private void OnQuantityPerLevelUp(object? sender, RoutedEventArgs e) => _viewModel.QuantityPerLevel++;
    private void OnQuantityPerLevelDown(object? sender, RoutedEventArgs e) => _viewModel.QuantityPerLevel--;
    private void OnTicksFromUp(object? sender, RoutedEventArgs e) => _viewModel.TicksFrom++;
    private void OnTicksFromDown(object? sender, RoutedEventArgs e) => _viewModel.TicksFrom--;
    private void OnCreepIntervalSecondsUp(object? sender, RoutedEventArgs e) => _viewModel.CreepIntervalSeconds++;
    private void OnCreepIntervalSecondsDown(object? sender, RoutedEventArgs e) => _viewModel.CreepIntervalSeconds--;

    private void OnSendCreateClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedInstrumentPosition == null || _viewModel.TicksInput == null || _viewModel.QuantityInput == null || _viewModel.QuantityInput == 0)
            return;

        OrderTarget target = new OrderTarget()
        {
            OrderHeader = new()
            {
                // template: Client.Create stamps ClientId/StrategyId authoritatively before allocation
                OrderId = new OrderId
                {
                    ClientId = _context.Manual.Context.ClientId,
                    InstrumentId = _viewModel.SelectedInstrumentPosition.Instrument.InstrumentId,
                },
                Seq = 1,
            },
            OrderProfile = new(_viewModel.TicksInput.Value, _viewModel.QuantityInput.Value),
            OrderTargetAction = OrderTargetAction.Create,
        };

        _context.Manual.OnOrderTarget(ref target);
    }

    private void OnSendAmendClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedOrderToAmend == null || !_viewModel.SelectedOrderToAmend.IsAmendable || _viewModel.TicksInput == null || _viewModel.QuantityInput == null)
            return;

        var state = _viewModel.SelectedOrderToAmend.OrderState;

        int workingQuantity = _viewModel.QuantityInput.Value;
        int newQuantity = state.QuantityFilled + workingQuantity;

        OrderProfile orderProfile = new OrderProfile(_viewModel.TicksInput.Value, newQuantity);
        OrderTarget target = new OrderTarget
        {
            OrderHeader = state.OrderHeader,
            OrderProfile = orderProfile,
            OrderTargetAction = orderProfile.IsReduceOf(in state.OrderProfile) ? OrderTargetAction.Reduce : OrderTargetAction.Replace
        };
        _context.Manual.OnOrderTarget(ref target);
    }

    private void OnSendCancelClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedOrderToAmend == null) return;
        OrderTarget cancelOrderTarget = _viewModel.SelectedOrderToAmend.OrderState.NewCancel();
        _context.Manual.OnOrderTarget(ref cancelOrderTarget);
    }

    // Sets the target to flat; Send Target sends it.
    private void OnExitPositionClick(object? sender, RoutedEventArgs e) => _viewModel.TargetPositionQuantity = 0;

    private void OnSendPositionOrderTargetClick(object? sender, RoutedEventArgs e) => SendPositionOrderTarget(OrderStateStatus.Active);

    private void OnCancelPositionOrderTargetClick(object? sender, RoutedEventArgs e) => SendPositionOrderTarget(OrderStateStatus.Done);

    /// Sends the Position tab's target for the workspace strategy's position in the instrument: Active to work it, Done to cancel it.
    /// The server numbers it and writes the row; the status line shows when the algo picks it up.
    private void SendPositionOrderTarget(OrderStateStatus positionOrderTargetStatus)
    {
        // Step 1: the server polls the target's execution channel only once the manual client holds the instrument
        Instrument? instrument = _viewModel.SelectedInstrumentPosition?.Instrument;
        if (instrument == null)
            return;
        _context.AllocatePositionToManualClient(instrument.InstrumentId);

        // Step 2: sent under a template id: this desk's manual client, the workspace's strategy, the instrument
        OrderId orderId = new OrderId { ClientId = _context.Manual.Context.ClientId, StrategyId = _context.Primary.StrategyId, InstrumentId = instrument.InstrumentId };
        PositionOrderTarget positionOrderTarget = _viewModel.NewPositionOrderTarget(orderId, positionOrderTargetStatus);
        _context.Manual.OnPositionOrderTarget(in positionOrderTarget);
    }

    public string? SaveStateJson() => null;
    public void LoadStateJson(string? json) { }

    public void Dispose() => _refreshTimer?.Dispose();
}
