//BEGIN_FILE HFT/Provider/Client.cs
using Data;
using Execution;
using Socket;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Tools;
using System;
using System.Threading;

namespace Provider;

public sealed class ManualClient : Client, IManualClient
{
    // Set only when shadowing an algo; null for a server workspace, which has no algo behind it.
    // Kept solely so Dispose releases what this client opened — ContextManager owns the ServerContext.
    private readonly ClientContext? _algoContext;

    // Manual orders book to the principal's position: a strategy's, or, from a server workspace, the server's own (strategy 0, the
    // ServerStrategy). Their ids say IsManual: that is what makes the RiskLayer treat them as human intervention rather than algo
    // flow (no stop gate, no algo rate limit).
    private readonly int _strategyId;
    public override int StrategyId() => _strategyId;

    private Bitset64 _isOrderActive = new Bitset64();   // this client's block of 64 manual order rows: the slots in use, over every position
    private readonly HashSet<(int StrategyId, int InstrumentId)> _allocatedPositions = new();   // the positions this client may send on: the server reads its channel there (owner thread)

    // Thread-safe entry queue. Callers enqueue from any thread via OnOrderTarget/OnControlAlgoStatus;
    // the owner thread drains via WriteSocket() before each ReadSocket(), so the socket and
    // _isOrderActive bitset only ever see a single mutator.
    private readonly ConcurrentQueue<Action> _writeQueue = new();

    private const int s_maximumGuiCount = 8;   // Why: each GUI name holds one of the server's 64 client ids for the week (Persistance)
    private const int s_maximumNotReadyWaitSeconds = 5;   // Why: a cancel normally completes in milliseconds; longer means the exchange is out, and a GUI must still open

    // Opens the first GUI name no live GUI holds, for a principal (a strategy, or the server for a server workspace):
    // "<principal>_GUI<firstGuiNumber>", then the next number, wrapping round; throws after all 8. A name whose previous GUI's orders are
    // still being cancelled is asked again once a second for up to 5 s before the next number is tried. On a remote desk (the Remote
    // Mirror answers RemoteDesk) the name is opened as a RemoteClient, a pass-through to the ManualClient the Mirror runs beside the
    // server. A Workspace rebuilt on a restarted server asks for its own number first, so two Workspaces never swap names.
    public static IManualClient Open(string principalName, string serverName, int firstGuiNumber = 0)
    {
        bool _isRemoteDesk = false;
        int _guiAttempt = 0;   // numbers tried after the first; wraps past the last, so a window starting high can still take a lower one
        int _notReadyWaitSeconds = 0;
        while (true)
        {
            string guiName = GetGuiName(principalName, (firstGuiNumber + _guiAttempt) % s_maximumGuiCount, _isRemoteDesk);
            try
            {
                return _isRemoteDesk ? new RemoteClient(guiName, serverName) : new ManualClient(guiName, principalName, serverName);
            }
            catch (ConnectRefusedException connectRefusedException) when (connectRefusedException.ConnectRefusal == ConnectRefusal.RemoteDesk)
            {
                // Why: only a live Remote Mirror gives this answer, so no stale file or flag can make a Workspace remote
                _isRemoteDesk = true;
            }
            catch (ConnectRefusedException connectRefusedException) when (connectRefusedException.ConnectRefusal == ConnectRefusal.NotReady
                && _notReadyWaitSeconds < s_maximumNotReadyWaitSeconds)
            {
                // Why: the server is cancelling the last GUI's orders (each ask re-sends them); a new number would take another of the week's client ids
                Console.WriteLine($"ManualClient.Open: {guiName} waits for its previous orders to be cancelled");
                _notReadyWaitSeconds++;
                Thread.Sleep(1000);
            }
            catch (ConnectRefusedException connectRefusedException) when (connectRefusedException.ConnectRefusal is ConnectRefusal.AlreadyConnected or ConnectRefusal.NotReady
                && _guiAttempt < s_maximumGuiCount - 1)
            {
                _guiAttempt++;
                _notReadyWaitSeconds = 0;
            }
        }
    }

    // GUI number n of a principal: "<principal>_GUI<n>"; on a remote desk "<principal>_GUI<n>@<machine>", a name no Workspace elsewhere can hold.
    public static string GetGuiName(string principalName, int guiNumber, bool isRemoteDesk) => $"{principalName}_GUI{guiNumber}{(isRemoteDesk ? "@" + Platform.Name : "")}";

    // The principal a remote desk's GUI name serves (the name before its "_GUI<n>@<machine>") and its number n; false for a name
    // that is no remote GUI's.
    public static bool TryParseRemoteGuiName(string remoteGuiName, out string principalName, out int guiNumber)
    {
        int suffixIndex = GetGuiSuffixIndex(remoteGuiName, remoteGuiName.LastIndexOf('@'), out guiNumber);
        principalName = suffixIndex > 0 ? remoteGuiName[..suffixIndex] : "";
        return suffixIndex > 0;
    }

