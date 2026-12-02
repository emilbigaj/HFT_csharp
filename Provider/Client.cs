//BEGIN_FILE HFT/Provider/Client.cs
using Data;
using Execution;
using Socket;
using System.Collections.Concurrent;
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

    // Manual orders book to the principal. A server workspace books to the reserved ServerStrategy id, which
    // also keeps ClientId != StrategyId — that is what makes the RiskLayer treat them as human
    // intervention rather than algo flow (no pause gate, no algo rate limit).
    private readonly int _strategyId;
    public override int StrategyId() => _strategyId;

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
                GetInstrument(principal.GetInstrument(instrumentId).Header.InstrumentHeaderId);
            }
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

    // On the instrument's execution channel so the CoreGroup thread that owns the position row applies it.
    public void OnControlAlgoStatus(in ControlAlgoStatus controlAlgoStatus)
    {
        ControlAlgoStatus copy = controlAlgoStatus;
        _writeQueue.Enqueue(() => _socket.Write(Context.GetInstrument(copy.InstrumentId).Header.CoreGroupId, in copy));
    }

    // Request a risk-limit edit: config fields only, on the instrument's execution channel so the
    // CoreGroup thread that owns the row applies it. The server posts the row back.
    public void OnControlRiskLimit(in ControlRiskLimit controlRiskLimit)
    {
        ControlRiskLimit copy = controlRiskLimit;
        _writeQueue.Enqueue(() => _socket.Write(Context.GetInstrument(copy.InstrumentId).Header.CoreGroupId, in copy));
    }

    // Request a position transfer between two books, on the instrument's execution channel so the CoreGroup thread that owns both
    // rows applies it. The rows show the result.
    public void OnControlTransferPosition(in ControlTransferPosition controlTransferPosition)
    {
        ControlTransferPosition copy = controlTransferPosition;
        _writeQueue.Enqueue(() => _socket.Write(Context.GetInstrument(copy.InstrumentId).Header.CoreGroupId, in copy));
    }

    // Any-thread API: allocate an instrument to this GUI client. The first allocation of an
    // instrument is what makes the server open its data feed, so this is how a workspace lights up
    // a book it wants to ladder. GetInstrument blocks on the admin echo, so it runs on the owner
    // thread via the write queue like every other socket mutation; the server side is idempotent,
    // and OpenInstrumentDataSocket is a no-op here — the GUI reads the server's book directly.
    public void OnAllocateInstrument(int instrumentHeaderId)
    {
        _writeQueue.Enqueue(() => GetInstrument(instrumentHeaderId));
    }

    // Owner thread drains pending mutations. Call before ReadSocket() each tick.
    public void WriteSocket()
    {
        while (_writeQueue.TryDequeue(out Action? action))
            action();
    }

    // The GUI reads the server's authoritative book directly (ContextManager.ServerContext) at refresh —
    // it never subscribes to a per-instrument ring or maintains a replica.
    protected override void OpenInstrumentDataSocket(int instrumentId, string symbol)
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
        if (Validate(ref orderTarget, out Bitset64 orderRejectedReasons))
        {
            OrderId orderId = orderTarget.OrderHeader.OrderId;
            // Only my own slots are mine to write; a foreign order's target row belongs to its owner.
            if (orderId.ClientId == _clientId)
            {
                Context.GetOrderTarget(orderId).Write(in orderTarget);
            }
            _socket.Write(Context.GetInstrument(orderId.InstrumentId).Header.CoreGroupId, in orderTarget);
            return true;
        }
        else
        {
            Reject(in orderTarget, orderRejectedReasons, OrderRejectedSource.Client);
            return false;
        }
    }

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

    // CoreGroupIds of the instruments this client has allocated => which execution channels ReadSocket drains.
    private Bitset64 _coreGroupIds = new Bitset64();

    // Per-instrument broadcast ring readers (strategy live-delta path); the GUI reads the server's book directly.
    private readonly ReadOnlySocket?[] _instrumentData;

    // One ReadSocket pass = phase 1 (fold every queued message into the images) then phase 2 (one
    // callback per changed book/position, on the final state) — see Spec.md.
    private Bitset64 _dirtyBooks = new Bitset64();
    private Bitset64 _dirtyPositions = new Bitset64();

    // A saturated ring must not starve phase 2: what is left waits for the next pass, still coalesced.
    private const int MaxReadsPerInstrumentPerPass = 64;

    protected int _clientId = -1;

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

        // Why: once connected, the server holds this name's socket open and answers no second connect under the name
        // until it closes; a throw below must close it, or a retry in the same process hangs (see Spec.md "Remote workspaces")
        try
        {
            Context = new ClientContext(ClientName, ServerName, Access.Write);
            _serverProcessId = Context.ServerHeader.GetReadonlyRef().ServerProcessId;

            _instrumentData = new ReadOnlySocket?[Context.ServerHeader.GetReadonlyRef().InstrumentIds.Length];

            RiskLayer = new RiskLayer(Context, OrderRejectedSource.Client);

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
        if (Context.TryGetInstrumentId(instrumendHeaderId, out int instrumentId) && _instrumentData[instrumentId] != null)
            return Context.GetInstrument(instrumentId);

        // Legged header ⇒ onboard the legs first through this same entry (admin round-trip each,
        // if needed). The early-return above makes it exactly-once: rolling with a spread whose
        // leg is already traded onboards nothing twice. Header-based — the instrument may not
        // exist yet — and runs on the allocated-but-not-onboarded path too.
        if (Context.GetInstrumentHeader(instrumendHeaderId).GetReadonlyRef().AsInstrumentHeader().InstrumentType == InstrumentType.Spread)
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
            ref readonly InstrumentHeader256 instrumentHeader = ref Context.GetInstrumentHeader(instrumendHeaderId).GetReadonlyRef();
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
        }
        return OnInstrumentAllocated(instrumentId);
    }

    private Instrument OnInstrumentAllocated(int instrumentId)
    {
        Instrument instrument = Context.GetInstrument(instrumentId);
        Context.GetPosition(instrument.InstrumentId);

        // RiskLayer starts from this strategy's own position, every process: the region can outlive one (the GUI maps it).
        // A spread's legs come through here themselves before the spread (GetInstrument onboards them first).
        Context.GetWorkingRisk(instrumentId).Write(new WorkingRisk { Position = Context.GetPositionHeader(instrumentId).GetReadonlyRef().Quantity });

        OpenInstrumentDataSocket(instrumentId, instrument.Symbol.ToString());
        _coreGroupIds.Set(instrument.Header.CoreGroupId);
        Instrument?.Invoke(instrument);
        return instrument;
    }

    // Strategy: open the per-instrument ring and seed the replica from the server's authoritative book.
    // The GUI overrides this to a no-op (it reads the server's book directly, never a ring/replica).
    protected virtual void OpenInstrumentDataSocket(int instrumentId, string symbol)
    {
        if (_instrumentData[instrumentId] != null)
            return;

        string name = SocketChannel.GetInstrumentDataName(ServerName, symbol);
        _instrumentData[instrumentId] = new ReadOnlySocket(name, SharedMemory.CreateOrOpen(name, SocketChannel.InstrumentDataChannelLength));

        //Drain to protect against Lapping
        ReadOnlySocket reader = _instrumentData[instrumentId]!;
        while (reader.TryRead(out _) == ReadStatus.New) { }

        Context.GetInstrument(instrumentId).MarketByPrice = ContextManager.ServerContext.GetMarketByPrice64(instrumentId).Read();
    }
    
    public void ReadSocket()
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

        // pump each subscribed instrument's broadcast ring (deltas + trades) into our own book
        Bitset64 instrumentIds = Context.InstrumentIds;
        while (!instrumentIds.IsEmpty)
        {
            int instrumentId = instrumentIds.LowestSet;
            instrumentIds.Clear(instrumentId);
            ReadInstrumentData(instrumentId);
        }

        // Phase 2: everything queued is applied; raise once per changed book and position.
        foreach (int instrumentId in _dirtyBooks)
            Context.GetInstrument(instrumentId).RaiseChanged();
        _dirtyBooks.ClearAll();

        foreach (int instrumentId in _dirtyPositions)
            Context.GetPosition(instrumentId).RaiseChanged();
        _dirtyPositions.ClearAll();
    }

    private void ReadInstrumentData(int instrumentId)
    {
        ReadOnlySocket? readOnlySocket = _instrumentData[instrumentId];
        if (readOnlySocket == null)
            return;

        ReadOnlySpan<byte> bytes;
        for (int reads = 0; reads < MaxReadsPerInstrumentPerPass; reads++)
        {
            using (Latency latency = new Latency(CallId.ClientReadData))
            {
                if (readOnlySocket.TryRead(out bytes) != ReadStatus.New)
                {
                    latency.Cancel();
                    break;
                }
            }
            OnInstrumentData(instrumentId, bytes);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void OnInstrumentData(int instrumentId, ReadOnlySpan<byte> bytes)
    {
        byte type = bytes[0];
        switch (type)
        {
            case (byte)TickType.MarketByPriceSnapshot:
            case (byte)TickType.MarketByPriceUpdate:
            case (byte)TickType.MarketByPriceDelta:
                OnMarketByPrice(instrumentId, bytes);
                break;
            case (byte)TickType.Trade:
            {
                ref readonly Trade trade = ref MemoryMarshal.AsRef<Trade>(bytes);
                OnTrade(instrumentId, in trade, bytes);
                break;
            }
            case (byte)TickType.Settlement:
            {
                ref readonly Settlement settlement = ref MemoryMarshal.AsRef<Settlement>(bytes);
                Context.GetInstrument(instrumentId).OnSettlement(in settlement);
                break;
            }
            case (byte)TickType.TradingStatus:
            {
                ref readonly TradingStatusUpdate tradingStatusUpdate = ref MemoryMarshal.AsRef<TradingStatusUpdate>(bytes);
                Context.GetInstrument(instrumentId).OnTradingStatusUpdate(in tradingStatusUpdate);
                // As on the server: the instrument's close starts its fills count again in this client's copy
                if (tradingStatusUpdate.TradingStatus == TradingStatus.Closed)
                    RiskLayer.OnSessionClosed(instrumentId);
                break;
            }
            default:
                throw new NotImplementedException($"Unknown instrument data type: {type}");
        }
    }

    // A trade takes its lots off this process's own book exactly as the server took them off its book (see Spec.md "A trade moves the book").
    private void OnTrade(int instrumentId, in Trade trade, ReadOnlySpan<byte> bytes)
    {
        NicTimestamp = trade.TickHeader.NicTimestamp;
        ExchangeTimestamp = trade.TickHeader.ExchangeTimestamp;

        Instrument instrument = Context.GetInstrument(instrumentId);
        instrument.OnTrade(in trade, bytes);

        // Why no sequence bumps: this is the process's own book, read and written on this thread only
        ref MarketByPrice64 mbp64 = ref instrument.MarketByPrice;
        Span<byte> deltaSpan = stackalloc byte[trade.SizeOfDelta()];

        bool isDeltas = mbp64.OnTrade(in trade, bytes, deltaSpan);
        if (!isDeltas)
            return;

        ref readonly MarketByPrice delta = ref MemoryMarshal.AsRef<MarketByPrice>(deltaSpan);
        instrument.ApplyMarketByPriceDelta(in delta, deltaSpan.Slice(0, delta.SizeOf()));
        _dirtyBooks.Set(instrumentId);
    }

    private void OnMarketByPrice(int instrumentId, ReadOnlySpan<byte> rsrc)
    {
        ref readonly MarketByPrice mbp = ref MemoryMarshal.AsRef<MarketByPrice>(rsrc);
        NicTimestamp = mbp.TickHeader.NicTimestamp;
        ExchangeTimestamp = mbp.TickHeader.ExchangeTimestamp;

        Instrument instrument = Context.GetInstrument(instrumentId);
        // Why no sequence bumps: this is the process's own book, read and written on this thread only
        ref MarketByPrice64 mbp64 = ref instrument.MarketByPrice;
        if (mbp.TickHeader.TickType == TickType.MarketByPriceDelta)
        {
            ReadOnlySpan<byte> deltaSpan = rsrc;
            
            bool isDeltas = mbp64.TrySet(deltaSpan);
            if (!isDeltas)
                return;

            instrument.ApplyMarketByPriceDelta(in mbp, deltaSpan);
            _dirtyBooks.Set(instrumentId);
        }
        else if (mbp.TickHeader.TickType == TickType.MarketByPriceUpdate)
        {
            Span<byte> deltaSpan = stackalloc byte[rsrc.Length];
            rsrc.CopyTo(deltaSpan);

            bool isDeltas = mbp64.TrySetAsDeltas(deltaSpan);

            if (!isDeltas)
                return;

            ref readonly MarketByPrice delta = ref MemoryMarshal.AsRef<MarketByPrice>(deltaSpan);
            instrument.ApplyMarketByPriceDelta(in delta, deltaSpan);
            _dirtyBooks.Set(instrumentId);
        }
        else if (mbp.TickHeader.TickType == TickType.MarketByPriceSnapshot)
        {
            ref readonly MarketByPrice future = ref MemoryMarshal.AsRef<MarketByPrice>(rsrc);
            ReadOnlySpan<byte> futureSpan = rsrc;
            Span<byte> pastSpan = stackalloc byte[MarketByPrice.SizeOf(64, 64)];
            Span<byte> updateSpan = stackalloc byte[MarketByPrice.SizeOf(128, 128)];

            mbp64.CopyToSnapshot(instrumentId, pastSpan);
            ref MarketByPrice update = ref MarketByPrice.SnapshotAsUpdate(pastSpan, futureSpan, updateSpan);
            
            Span<byte> deltaSpan = updateSpan.Slice(0, update.SizeOf());

            bool isDeltas = mbp64.TrySetAsDeltas(deltaSpan);

            if (!isDeltas)
                return;

            ref readonly MarketByPrice delta = ref MemoryMarshal.AsRef<MarketByPrice>(deltaSpan);
            instrument.ApplyMarketByPriceDelta(in delta, deltaSpan);
            _dirtyBooks.Set(instrumentId);
        }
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
            case (byte)OrderType.OrderTarget:   // a cancel the server sent (a user's pause, or this client's previous process): recorded by the audit, nothing to apply
                break;
            case (byte)OrderType.RiskLimit:     // an edit of this strategy's limit, sent so the audit keeps its file: the row itself is in shared memory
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
        RiskLayer.OnFill(in fill, fill.OrderHeader.OrderId.ClientId == _clientId);
        Position position = Context.GetPosition(fill.OrderHeader.OrderId.InstrumentId);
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
        NicTimestamp = positionHeader.OrderHeader.NicTimestamp;
        ExchangeTimestamp = positionHeader.OrderHeader.ExchangeTimestamp;
        int instrumentId = positionHeader.OrderHeader.OrderId.InstrumentId;
        Context.GetPosition(instrumentId).ApplyPositionHeader(in positionHeader);
        _dirtyPositions.Set(instrumentId);
        PositionHeader?.Invoke(in positionHeader);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void OnOrderState(ReadOnlySpan<byte> rsrcObj)
    {
        ref readonly OrderState orderState = ref MemoryMarshal.AsRef<OrderState>(rsrcObj);
        NicTimestamp = orderState.OrderHeader.NicTimestamp;
        ExchangeTimestamp = orderState.OrderHeader.ExchangeTimestamp;
        int localOrderIndex = orderState.OrderHeader.OrderId.LocalIndex;
        ref OrderTarget existingOrderTarget = ref Context.GetOrderTarget(orderState.OrderHeader.OrderId).GetRef();
        if (orderState.OrderHeader.OrderId == existingOrderTarget.OrderHeader.OrderId)
        {
            // RiskLayer applies only what the server applied: an echo repeats a Done or an ack this client already saw.
            bool isRiskEvent = orderState.OrderHeader.OrderId.IsAlgoOrder() && _isOrderActive[localOrderIndex]
                && (orderState.OrderStateStatus == OrderStateStatus.Done
                    || (orderState.OrderStateReason == OrderStateReason.Acked && orderState.OrderHeader.Seq > _ackedSeqs[localOrderIndex]));
            if (isRiskEvent)
            {
                RiskLayer.OnOrderState(in orderState);
                if (orderState.OrderStateReason == OrderStateReason.Acked)
                    _ackedSeqs[localOrderIndex] = orderState.OrderHeader.Seq;
            }

            if (orderState.OrderStateStatus == OrderStateStatus.Done)
            {
                existingOrderTarget.OrderTargetStatus = OrderStateStatus.Done;
                Context.GetPosition(orderState.OrderHeader.OrderId.InstrumentId).OnOrderDone(localOrderIndex);
                OrderIdAllocator.Free(ref _isOrderActive, orderState.OrderHeader.OrderId);
            }
            else if (orderState.OrderHeader.Seq >= existingOrderTarget.OrderHeader.Seq)
            {
                existingOrderTarget.OrderTargetStatus = OrderStateStatus.Done;
            }
        }
        OrderState?.Invoke(in orderState);
    }

    private Bitset64 _isOrderActive = new Bitset64();
    // A Create needs one of this client's 64 order slots; a slot frees only on its order's Done (a Create refused here never keeps one).
    public bool HasFreeOrderSlot => !_isOrderActive.IsFull;
    // Per local slot: the last seq whose ack RiskLayer applied, so an echoed state is not applied twice.
    private readonly int[] _ackedSeqs = new int[64];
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
            Instrument instrument = Context.GetInstrument(orderTarget.OrderHeader.OrderId.InstrumentId);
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
        orderId.StrategyId = StrategyId();

        if (!OrderIdAllocator.TryAllocate(ref _isOrderActive, ref orderId))
        {
            Bitset64 orderRejectedReasons = new Bitset64();
            orderRejectedReasons.Set((int)OrderRejectedReason.CantAllocateClientOrderId);
            Reject(in orderTarget, orderRejectedReasons, OrderRejectedSource.Client);
            return false;
        }
        int localOrderIndex = orderTarget.OrderHeader.OrderId.LocalIndex;
        _ackedSeqs[localOrderIndex] = 0;

        if (Send(ref orderTarget))
        {
            Context.GetPosition(orderTarget.OrderHeader.OrderId.InstrumentId).OnOrderActive(localOrderIndex);
            return true;
        }
        else
        {
            OrderIdAllocator.Free(ref _isOrderActive, orderTarget.OrderHeader.OrderId);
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
            _socket.Write(Context.GetInstrument(orderTarget.OrderHeader.OrderId.InstrumentId).Header.CoreGroupId, in orderTarget);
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
        // rejections severe enough to pause the algo reach the AlertManager too.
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

        _socket.Write(Context.GetInstrument(orderRejected.OrderHeader.OrderId.InstrumentId).Header.CoreGroupId, in orderRejected);
        OrderRejected?.Invoke(in orderRejected);
    }

    protected abstract bool Amend(ref OrderTarget orderTarget);

    public Position GetPosition(int instrumentId)
    {
        return Context.GetPosition(instrumentId);
    }

    public virtual void Dispose()
    {
        if (_isDisposed)
            return;

        _isDisposed = true;
        // Why: also called from a constructor that threw part-way, before these were built
        foreach (ReadOnlySocket? reader in _instrumentData ?? [])
            reader?.Dispose();
        _socket.Close();
        _socket.Dispose();
        Context?.Dispose();
    }
}
//END_FILE HFT/Provider/Client.cs