    // True for any GUI's name, beside the server ("<principal>_GUI<n>") or on a remote desk ("<principal>_GUI<n>@<machine>").
    public static bool IsGuiName(string clientName)
    {
        int machineIndex = clientName.LastIndexOf('@');
        return GetGuiSuffixIndex(clientName, machineIndex > 0 ? machineIndex : clientName.Length, out _) > 0;
    }

    // Where the "_GUI<n>" that ends at nameEnd starts, with its n; -1 (n 0) when the name has none there.
    private static int GetGuiSuffixIndex(string name, int nameEnd, out int guiNumber)
    {
        int suffixIndex = nameEnd > 0 ? name.LastIndexOf("_GUI", nameEnd - 1, StringComparison.Ordinal) : -1;
        guiNumber = 0;
        bool isGuiSuffix = suffixIndex > 0 && int.TryParse(name.AsSpan(suffixIndex + 4, nameEnd - suffixIndex - 4), out guiNumber);
        return isGuiSuffix ? suffixIndex : -1;
    }

    // A GUI client named guiName, booking to principalName: the server (server mode, the ServerStrategy) or a strategy.
    public ManualClient(string guiName, string principalName, string serverName) : base(guiName, serverName)
    {
        try
        {
            Context principal;
            if (principalName == serverName)
            {
                principal = ContextManager.ServerContext;
                _strategyId = OrderIdAllocator.ServerStrategyId;
            }
            else
            {
                _algoContext = new ClientContext(principalName, serverName, Access.Read);
                principal = _algoContext;
                _strategyId = _algoContext.ClientId;
            }

            // Subscribe the GUI client to the same instruments the principal trades. GetInstrument blocks
            // per instrument (opens its ring, applies the snapshot) — serial, so the single join buffer is safe.
            foreach(int instrumentId in principal.InstrumentIds)
            {
                GetInstrument(principal.GetInstrument(instrumentId).Header.State.InstrumentHeaderId);
            }
            // and may send wherever the principal holds a position: its manual orders and controls travel on those instruments' channels
            foreach (int instrumentId in principal.PositionInstrumentIds)
                EnsurePositionAllocated(_strategyId, instrumentId);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    // Any-thread API: enqueue and return. Result flows back via OrderState/OrderRejected events
    // when the owner thread processes the queue in WriteSocket().
    public override bool OnOrderTarget(ref OrderTarget orderTarget)
    {
        OrderTarget copy = orderTarget;
        _writeQueue.Enqueue(() => base.OnOrderTarget(ref copy));
        return true;
    }

    // Each control travels on its position's instrument's execution channel, so the CoreGroup thread that owns the row it changes
    // applies it; the row shows the result, and the server posts a changed limit or switch back.
    private void EnqueueControl<T>(OrderId orderId, T control) where T : unmanaged
    {
        _writeQueue.Enqueue(() =>
        {
            EnsurePositionAllocated(orderId);
            _socket.Write(Context.GetCoreGroupId(orderId), in control);
        });
    }

    public void OnControlAlgoStatus(in ControlAlgoStatus controlAlgoStatus) => EnqueueControl(controlAlgoStatus.OrderId, controlAlgoStatus);

    // A risk-limit edit: config fields only.
    public void OnControlRiskLimit(in ControlRiskLimit controlRiskLimit) => EnqueueControl(controlRiskLimit.OrderId, controlRiskLimit);

    // Asks for new limits or answers a waiting ask.
    public void OnRiskLimitRequest(in RiskLimitRequest riskLimitRequest) => EnqueueControl(riskLimitRequest.OrderId, riskLimitRequest);

    // A position transfer between two books. Why the to book's position first: Logging's tap names both from the server's replies.
    public void OnControlTransferPosition(in ControlTransferPosition controlTransferPosition)
    {
        OrderId toOrderId = controlTransferPosition.ToOrderId;
        _writeQueue.Enqueue(() => EnsurePositionAllocated(toOrderId));
        EnqueueControl(controlTransferPosition.FromOrderId, controlTransferPosition);
    }

    // Sets or cancels a strategy's position order target.
    public void OnPositionOrderTarget(in PositionOrderTarget positionOrderTarget) => EnqueueControl(positionOrderTarget.OrderHeader.OrderId, positionOrderTarget);

    // Asks the server for the position the first time this client sends anything on it: the server then reads this client's channel in
    // the instrument's CoreGroup, and its reply tells Logging which symbol and strategy the position's id stands for. A server
    // workspace asks for a strategy's position when it first acts on one of its orders. Blocks on the admin echo; owner thread.
    private void EnsurePositionAllocated(OrderId orderId) => EnsurePositionAllocated(Context.GetStrategyId(orderId), Context.GetInstrumentId(orderId));

    private void EnsurePositionAllocated(int strategyId, int instrumentId)
    {
        if (_allocatedPositions.Contains((strategyId, instrumentId)))
            return;
        GetInstrument(ContextManager.ServerContext.GetInstrument(instrumentId).Header.State.InstrumentHeaderId);
        AllocatePosition(strategyId, instrumentId, OrderIdAllocator.DefaultOrdersPerPosition);
        _allocatedPositions.Add((strategyId, instrumentId));
    }

    // Any-thread API: allocate an instrument to this GUI client. The first allocation of an
    // instrument is what makes the server open its data feed, so this is how a workspace lights up
    // a book it wants to ladder. GetInstrument blocks on the admin echo, so it runs on the owner
    // thread via the write queue like every other socket mutation; the server side is idempotent,
    // and SubscribeInstrumentData is a no-op here — the GUI reads the server's book directly.
    // The instrument and its data only: no position, so no order or control can be sent on it yet.
    public void OnAllocateInstrument(int instrumentHeaderId)
    {
        _writeQueue.Enqueue(() => GetInstrument(instrumentHeaderId));
    }

    // Any-thread API: the principal's position in an instrument, allocating the instrument first if need be, so that this client's
    // manual orders and controls travel on the instrument's channel. A server workspace's ask makes the server's position; a
    // strategy's is only ever made by the strategy, so the server refuses one it does not hold. Owner thread, as OnAllocateInstrument.
    public void OnAllocatePosition(int instrumentHeaderId)
    {
        _writeQueue.Enqueue(() => EnsurePositionAllocated(_strategyId, GetInstrument(instrumentHeaderId).InstrumentId));
    }

    // Owner thread drains pending mutations. Call before ReadSocket() each tick.
    public void WriteSocket()
    {
        while (_writeQueue.TryDequeue(out Action? action))
            action();
    }

    // The GUI reads the server's authoritative book directly (ContextManager.ServerContext) at refresh —
    // it never subscribes to the process's feed or maintains a replica.
    protected override void SubscribeInstrumentData(Instrument instrument)
    {
    }

    // The id addresses the row globally, so acting on someone else's working order needs no second
    // context — which is what lets a server workspace cancel any client's order, and amend a non-algo one.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected override bool Amend(ref OrderTarget orderTarget)
    {
        OrderId orderId = orderTarget.OrderHeader.OrderId;
        // The algo owns its orders' targets: a reduce or replace would be undone on its next tick and is invisible to its RiskLayer. A cancel may still intervene.
        if (orderTarget.OrderTargetAction != OrderTargetAction.Cancel && orderId.IsAlgoOrder())
            throw new InvalidOperationException($"ManualClient cannot amend algo order {orderId}: an algo's orders are cancel-only from the GUI.");
        ref readonly OrderTarget existingOrderTarget = ref Context.GetOrderTarget(orderId).GetReadonlyRef();
        if (existingOrderTarget.OrderHeader.OrderId != orderId)
        {
            return false;
        }
        // A cancel of an algo order jumps far past the algo's own seqs, as Server.TryCloseOutOrders does, so a racing algo amend never shares its seq.
        int seq = existingOrderTarget.OrderHeader.Seq + (orderId.IsAlgoOrder() ? Execution.OrderTarget.s_foreignCancelSeqJump : 1);
        orderTarget.OrderHeader.Seq = Math.Max(seq, orderTarget.OrderHeader.Seq);
        return Send(ref orderTarget);
    }

    protected override bool Send(ref OrderTarget orderTarget)
    {
        EnsurePositionAllocated(orderTarget.OrderHeader.OrderId);
        if (Validate(ref orderTarget, out Bitset64 orderRejectedReasons))
        {
            OrderId orderId = orderTarget.OrderHeader.OrderId;
            // Only my own slots are mine to write; a foreign order's target row belongs to its owner.
            if (orderId.ClientId == _clientId)
            {
                Context.GetOrderTarget(orderId).Write(in orderTarget);
            }
            _socket.Write(Context.GetCoreGroupId(orderId), in orderTarget);
            return true;
        }
        else
        {
            Reject(in orderTarget, orderRejectedReasons, OrderRejectedSource.Client);
            return false;
        }
    }

    protected override bool TryAllocateOrderId(ref OrderId orderId) => OrderIdAllocator.TryAllocate(ref _isOrderActive, OrderIdAllocator.MaxOrdersPerPosition, ref orderId);

    protected override void OnCreateSent(OrderId orderId) { }   // no row of slots to publish: the widgets list this GUI's own orders by their target rows

    protected override void OnOrderDone(OrderId orderId) => _isOrderActive.Clear(orderId.LocalArrayIndex);

    protected override bool IsRiskEvent(in OrderState orderState) => false;   // a manual order's risk is the server's to track (see RiskLayer.ValidateOrder)

    public override void Dispose()
    {
        base.Dispose();
        _algoContext?.Dispose();
    }

}

public sealed class AlgoClient : Client
{


    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override int StrategyId() => _clientId;

    public AlgoClient(string clientName, string serverName) : base(clientName, serverName)
    {
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected override bool Amend(ref OrderTarget orderTarget)
    {
        //using Latency latency = new Latency((int)CallId.ClientAmend);

        ref readonly OrderTarget existingOrderTarget = ref Context.GetOrderTarget(orderTarget.OrderHeader.OrderId).GetReadonlyRef();

        if (existingOrderTarget.OrderHeader.OrderId != orderTarget.OrderHeader.OrderId)
        {
            return false;
        }
        orderTarget.OrderHeader.Seq = Math.Max(existingOrderTarget.OrderHeader.Seq + 1, orderTarget.OrderHeader.Seq);

        return Send(ref orderTarget);

    }

    // An algo's order slots are its position's: each position has its own block (see Spec.md "Order rows").
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Position GetPosition(OrderId orderId) => Context.GetPosition(Context.GetInstrumentId(orderId));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected override bool TryAllocateOrderId(ref OrderId orderId) => GetPosition(orderId).TryAllocateOrderId(ref orderId);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected override void OnCreateSent(OrderId orderId) => GetPosition(orderId).OnOrderActive();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected override void OnOrderDone(OrderId orderId) => GetPosition(orderId).OnOrderDone(orderId.LocalArrayIndex);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected override bool IsRiskEvent(in OrderState orderState) => GetPosition(orderState.OrderHeader.OrderId).IsRiskEvent(in orderState);
}

public delegate void OrderRejectedHandler(in OrderRejected orderRejected);
public delegate void OrderTargetHandler(in OrderTarget orderTarget);
public delegate void OrderStatedHandler(in OrderState orderState);
public delegate void PositionHeaderHandler(in PositionHeader positionHeader);
public delegate void FillHandler(in Fill fill);


public abstract class Client
{
    public Timestamp ExchangeTimestamp { get; set; } = Clock.Now;
    public Timestamp NicTimestamp { get; set; } = Clock.Now;

    public event OrderRejectedHandler? OrderRejected;
    public event OrderStatedHandler? OrderState;
    public event OrderTargetHandler? OrderTarget;
    public event PositionHeaderHandler? PositionHeader;
    public event Action<Instrument>? Instrument;


    public event FillHandler? Fill;
    private bool _isDisposed = false;

    public RiskLayer RiskLayer { get; }
    public string ClientName { get; }
    public string ServerName { get; }

    public ClientContext Context { get; }
    protected readonly ClientSocket _socket;
    private readonly int _serverProcessId;   // the server this client connected to; a restarted server posts another

    /// True while the server this client connected to is running and still owns the header; false once it has stopped or been replaced (see Spec.md "A strategy ends when its server goes").
    public bool IsServerAlive => ProcessId.IsAlive(_serverProcessId) && Context.ServerHeader.GetReadonlyRef().ServerProcessId == _serverProcessId;

    // CoreGroupIds of the instruments this client has allocated => which execution channels ReadExecution drains.
    private Bitset64 _coreGroupIds = new Bitset64();

    // The process's market data once this client has got an instrument (strategy live-delta path); null for a GUI, which
    // reads the server's book directly.
    private InstrumentFeed? _instrumentFeed;
    private readonly IdSet _instrumentIds = null!;           // the instruments GetInstrument has set up in this process; an algo client is subscribed to each on the feed
    private readonly IdSet _positionInstrumentIds = null!;   // the instruments GetPosition has set up a position in, in this process

    // One ReadSocket pass = phase 1 (fold every queued message into the images) then phase 2 (one
    // callback per changed book/position, on the final state) — see Spec.md.
    private readonly IdSet _dirtyPositionInstrumentIds = null!;

    protected int _clientId = -1;
    private readonly uint _firstGeneration;   // of the orders this process sends: one below it is an earlier process's, never reserved here

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public abstract int StrategyId();
    public int ClientId() => _clientId;

    public Client(string clientName, string serverName)
    {
        ClientName = clientName;
        ServerName = serverName;

        // Why: an algo starts each simulation run with an empty audit; a GUI never touches audit files (it can restart within a run) and
        // creates no folder before the server accepts its name: a desk's first try is refused RemoteDesk, its ClientContext makes the folder
        string auditDirectoryPath = Provider.Context.GetAuditDirectoryPath(ClientName);
        if (Clock.Mode == ClockMode.Simulation && this is AlgoClient && Directory.Exists(auditDirectoryPath))
        {
            foreach (string filePath in Directory.EnumerateFiles(auditDirectoryPath))
            {
                File.Delete(filePath);
            }
        }

        // Channel 0 is admin; channels 1..7 are per-CoreGroupId execution channels, the same eight on every ring (see SocketChannel).
        _socket = new ClientSocket(ClientName, ServerName, SocketChannel.ChannelLengths, SocketChannel.ChannelLengths);
        _clientId = _socket.Connect();
        _firstGeneration = OrderIdAllocator.RaiseGeneration();

        // Why: once connected, the server holds this name's socket open and answers no second connect under the name
        // until it closes; a throw below must close it, or a retry in the same process is refused AlreadyConnected (see Spec.md "Remote workspaces")
        try
        {
            Context = new ClientContext(ClientName, ServerName, Access.Write);
            _serverProcessId = Context.ServerHeader.GetReadonlyRef().ServerProcessId;

            RiskLayer = new RiskLayer(Context, OrderRejectedSource.Client);
            int instrumentIdsCapacity = Context.ServerHeader.GetReadonlyRef().InstrumentIdsCapacity;
            _instrumentIds = new IdSet(instrumentIdsCapacity);
            _positionInstrumentIds = new IdSet(instrumentIdsCapacity);
            _dirtyPositionInstrumentIds = new IdSet(instrumentIdsCapacity);

            // The server admitted this process only once every previous order was Done (Server.IsClientReady): skip what is queued for them.
            _socket.Recover();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public ReadOnlySpan<byte> ReadAdmin()
    {
        ReadOnlySpan<byte> rsrc;
        while (_socket.TryRead(SocketChannel.Admin, out rsrc) != ReadStatus.New)
        {
            Thread.Sleep(1);
        }
        return rsrc;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int OnClientAllocated(in AllocateClient allocate)
    {
        return allocate.ClientId;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Instrument GetInstrument(int instrumendHeaderId)
    {
        if (Context.TryGetInstrumentId(instrumendHeaderId, out int instrumentId) && _instrumentIds[instrumentId])
            return Context.GetInstrument(instrumentId);

        // Legged header ⇒ onboard the legs first through this same entry (admin round-trip each,
        // if needed). The early-return above makes it exactly-once: rolling with a spread whose
        // leg is already traded onboards nothing twice. Header-based — the instrument may not
        // exist yet — and runs on the allocated-but-not-onboarded path too.
        if (Context.GetInstrumentHeader(instrumendHeaderId).GetReadonlyRef().Definition.InstrumentType == InstrumentType.Spread)
        {
            LeggedHeader leggedHeader = Context.GetInstrumentHeader(instrumendHeaderId).GetReadonlyRef().AsLegged();
            // Only a two-leg +1/-1 calendar is modelled (Spread builds its risk legs that way); refused here so the request never reaches the server.
            if (leggedHeader.LegCount != 2 || Math.Abs(leggedHeader.Legs[0].Weight) != 1 || leggedHeader.Legs[0].Weight != -leggedHeader.Legs[1].Weight)
                throw new NotImplementedException($"Spread {instrumendHeaderId}: only a two-leg +1/-1 calendar is supported");
            foreach (ref readonly LegHeader legHeader in leggedHeader.Legs)
                GetInstrument(legHeader.InstrumentHeaderId);
        }

        if (!Context.TryGetInstrumentId(instrumendHeaderId, out instrumentId))
        {
            ref readonly InstrumentHeader instrumentHeader = ref Context.GetInstrumentHeader(instrumendHeaderId).GetReadonlyRef();
            AllocateInstrument allocateInstrument = new AllocateInstrument()
            {
                InstrumentHeaderId = instrumendHeaderId,
                ClientId = _clientId,
                Symbol = instrumentHeader.Symbology.Symbol,
            };
            _socket.Write(SocketChannel.Admin, in allocateInstrument);
            ReadOnlySpan<byte> rsrc = ReadAdmin();
            allocateInstrument = MemoryMarshal.AsRef<AllocateInstrument>(rsrc);
            instrumentId = allocateInstrument.InstrumentId;
            if (instrumentId < 0)
                throw new InvalidOperationException($"Client.GetInstrument: {allocateInstrument.Symbol} refused by server {ServerName}; see the server's log for why");
        }
        return OnInstrumentAllocated(instrumentId);
    }

    private Instrument OnInstrumentAllocated(int instrumentId)
    {
        Instrument instrument = Context.GetInstrument(instrumentId);
        SubscribeInstrumentData(instrument);
        _instrumentIds.Set(instrumentId);
        Instrument?.Invoke(instrument);
        return instrument;
    }

    /// This strategy's position in an instrument it got with GetInstrument, with orderRowCount working orders at once (1 to 64). The
    /// first time, the server allocates it (its position, risk-limit and working-risk rows, its block of order rows, and the instrument's
    /// execution channel); until then the instrument is data only and an order on it is refused. A spread's legs first, each with as many;
    /// a leg that has a position already keeps what it has. Throws when the position was allocated with fewer: the number is fixed for
    /// the week (see Spec.md "Order rows"). Blocks on the admin echo: startup or a roll, never the hot path.
    public Position GetPosition(int instrumentId, int orderRowCount = OrderIdAllocator.DefaultOrdersPerPosition)
    {
        if ((uint)(orderRowCount - 1) >= OrderIdAllocator.MaxOrdersPerPosition)
            throw new ArgumentOutOfRangeException(nameof(orderRowCount), $"Client.GetPosition: {orderRowCount} order rows, must be 1 to {OrderIdAllocator.MaxOrdersPerPosition}; ask for the most orders the position may have working at once");
        Position position = GetPositionWithAnyOrderRowCount(instrumentId, orderRowCount);
        if (position.OrderRowCount < orderRowCount)
            throw new InvalidOperationException($"Client.GetPosition: {position.Instrument.Symbol} has {position.OrderRowCount} order rows, must have the {orderRowCount} asked for; ask for it before a spread of it, or wait for the server's weekly reset");
        return position;
    }

    // Whatever block of order rows the position was first given: what a spread's leg takes.
    private Position GetPositionWithAnyOrderRowCount(int instrumentId, int orderRowCount)
    {
        // Step 1: set up already in this process
        if (_positionInstrumentIds[instrumentId])
            return Context.GetPosition(instrumentId);

        // Step 2: a spread's legs first
        Instrument instrument = Context.GetInstrument(instrumentId);
        if (instrument.Header.Definition.InstrumentType == InstrumentType.Spread)
        {
            foreach (ref readonly LegHeader legHeader in Context.GetInstrumentHeader(instrument.Header.State.InstrumentHeaderId).GetReadonlyRef().AsLegged().Legs)
                GetPositionWithAnyOrderRowCount(Context.GetInstrumentHeader(legHeader.InstrumentHeaderId).GetReadonlyRef().State.InstrumentId, orderRowCount);
        }

        // Step 3: the server's, then this process's
        AllocatePosition(StrategyId(), instrumentId, orderRowCount);
        Position position = Context.GetPosition(instrumentId);
        RiskLayer.OnPosition(position);
        _positionInstrumentIds.Set(instrumentId);
        return position;
    }

    // Asks the server for a strategy's position in an instrument and waits for its reply. Why every process asks, the position there
    // or not: the server reads this client's channel in the CoreGroup from then on, and Logging's tap learns the position's names from the reply.
    protected void AllocatePosition(int strategyId, int instrumentId, int orderRowCount)
    {
        Instrument instrument = Context.GetInstrument(instrumentId);
        AllocatePosition allocatePosition = new AllocatePosition()
        {
            ClientId = _clientId,
            StrategyId = strategyId,
            InstrumentHeaderId = instrument.Header.State.InstrumentHeaderId,
            InstrumentId = instrumentId,
            OrderRowCount = orderRowCount,
        };
        _socket.Write(SocketChannel.Admin, in allocatePosition);
        if (MemoryMarshal.AsRef<AllocatePosition>(ReadAdmin()).InstrumentId < 0)
            throw new InvalidOperationException($"Client.AllocatePosition: {instrument.Symbol} refused by server {ServerName}; see the server's log for why");
        _coreGroupIds.Set(instrument.Header.State.CoreGroupId);

        // Why the wait: a position the server loaded by itself gets its order rows from its CoreGroup's thread, just after this reply
        Timestamp waitingSince = Timestamp.UtcNow;
        while (strategyId == _clientId && Context.GetPositionHeader(instrumentId).GetReadonlyRef().OrderRowCount == 0)
        {
            Thread.Sleep(1);
            Timestamp now = Timestamp.UtcNow;
            if ((now - waitingSince).TotalSeconds <= 3)
                continue;
            waitingSince = now;
            Console.WriteLine($"Client.AllocatePosition: waiting for {ServerName}'s CoreGroup {instrument.Header.State.CoreGroupId} thread to give {instrument.Symbol} its order rows; check that it runs");
        }
    }

    // Strategy: subscribe the instrument on the process's feed, which opens its ring and seeds its book for the first client that asks.
    // The GUI overrides this to a no-op (it reads the server's book directly, never a ring/replica). Once per instrument: GetInstrument returns early for one in _instrumentIds.
    protected virtual void SubscribeInstrumentData(Instrument instrument)
    {
        _instrumentFeed = ContextManager.InstrumentFeed;
        _instrumentFeed.Subscribe(this, instrument);
    }

    /// One pass of a process whose only algo client this is: its orders and fills, the process's market data, then one
    /// callback per changed book and position. A process with several clients runs the four steps itself, the feed's once
    /// (see Spec.md "One feed per process").
    public void ReadSocket()
    {
        ReadExecution();
        InstrumentFeed? instrumentFeed = _instrumentFeed;
        if (instrumentFeed != null)
        {
            instrumentFeed.ReadInstrumentData();
            instrumentFeed.RaiseChanged();
        }
        RaisePositionsChanged();
    }

    /// Phase 1, this client's part: folds every queued order state, reject, fill and position of its execution channels into its images.
    public void ReadExecution()
    {
        ReadOnlySpan<byte> rsrc;
        ReadStatus readStatus;

        // Drain each execution channel this client uses (channel index == CoreGroupId).
        Bitset64 coreGroupIds = _coreGroupIds;
        while (!coreGroupIds.IsEmpty)
        {
            int coreGroupId = coreGroupIds.LowestSet;
            coreGroupIds.Clear(coreGroupId);
            while (true)
            {
                using (Latency latency = new Latency(CallId.ClientReadExecution))
                {
                    readStatus = _socket.TryRead(coreGroupId, out rsrc);
                    if (readStatus != ReadStatus.New)
                    {
                        latency.Cancel();
                        break;
                    }
                }
                OnSocketMessage(rsrc);
            }
        }
    }

    /// Phase 2, this client's part: one callback per position that changed, on its final state.
    public void RaisePositionsChanged()
    {
        foreach (int instrumentId in _dirtyPositionInstrumentIds)
            Context.GetPosition(instrumentId).RaiseChanged();
        _dirtyPositionInstrumentIds.ClearAll();
    }

    public ulong States { get; private set; }
    public ulong Rejections { get; private set; }
    public ulong Targets { get; private set; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void OnSocketMessage(ReadOnlySpan<byte> rsrcObj)
    {
        byte type = rsrcObj[0];
        switch (type)
        {
            case (byte)OrderType.OrderState:
                States += 1;
                OnOrderState(rsrcObj);
                break;
            case (byte)OrderType.OrderRejected:
                Rejections += 1;
                OnOrderRejected(rsrcObj);
                break;
            case (byte)OrderType.Fill:
                OnFill(rsrcObj);
                break;
            case (byte)OrderType.Position:
                OnPositionHeader(rsrcObj);
                break;
            case (byte)OrderType.OrderTarget:   // a cancel the server sent (a user's stop, or this client's previous process): recorded by the audit, nothing to apply
                break;
            case (byte)OrderType.RiskLimit:     // an edit of this strategy's limit, sent so the audit keeps its file: the row itself is in shared memory
                break;
            case (byte)OrderType.PositionOrderTarget:   // a target for this strategy's algo, sent so the audit keeps it: the algo reads the row in shared memory
                break;
            default:
                throw new NotImplementedException($"Unknown message type: {type}");
        }
    }

    


    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void OnFill(ReadOnlySpan<byte> rsrcObj)
    {
        ref readonly Fill fill = ref MemoryMarshal.AsRef<Fill>(rsrcObj);
        NicTimestamp = fill.OrderHeader.NicTimestamp;
        ExchangeTimestamp = fill.OrderHeader.ExchangeTimestamp;
        // Every fill on this channel is this strategy's and moves its position; only this client's own orders were reserved here.
        bool isReserved = fill.OrderHeader.OrderId.ClientId == _clientId && fill.OrderHeader.OrderId.Generation >= _firstGeneration;
        RiskLayer.OnFill(in fill, isReserved);
        Position position = Context.GetPosition(Context.GetInstrumentId(fill.OrderHeader.OrderId));
        int productGroupId = position.Instrument.ProductGroupId;
        // Why not a transfer's: the server moved a position between books, the exchange traded nothing (see Spec.md "Position transfer")
        if (fill.FillType != FillType.Transfer)
            Context.GetMessageEfficiency(productGroupId).GetRef().OnFill(fill.Quantity);
        position.OnFill(fill);
        Fill?.Invoke(in fill);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void OnPositionHeader(ReadOnlySpan<byte> rsrcObj)
    {
        ref readonly PositionHeader positionHeader = ref MemoryMarshal.AsRef<PositionHeader>(rsrcObj);
        NicTimestamp = positionHeader.NicTimestamp;
        ExchangeTimestamp = positionHeader.ExchangeTimestamp;
        int instrumentId = positionHeader.InstrumentId;
        Context.GetPosition(instrumentId).ApplyPositionHeader(in positionHeader);
        _dirtyPositionInstrumentIds.Set(instrumentId);
        PositionHeader?.Invoke(in positionHeader);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void OnOrderState(ReadOnlySpan<byte> rsrcObj)
    {
        ref readonly OrderState orderState = ref MemoryMarshal.AsRef<OrderState>(rsrcObj);
        NicTimestamp = orderState.OrderHeader.NicTimestamp;
        ExchangeTimestamp = orderState.OrderHeader.ExchangeTimestamp;
        OrderId orderId = orderState.OrderHeader.OrderId;
        ref OrderTarget existingOrderTarget = ref Context.GetOrderTarget(orderId).GetRef();
        if (orderId == existingOrderTarget.OrderHeader.OrderId)
        {
            // RiskLayer applies only what the server applied: an echo repeats a Done or an ack this client already saw.
            if (IsRiskEvent(in orderState))
                RiskLayer.OnOrderState(in orderState);

            if (orderState.OrderStateStatus == OrderStateStatus.Done)
            {
                existingOrderTarget.OrderTargetStatus = OrderStateStatus.Done;
                OnOrderDone(orderId);
            }
            else if (orderState.OrderHeader.Seq >= existingOrderTarget.OrderHeader.Seq)
            {
                existingOrderTarget.OrderTargetStatus = OrderStateStatus.Done;
            }
        }
        OrderState?.Invoke(in orderState);
    }

    // Where a Create's slot comes from: an algo's from its position's block, a manual one's from its client's (see Spec.md "Order rows").
    protected abstract bool TryAllocateOrderId(ref OrderId orderId);   // stamps the slot and a new generation; false when every slot is in use
    protected abstract void OnCreateSent(OrderId orderId);             // the Create went out
    protected abstract void OnOrderDone(OrderId orderId);              // the order ended, or its Create was refused here: the slot is free
    protected abstract bool IsRiskEvent(in OrderState orderState);     // whether the RiskLayer has yet to apply this state; never a manual order's
    CMEGetWeightedMessage CMEGetWeightedMessage = new CMEGetWeightedMessage();

    public virtual bool OnOrderTarget(ref OrderTarget orderTarget)
    {
        orderTarget.TriggerTimestamp = NicTimestamp;
        orderTarget.OrderHeader.NicTimestamp = Clock.Now;
        orderTarget.OrderHeader.ExchangeTimestamp = ExchangeTimestamp;

        bool sent = false;
        if (orderTarget.OrderTargetAction == OrderTargetAction.Create)
        {
            sent = Create(ref orderTarget);
        }
        else
        {
            sent = Amend(ref orderTarget);
        }
        if (sent)
        {
            Targets += 1UL;
            Instrument instrument = Context.GetInstrument(Context.GetInstrumentId(orderTarget.OrderHeader.OrderId));
            Context.GetMessageEfficiency(instrument.ProductGroupId).GetRef().Send(orderTarget.OrderTargetAction, instrument.IsFrontMonthOutright, CMEGetWeightedMessage);
            OrderTarget?.Invoke(in orderTarget);
        }
        return sent;

    }





    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected bool Create(ref OrderTarget orderTarget)
    {
        orderTarget.OrderHeader.Seq = 1;
        orderTarget.OrderTargetAction = OrderTargetAction.Create;

        ref OrderId orderId = ref orderTarget.OrderHeader.OrderId;
        orderId.ClientId = _clientId;
        orderId.IsManual = StrategyId() != _clientId;

        if (!TryAllocateOrderId(ref orderId))
        {
            Bitset64 orderRejectedReasons = new Bitset64();
            orderRejectedReasons.Set((int)OrderRejectedReason.CantAllocateClientOrderId);
            Reject(in orderTarget, orderRejectedReasons, OrderRejectedSource.Client);
            return false;
        }

        if (Send(ref orderTarget))
        {
            OnCreateSent(orderTarget.OrderHeader.OrderId);
            return true;
        }
        else
        {
            OnOrderDone(orderTarget.OrderHeader.OrderId);
            return false;
        }
    }


    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected bool Validate(ref OrderTarget orderTarget, out Bitset64 orderRejectedReasons)
    {
        //using Latency latency = new Latency((int)CallId.ClientValidate);
        bool isValid = RiskLayer.ValidateOrder(in orderTarget, out orderRejectedReasons);
        orderTarget.OrderTargetStatus = isValid ? OrderStateStatus.Active : OrderStateStatus.Done;
        return isValid;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected virtual bool Send(ref OrderTarget orderTarget)
    {
        //using Latency latency = new Latency((int)CallId.ClientSend);

        if (Validate(ref orderTarget, out Bitset64 orderRejectedReasons))
        {
            //using Latency latency1 = new Latency((int)CallId.ClientWrite);
            Context.GetOrderTarget(orderTarget.OrderHeader.OrderId).Write(in orderTarget);
            _socket.Write(Context.GetCoreGroupId(orderTarget.OrderHeader.OrderId), in orderTarget);
            return true;
        }
        else
        {
            Reject(in orderTarget, orderRejectedReasons, OrderRejectedSource.Client);
            return false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void OnOrderRejected(ReadOnlySpan<byte> bytes)
    {
        ref readonly OrderRejected orderRejected = ref MemoryMarshal.AsRef<OrderRejected>(bytes);
        NicTimestamp = orderRejected.OrderHeader.NicTimestamp;
        ExchangeTimestamp = orderRejected.OrderHeader.ExchangeTimestamp;
        ref OrderTarget orderTarget = ref Context.GetOrderTarget(orderRejected.OrderHeader.OrderId).GetRef();
        bool isSameOrder = orderRejected.OrderHeader.OrderId == orderTarget.OrderHeader.OrderId;
        bool isTargetDone = isSameOrder && orderTarget.OrderHeader.Seq == orderRejected.OrderHeader.Seq;
        if (isTargetDone)
            orderTarget.OrderTargetStatus = OrderStateStatus.Done;

        // RiskLayer releases what this client reserved for the order, discarded rejects included.
        if (isSameOrder && orderRejected.OrderHeader.OrderId.IsAlgoOrder())
            RiskLayer.OnOrderRejected(in orderRejected);

        // Non-discarded rejections raise the event regardless of source, so exchange/server
        // rejections severe enough to stop the algo reach the AlertManager too.
        if (orderRejected.IsDiscarded)
            return;

        OrderRejected?.Invoke(in orderRejected);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected void Reject(in OrderTarget orderTarget, Bitset64 orderRejectedReasons, OrderRejectedSource orderRejectedSource)
    {
        orderTarget.NewOrderRejected(orderRejectedReasons, orderRejectedSource, out OrderRejected orderRejected);

        if (orderRejected.IsDiscarded)
            return;

        _socket.Write(Context.GetCoreGroupId(orderRejected.OrderHeader.OrderId), in orderRejected);
        OrderRejected?.Invoke(in orderRejected);
    }

    protected abstract bool Amend(ref OrderTarget orderTarget);

    public virtual void Dispose()
    {
        if (_isDisposed)
            return;

        _isDisposed = true;
        // Why: the process's book outlives this client, so it must stop calling this client's RiskLayer
        if (_positionInstrumentIds != null)   // null when the constructor threw before it was made
        {
            foreach (int instrumentId in _positionInstrumentIds)
                Context.GetInstrument(instrumentId).TradingStatusUpdateEvent -= RiskLayer.OnTradingStatusUpdate;
        }
        _instrumentFeed?.Unsubscribe(this);
        _socket.Close();
        _socket.Dispose();
        Context?.Dispose();
    }
}
//END_FILE HFT/Provider/Client.cs
