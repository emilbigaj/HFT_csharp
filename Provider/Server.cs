//BEGIN_FILE HFT/Provider/Server.cs
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Data;
using Execution;
using Socket;
using Tools;

namespace Provider;

// Port of HFT/Provider/Server.hpp, kept as close to line-for-line as C# allows so the two can be
// diffed. Server owns no latency: everything here happens the moment it is called. ServerSimulator
// wraps it and supplies the timing —
//
//   exchange -> latency queue -> ServerSimulator -> Server -> socket -> client
//   client   -> socket -> Server -> ServerSimulator -> latency queue -> exchange
//
// so the inbound exchange-facing methods (OnFill/OnOrderState/OnOrderRejected/OnMarketByPrice/
// OnTrade) are called on release from the queue, and the outbound callbacks (OrderTarget, Fill, …)
// are where the simulator re-applies delay on the way out. In realtime the same methods are driven
// by the vendor session on the CoreGroup thread itself — one loop per segment runs ReadFromIlink()
// then ReadFromClients() — with no queue at either end and no separate RX thread.
//
// Divergences from the C++, all forced rather than chosen:
//  - NewSeries/LoggableManager are omitted: Series<T> and LoggableManager live in the Strategy
//    project, which references Provider, so Provider cannot reference them back.
//  - WriteToExecution's one-argument template took value.OrderHeader by duck typing. C# generics
//    cannot read a field off an unconstrained T, so the header is passed explicitly.
//  - Context indexes order rows by OrderId rather than a raw global index, so TryCloseOutOrders
//    builds a probe OrderId per local slot instead of walking first..last global index.
public class Server : IDisposable
{
    public FileSystemPath ServerName { get; }

    private readonly LetterBox<ServerHeader> _serverHeaderBox;
    private readonly ServerSocket _serverSocket;
    private readonly ServerContext _serverContext;
    private readonly ClientSocket _loggingServer;
    private readonly ClientSocket _audit;
    private readonly RiskLayer _riskLayer;
    private readonly WriteOnlySocket?[] _instrumentData;

    // One spinlock flag per CoreGroup (index == CoreGroupId; 0 = admin), guarded by
    // Tools.RAIISpinLock — mirrors the C++ alignas(64) ExecutionLock { atomic<bool> Flag }.
    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct ExecutionLock
    {
        public bool Flag;
    }

    // Guards WriteToExecution (return channel, S->C). The CoreGroup thread is the only writer today
    // (fills, states, rejects, positions); the lock stays as cheap insurance against a rare
    // off-thread writer on the same CCD, so the lock line stays CCD-resident.
    private readonly ExecutionLock[] _recvFromExchangeLocks = new ExecutionLock[8];

    // Per-CoreGroup OrderTarget injection socket: the listen thread's close-out cancels EnqueueOrderTarget()
    // here, the ReadExecution(cg) thread reads and sends them, so it stays the sole order sender (see Spec.md "Socket close protocol").
    private readonly InProcessSocket<OrderTarget>?[] _orderTargetSockets = new InProcessSocket<OrderTarget>?[8];

    // Per CoreGroup: which clients trade it (= the clients ReadExecution(coreGroupId) polls). Set at position allocation
    // (admin thread) and when a client opens, cleared when it closes (listen thread); read on the CoreGroup threads =>
    // atomic ops. Indexed by CoreGroupId; a set bit is a clientId. One slot per channel.
    private readonly Bitset64[] _clientIdsByCoreGroupId;

    // A long padded to a cache line, so nothing after it shares its line: a drain counter one thread writes must not share another's.
    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct PaddedLong
    {
        public long Value;
    }

    // Drain handshake (see Spec.md "Client restart"): the listen thread bumps the request at each client close; each CoreGroup
    // thread, at the end of a pass, acknowledges the request it read, writing only when it moved.
    private PaddedLong _drainRequest;
    private readonly PaddedLong[] _drainAcknowledgedByCoreGroupId;
    private readonly long[] _drainRequestAtCloseByClientId;   // per client: the request issued at its close (listen thread only)

    private bool _isDisposed;

    public ServerContext Context => _serverContext;

    // Whether a live server refuses to start without its CalendarPublisher; a backtest's ServerSimulator publishes itself (see Spec.md "Production calendar processes")
    public static bool IsCalendarRequired { get; set; } = true;

    public static readonly ServerHeader DefaultServerHeader = new ServerHeader()
    {
        ServerName = new String256("ServerName"),
        Timestamp = new Timestamp(0),
        InstrumentsCapacity = 4096,
        InstrumentsCount = 0,
        InstrumentIds = new Bitset64(),
        ClientIds = new Bitset64(),
        CoreGroupIds = new Bitset64(),
        OrdersPerClient = 64,
        Persistance = true,
    };

    public OrderTargetHandler? OrderTarget;
    public OrderStatedHandler? OrderState;
    public Action<OrderRejected, string>? OrderRejected;
    public FillHandler? Fill;

    public Action<AllocateInstrument>? AllocateInstrument;
    public ClientAllocated? AllocateClient;

    public Action<int>? ClientOpened;
    public Action<int>? ClientClosed;

    public Server(in ServerHeader serverHeader)
    {
        ServerName = serverHeader.ServerName.ToString();
        InitDirectories();

        // Why before the header: a live server without its calendar must not post a header for clients to attach to (see Spec.md "Production calendar processes")
        if (IsCalendarRequired && Clock.Mode == ClockMode.Realtime)
            ServerContext.ThrowIfCalendarNotRunning(ServerName);

        // Publish the header before the context is built: Context.EnsureConnected spins on this box.
        _serverHeaderBox = ServerContext.Connect(in serverHeader);
        _serverSocket = new ServerSocket(ServerName, serverHeader.ClientIds.Length);
        _serverContext = new ServerContext(ServerName, Access.Write);
        _loggingServer = new ClientSocket(ServerName + ".server", _serverContext.LoggingServerName, [SocketChannel.ChannelLength], [SocketChannel.ChannelLength]);
        _audit = new ClientSocket(ServerName + ".audit", _serverContext.LoggingServerName, SocketChannel.ChannelLengths, [SocketChannel.ChannelLength]);
        _riskLayer = new RiskLayer(_serverContext, OrderRejectedSource.Server);

        // Before anything else: LoadClients() runs between construction and Connect(), and
        // CreateDetatchedClient() refuses to build a Detached socket while this is false.
        _serverSocket.Persistance = serverHeader.Persistance;

        _instrumentData = new WriteOnlySocket?[serverHeader.InstrumentIds.Length];
        // One slot per channel: channel index == CoreGroupId.
        _clientIdsByCoreGroupId = new Bitset64[SocketChannel.ChannelCount];
        _drainAcknowledgedByCoreGroupId = new PaddedLong[SocketChannel.ChannelCount];
        _drainRequestAtCloseByClientId = new long[serverHeader.ClientIds.Length];

        // One OrderTarget injection socket per EXECUTION CoreGroup (admin carries none). Why every order slot: every client's close-out fits
        foreach (int coreGroupId in serverHeader.CoreGroupIds)
        {
            if (coreGroupId != SocketChannel.Admin)
                _orderTargetSockets[coreGroupId] = new InProcessSocket<OrderTarget>($"{ServerName}.OrderTargets{coreGroupId}", serverHeader.OrdersCapacity);
        }

        _serverSocket.AllocateClientId = _serverContext.AllocateClientId;
        _serverSocket.IsClientReady = IsClientReady;
        _serverSocket.DeallocateClient = _serverContext.DeallocateClient;
        _serverSocket.ClientAllocated += OnClientAllocated;
        // never called with Persistance
        _serverSocket.ClientDeallocated += OnClientDeallocated;
        _serverSocket.ClientOpened += OnClientOpened;
        _serverSocket.ClientClosed += OnClientClosed;

        _loggingServer.Connect();
        _audit.Connect();

        // The ServerStrategy has no client, so it gets a socket of its own, Detached like a restored strategy's: the server's writes to
        // strategy 0's channel land in it, and Logging taps and files it under ServerStrategyName as it does a strategy's (see Spec.md
        // "Strategy 0"). Why not OnClientAllocated: its subscribers record real clients, and this one must never be reloaded as one.
        SocketHeader serverStrategySocketHeader = new(ServerName, _serverContext.ServerStrategyName, SocketChannel.ChannelLengths, SocketChannel.ChannelLengths, Environment.ProcessId) { ClientId = OrderIdAllocator.ServerStrategyId };
        _serverSocket.CreateDetatchedClient(in serverStrategySocketHeader);
        _loggingServer.Write(in serverStrategySocketHeader);
    }

    private string[] _subDirectories = new string[] { "Alerts", "Audit", "Fills", "Positions", "Series", "Clients", "Instruments" };
    private void InitDirectories()
    {
        // Before anything is deleted: a simulation run against a live server's name must throw here, not after wiping its files.
        ServerContext.ThrowIfInvalidServerName(ServerName);
        foreach (string subDirectory in _subDirectories)
        {
            string subDirectoryPath = Path.Combine(ServerName, subDirectory);
            Directory.CreateDirectory(subDirectoryPath);
            if (Clock.Mode == ClockMode.Realtime)
                continue;

            foreach (string filePath in Directory.EnumerateFiles(subDirectoryPath))
            {
                try { File.Delete(filePath); }
                catch { }
            }
        }
    }

    // Starts the listen thread. Call after LoadClients()/LoadInstruments() so the poll thread
    // cannot race them for the same clientId. Persistance comes from the ServerHeader, not here.
    public void Connect()
    {
        _serverSocket.Listen();
    }

    // Writer API for the injection socket (derives cg from the instrument). The listen thread's close-out cancels call this
    // instead of sending; a full socket makes it wait for the CoreGroup thread to read (see Spec.md "The injection queue is the sockets' ring").
    public void EnqueueOrderTarget(in OrderTarget orderTarget)
    {
        Instrument instrument = _serverContext.GetInstrument(orderTarget.OrderHeader.OrderId.InstrumentId);
        _orderTargetSockets[instrument.Header.State.CoreGroupId]!.Write(in orderTarget);
    }

    // Per-CoreGroup hot loop: ONE thread per CoreGroup runs ReadFromIlink() then this with its own
    // coreGroupId, so exchange fills/states/rejects and every connected client's targets and controls
    // for THIS segment apply on the same thread — every row the segment owns has exactly one writer.
    // One reader thread per (client, channel) => SPSC-safe; different segments touch different
    // ReadOnlySockets. It also drains the injection socket first (off-thread cancels).
    // Realtime: the caller wraps this in try/catch -> AlertManager.OnException (as Scenario's ReadSocket loop); simulation: the Clock's exceptions go to the AlertManager.
    /// Drains the injected targets and every client's channel for this CoreGroup. Returns true if it read anything.
    public bool ReadExecution(int coreGroupId)
    {
        bool isRead = false;

        // Drain injected OrderTargets first (off-thread cancels): sole reader, no lock
        InProcessSocket<OrderTarget>? orderTargetSocket = _orderTargetSockets[coreGroupId];
        while (orderTargetSocket != null && orderTargetSocket.TryRead(out OrderTarget orderTarget))
        {
            SendServerOrderTarget(in orderTarget);
            isRead = true;
        }

        Bitset64 clientIds = new Bitset64(_clientIdsByCoreGroupId[coreGroupId].AtomicLoad());
        foreach (int clientId in clientIds)
        {
            while (_serverSocket.TryRead(clientId, coreGroupId, out ReadOnlySpan<byte> rdst) == ReadStatus.New)
            {
                if (rdst.IsEmpty)
                    continue;
                isRead = true;

                byte msgType = rdst[0];
                switch (msgType)
                {
                    case (byte)OrderType.OrderTarget:
                    {
                        ref readonly OrderTarget orderTarget = ref MemoryMarshal.AsRef<OrderTarget>(rdst);
                        OnOrderTarget(in orderTarget);
                        break;
                    }
                    case (byte)OrderType.OrderRejected:
                    {
                        ref readonly OrderRejected orderRejected = ref MemoryMarshal.AsRef<OrderRejected>(rdst);
                        // A manual order is not the algo's: its refusal never stops the strategy it books to (see Spec.md).
                        if (orderRejected.OrderHeader.OrderId.IsAlgoOrder())
                            OnControlAlgoStatus(orderRejected.OrderHeader.OrderId.StrategyId, orderRejected.OrderHeader.OrderId.InstrumentId, AlgoStatus.Stopped);
                        break;
                    }
                    case (byte)ControlType.RiskLimit:
                    {
                        ref readonly ControlRiskLimit controlRiskLimit = ref MemoryMarshal.AsRef<ControlRiskLimit>(rdst);
                        OnControlRiskLimit(in controlRiskLimit);
                        break;
                    }
                    case (byte)ControlType.RiskLimitRequest:
                    {
                        ref readonly RiskLimitRequest riskLimitRequest = ref MemoryMarshal.AsRef<RiskLimitRequest>(rdst);
                        OnRiskLimitRequest(in riskLimitRequest);
                        break;
                    }
                    case (byte)ControlType.AlgoStatus:
                    {
                        ref readonly ControlAlgoStatus controlAlgoStatus = ref MemoryMarshal.AsRef<ControlAlgoStatus>(rdst);
                        OnControlAlgoStatus(controlAlgoStatus.StrategyId, controlAlgoStatus.InstrumentId, controlAlgoStatus.AlgoStatus);
                        // Why: a user's stop or reduce-only ends the algo's orders now, not on its next tick (a working order could still grow
                        // the position); the algo sends again what reduce-only allows; a reject's stop (above) leaves them to the algo
                        if (controlAlgoStatus.AlgoStatus != AlgoStatus.Live)
                            CancelAlgoOrders(controlAlgoStatus.StrategyId, controlAlgoStatus.InstrumentId);
                        break;
                    }
                    case (byte)ControlType.TransferPosition:
                    {
                        ref readonly ControlTransferPosition controlTransferPosition = ref MemoryMarshal.AsRef<ControlTransferPosition>(rdst);
                        OnControlTransferPosition(in controlTransferPosition);
                        break;
                    }
                    case (byte)OrderType.PositionOrderTarget:
                    {
                        ref readonly PositionOrderTarget positionOrderTarget = ref MemoryMarshal.AsRef<PositionOrderTarget>(rdst);
                        OnPositionOrderTarget(in positionOrderTarget);
                        break;
                    }
                    default:
                        break;
                }
            }
        }

        // Why: one cached read per pass; a write only after a client closed: everything this pass read is now handled (see Spec.md)
        long drainRequest = Volatile.Read(ref _drainRequest.Value);
        if (drainRequest != _drainAcknowledgedByCoreGroupId[coreGroupId].Value)
            Volatile.Write(ref _drainAcknowledgedByCoreGroupId[coreGroupId].Value, drainRequest);
        return isRead;
    }

    // Realtime: the caller wraps this in try/catch -> AlertManager.OnException (as Scenario's ReadSocket loop); simulation: the Clock's exceptions go to the AlertManager.
    public void ReadAdmin()
    {
        foreach (int clientId in _serverSocket.ClientIds())
        {
            while (_serverSocket.TryRead(clientId, SocketChannel.Admin, out ReadOnlySpan<byte> rdst) == ReadStatus.New)
            {
                if (rdst.IsEmpty)
                    continue;

                byte msgType = rdst[0];
                switch (msgType)
                {
                    case (byte)AllocateType.Instrument:
                        {
                            AllocateInstrument allocateInstrument = MemoryMarshal.Read<AllocateInstrument>(rdst);
                            // Why the catch: the client blocks on the reply, so a failed allocation still answers it, refused (see Spec.md "Refused allocation")
                            try { OnAllocateInstrument(clientId, ref allocateInstrument); }
                            catch { WriteToAdmin(clientId, MemoryMarshal.Read<AllocateInstrument>(rdst).NewRefused()); throw; }
                            break;
                        }
                    case (byte)AllocateType.Position:
                        {
                            AllocatePosition allocatePosition = MemoryMarshal.Read<AllocatePosition>(rdst);
                            try { OnAllocatePosition(clientId, ref allocatePosition); }
                            catch { WriteToAdmin(clientId, MemoryMarshal.Read<AllocatePosition>(rdst).NewRefused()); throw; }
                            break;
                        }
                    default:
                        break;
                }
            }
        }
    }

    // CoreGroup thread only — the row's sole writer. Config fields in place under the seq bump; the working quantities live on
    // WorkingRisk, so an edit cannot rewind a reservation (see Spec.md). Strategy 0's (a server workspace's) is the firm's limit.
    public void OnControlRiskLimit(in ControlRiskLimit controlRiskLimit) => SetRiskLimit(controlRiskLimit.StrategyId, controlRiskLimit.NewRiskLimit());

    // CoreGroup thread only — the request row's sole writer. A request replaces the one waiting; an answer counts only for the request
    // it copies, and either answer clears the row, so it leaves every widget (see Spec.md "Risk limit requests").
    public void OnRiskLimitRequest(in RiskLimitRequest riskLimitRequest)
    {
        // Step 1: the request waiting on this strategy's row (strategy 0's asks for the firm's limit)
        int strategyId = riskLimitRequest.StrategyId;
        ref SharedArrayEntry<RiskLimitRequest> pendingEntry = ref _serverContext.GetRiskLimitRequest(strategyId, riskLimitRequest.RiskLimit.InstrumentId);
        ref readonly RiskLimitRequest pending = ref pendingEntry.GetReadonlyRef();

        // Step 2: a request replaces whatever was waiting, stamped so an answer can name it
        if (riskLimitRequest.State == RiskLimitRequestState.Requested)
        {
            RiskLimitRequest stampedRequest = riskLimitRequest;
            stampedRequest.RiskLimit.Timestamp = Clock.Now;
            pendingEntry.Write(in stampedRequest);
            return;
        }

        // Step 3: an answer to a request since replaced or already answered changes nothing
        bool isAnswerToPending = pending.State == RiskLimitRequestState.Requested && pending.RiskLimit.Timestamp == riskLimitRequest.RiskLimit.Timestamp;
        if (!isAnswerToPending)
            return;

        // Step 4: approved applies the waiting limits as an edit does; either answer clears the row
        if (riskLimitRequest.State == RiskLimitRequestState.Approved)
            SetRiskLimit(strategyId, in pending.RiskLimit);
        pendingEntry.Write(new RiskLimitRequest());
    }

    // Sets a limit row's config fields from these limits and puts the row on record. CoreGroup thread only.
    private void SetRiskLimit(int strategyId, in RiskLimit limits)
    {
        // Step 1: the row: the firm's for strategy 0, never a strategy's (the ServerStrategy's orders are manual, checked by the firm's alone)
        int instrumentId = limits.InstrumentId;
        bool isServerRiskLimit = strategyId == OrderIdAllocator.ServerStrategyId;
        ref SharedArrayEntry<RiskLimit> riskLimitEntry = ref isServerRiskLimit ? ref _serverContext.GetRiskLimit(instrumentId) : ref _serverContext.GetRiskLimit(strategyId, instrumentId);

        // Step 2: its config fields
        ref RiskLimit riskLimit = ref riskLimitEntry.GetRef();
        riskLimitEntry.AcquireLock();
        riskLimit.MaxOrderQuantity = limits.MaxOrderQuantity;
        riskLimit.MaxPositionQuantity = limits.MaxPositionQuantity;
        riskLimit.MaxFillsPerSession = limits.MaxFillsPerSession;
        riskLimit.Timestamp = Clock.Now;
        riskLimitEntry.ReleaseLock();

        // Step 3: on record, where its file is read back at allocation
        WriteToRecord(strategyId, _serverContext.GetInstrument(instrumentId).Header.State.CoreGroupId, in riskLimit);
    }

    // Puts a server-owned row on record: strategy 0's (the server's) on the audit channel, Logging keeping it under <server>; any
    // other strategy's on its execution channel, Logging's tap keeping it under <strategy>. CoreGroup thread only.
    private void WriteToRecord<T>(int strategyId, int coreGroupId, in T row) where T : unmanaged
    {
        if (strategyId == OrderIdAllocator.ServerStrategyId)
            WriteToAudit(coreGroupId, in row);
        else
            WriteToExecution(strategyId, coreGroupId, in row);
    }

    // CoreGroup thread only (ReadExecution, Reject): the position row's sole writer alongside OnFill. A strategy's switch is its own
    // row; strategy 0's (a server workspace's) is the server row, the master switch every algo on the instrument also needs Live.
    public void OnControlAlgoStatus(int strategyId, int instrumentId, AlgoStatus algoStatus)
    {
        // Step 1: the switch: the master is the server row, never a strategy's (the ServerStrategy has no algo of its own)
        bool isMasterSwitch = strategyId == OrderIdAllocator.ServerStrategyId;
        ref SharedArrayEntry<PositionHeader> positionEntry = ref isMasterSwitch ? ref _serverContext.GetPositionHeader(instrumentId) : ref _serverContext.GetPositionHeader(strategyId, instrumentId);

        // Step 2: the row with its new status
        Timestamp now = Clock.Now;
        PositionHeader positionHeader = positionEntry.GetReadonlyRef();
        positionHeader.OrderHeader.ExchangeTimestamp = now;
        positionHeader.OrderHeader.NicTimestamp = now;
        positionHeader.AlgoStatus = algoStatus;
        positionEntry.Write(in positionHeader);

        // Step 3: on record as a fill's rows are
        WriteToRecord(strategyId, _serverContext.GetInstrument(instrumentId).Header.State.CoreGroupId, in positionHeader);
    }

    // CoreGroup thread only: the position rows' sole writer, as OnFill. Moves part of one book's position into another as two Transfer
    // fills at the request's price, both rows under both locks at once so no reader sees one book moved and the other not; the firm's
    // row, the exchange and every fill count stay as they were (see Spec.md "Position transfer"). A transfer the check refuses moves
    // nothing and is dropped silently: the dialog checks the same, so only a race gets here.
    public void OnControlTransferPosition(in ControlTransferPosition controlTransferPosition)
    {
        // Step 1: the dialog's own check, against the rows as they are now
        if (!_serverContext.CanTransferPosition(in controlTransferPosition))
            return;

        // Step 2: one fill out of the from book, one into the to book, at one price and time
        Timestamp now = Clock.Now;
        int quantity = controlTransferPosition.Quantity;
        Fill fromFill = controlTransferPosition.NewTransferFill(controlTransferPosition.FromStrategyId, -quantity, now);
        Fill toFill = controlTransferPosition.NewTransferFill(controlTransferPosition.ToStrategyId, quantity, now);

        // Step 3: both rows under both locks, acquired from-to and released in reverse, as OnFill does with its two rows
        int instrumentId = controlTransferPosition.InstrumentId;
        Instrument instrument = _serverContext.GetInstrument(instrumentId);
        ref SharedArrayEntry<PositionHeader> fromPositionEntry = ref _serverContext.GetPositionHeader(controlTransferPosition.FromStrategyId, instrumentId);
        ref SharedArrayEntry<PositionHeader> toPositionEntry = ref _serverContext.GetPositionHeader(controlTransferPosition.ToStrategyId, instrumentId);
        fromPositionEntry.AcquireLock();
        toPositionEntry.AcquireLock();
        fromPositionEntry.GetRef().OnFill(in fromFill, instrument);
        toPositionEntry.GetRef().OnFill(in toFill, instrument);
        toPositionEntry.ReleaseLock();
        fromPositionEntry.ReleaseLock();

        // Step 4: each on record once both rows are consistent
        WriteTransferFill(in fromFill);
        WriteTransferFill(in toFill);
    }

    // One Transfer fill on record as OnFill writes a fill: the fill and its book's row on the book's channel (where Logging's tap
    // files them, the ServerStrategy's included), the fill in the audit. Never the firm's row: the firm traded nothing.
    private void WriteTransferFill(in Fill fill)
    {
        int strategyId = fill.OrderHeader.OrderId.StrategyId;
        int instrumentId = fill.OrderHeader.OrderId.InstrumentId;
        int coreGroupId = _serverContext.GetInstrument(instrumentId).Header.State.CoreGroupId;
        WriteToExecution(strategyId, coreGroupId, in fill);
        WriteToExecution(strategyId, coreGroupId, in _serverContext.GetPositionHeader(strategyId, instrumentId).GetRef());
        WriteToAudit(coreGroupId, in fill);
    }

    // CoreGroup thread only: the position order target rows' sole writer. Numbers and stamps a client's target and writes it to its
    // position's row: one row per position, so a new one replaces the working one, and Done cancels it. Cold: a user's click.
    public void OnPositionOrderTarget(in PositionOrderTarget positionOrderTarget)
    {
        // Step 1: a target the algo could not work is dropped; the widget checks the same (see Spec.md "Position orders")
        if (!positionOrderTarget.IsValid())
            return;

        // Step 2: numbered past the row's revision and stamped as a position row is: the creep counts from here
        int strategyId = positionOrderTarget.OrderHeader.OrderId.StrategyId;
        int instrumentId = positionOrderTarget.OrderHeader.OrderId.InstrumentId;
        ref SharedArrayEntry<PositionOrderTarget> positionOrderTargetEntry = ref _serverContext.GetPositionOrderTarget(strategyId, instrumentId);
        Timestamp now = Clock.Now;
        PositionOrderTarget acceptedPositionOrderTarget = positionOrderTarget;
        acceptedPositionOrderTarget.OrderHeader.Seq = positionOrderTargetEntry.GetReadonlyRef().OrderHeader.Seq + 1;
        acceptedPositionOrderTarget.OrderHeader.ExchangeTimestamp = now;
        acceptedPositionOrderTarget.OrderHeader.NicTimestamp = now;

        // Step 3: the row, then on record as a switch's row is
        positionOrderTargetEntry.Write(in acceptedPositionOrderTarget);
        WriteToRecord(strategyId, _serverContext.GetInstrument(instrumentId).Header.State.CoreGroupId, in acceptedPositionOrderTarget);
    }

    // Cancels the working algo orders a user's stop or reduce-only governs: the master switch every strategy's on the instrument, a strategy's
    // switch that strategy's. Algo orders only: a manual order (a GUI's, the ServerStrategy's) is never touched. CoreGroup thread only.
    private void CancelAlgoOrders(int strategyId, int instrumentId)
    {
        bool isMasterSwitch = strategyId == OrderIdAllocator.ServerStrategyId;
        foreach ((OrderState orderState, OrderTarget orderTarget) in _serverContext.EnumerateOrders(instrumentId, isMasterSwitch ? -1 : strategyId))
        {
            // Step 1: orders the server has and still works (an unread Create is refused AlgoIsStopped when it arrives), the algo's own only
            if (!orderState.OrderHeader.OrderId.IsAlgoOrder())
                continue;

            // Step 2: a cancel numbered past the algo's own seqs, as a GUI's cancel of an algo order is (see Spec.md "Manual orders")
            OrderTarget cancelOrderTarget = orderState.NewCancel();
            cancelOrderTarget.OrderHeader.Seq = orderTarget.OrderHeader.Seq + Execution.OrderTarget.s_foreignCancelSeqJump;
            cancelOrderTarget.OrderHeader.NicTimestamp = Clock.Now;
            SendServerOrderTarget(in cancelOrderTarget);
        }
    }

    // Sends a target the server itself originates (a gone client's close-out, a user's stop). CoreGroup thread only.
    // Why: in no audit otherwise; written before OnOrderTarget so the tap records it ahead of its reject or Done
    private void SendServerOrderTarget(in OrderTarget orderTarget)
    {
        WriteToExecution(in orderTarget.OrderHeader, in orderTarget);
        OnOrderTarget(in orderTarget);
    }

    // Closes out a gone client's 64 order slots: cancels what is working, marks a Create the server never read Done, repairs a
    // row left mid-write. Returns true once nothing waits on the exchange (see Spec.md "Client restart").
    public bool TryCloseOutOrders(int clientId)
    {
        bool isClientDrained = IsClientDrained(clientId);
        bool _isClosedOut = true;
        for (int localIndex = 0; localIndex < OrderIdAllocator.OrdersPerClient; localIndex++)
        {
            // Step 1: working? The server's row decides once it is about this order, before that the client's row
            OrderId orderId = new OrderId { ClientId = clientId, LocalIndex = localIndex };
            ref SharedArrayEntry<OrderTarget> orderTargetEntry = ref _serverContext.GetOrderTarget(orderId);
            if (orderTargetEntry.IsEmpty())
                continue;
            OrderTarget orderTarget = orderTargetEntry.GetReadonlyRef();
            // Why: TryRead waits out a write in progress: the CoreGroup thread may be writing this state right now, and a torn read can skip a live order
            _serverContext.GetOrderState(orderId).TryRead(out OrderState orderState);
            bool isSameOrder = orderState.OrderHeader.OrderId == orderTarget.OrderHeader.OrderId;
            // Why: the target cannot decide once the state is this order's: this stamps it Active and nothing stamps it back
            bool isWorking = isSameOrder ? orderState.OrderStateStatus == OrderStateStatus.Active : orderTarget.OrderTargetStatus == OrderStateStatus.Active;
            bool isStuckInTornWrite = Protocol.IsWriteInProgress(orderTargetEntry.GetSeq());   // its writer, the client, is gone
            if (!isWorking && !isStuckInTornWrite)
                continue;

            // Step 2: stamp the cancel in, Active while the exchange may hold the order, and send it if working (see Spec.md)
            // Why: until the client is drained an unread Create may still be on its way out: Active + Cancel lets replay-on-ack cancel it
            bool isAwaitingExchange = isWorking && (isSameOrder || !isClientDrained);
            _isClosedOut &= !isAwaitingExchange;
            orderTarget.OrderTargetStatus = isAwaitingExchange ? OrderStateStatus.Active : OrderStateStatus.Done;
            orderTarget.OrderTargetAction = OrderTargetAction.Cancel;
            orderTarget.OrderHeader.Seq += Execution.OrderTarget.s_foreignCancelSeqJump;
            orderTarget.OrderHeader.NicTimestamp = Clock.Now;
            orderTargetEntry.RecoveryWrite(in orderTarget);
            // Why: only a working slot's cancel is sent: a torn idle row's id may name no instrument, and the lookup would throw
            if (isWorking)
                EnqueueOrderTarget(in orderTarget);
        }
        return _isClosedOut;
    }

    // Ready once the client's previous process left nothing working; until then its orders are cancelled again (the cancel
    // on close can fail, e.g. while iLink is down). Asked only for a name no live process holds.
    private bool IsClientReady(int clientId) => TryCloseOutOrders(clientId);

    // Every CoreGroup thread has finished a pass since the client's close: nothing it read from the client is still in flight.
    private bool IsClientDrained(int clientId)
    {
        foreach (int coreGroupId in _serverContext.ServerHeader.GetReadonlyRef().CoreGroupIds)
        {
            if (coreGroupId != SocketChannel.Admin && Volatile.Read(ref _drainAcknowledgedByCoreGroupId[coreGroupId].Value) < _drainRequestAtCloseByClientId[clientId])
                return false;
        }
        return true;
    }

    public void OnInstrumentHeader(in InstrumentHeader instrumentHeader)
    {
        _serverContext.OnInstrumentHeader(in instrumentHeader);
    }

    public void OnQuantityAhead(OrderId clientOrderId, int quantityAhead, int quantityBehind)
    {
        ref OrderState orderState = ref _serverContext.GetOrderState(clientOrderId).GetRef();
        if (orderState.OrderHeader.OrderId == clientOrderId)
        {
            // One 64-bit store, no lock (it would contend with OnOrderState): QuantityAhead @56 and QuantityBehind @60 are
            // adjacent and 8-aligned, so a reader never sees one updated without the other. Keep the two fields together.
            Unsafe.As<int, long>(ref orderState.QuantityAhead) = (uint)quantityAhead | ((long)quantityBehind << 32);
        }
    }

    // Keeps the state's NIC stamp: whoever received it from the exchange stamped it (see Spec.md "NIC timestamps")
    public OrderState OnOrderState(ref OrderState orderState)
    {
        ref OrderState existingOrderState = ref WriteOrderState(ref orderState);
        WriteToExecution(in existingOrderState.OrderHeader, in existingOrderState);
        OrderState?.Invoke(in existingOrderState);
        return existingOrderState;
    }

    private ref OrderState WriteOrderState(ref OrderState orderState)
    {
        ref SharedArrayEntry<OrderState> orderStateEntry = ref _serverContext.GetOrderState(orderState.OrderHeader.OrderId);
        ref SharedArrayEntry<OrderTarget> orderTargetEntry = ref _serverContext.GetOrderTarget(orderState.OrderHeader.OrderId);
        ref OrderState existingOrderState = ref orderStateEntry.GetRef();
        ref readonly OrderTarget existingOrderTarget = ref orderTargetEntry.GetReadonlyRef();

        bool isSeqInOrder = existingOrderState.OrderStateStatus == OrderStateStatus.Active && (orderState.OrderHeader.Seq >= existingOrderState.OrderHeader.Seq || orderState.OrderStateStatus == OrderStateStatus.Done);
        // handle case where exchange cancels order
        bool isSafeToOverwrite = existingOrderTarget.OrderHeader.OrderId == orderState.OrderHeader.OrderId && isSeqInOrder;

        if (isSafeToOverwrite)
        {
            int quantityFilled = Math.Abs(existingOrderState.QuantityFilled) > Math.Abs(orderState.QuantityFilled) ? existingOrderState.QuantityFilled : orderState.QuantityFilled;
            orderStateEntry.AcquireLock();
            existingOrderState.OrderHeader.Seq = orderState.OrderHeader.Seq;
            existingOrderState.ExchangeOrderId = orderState.ExchangeOrderId;
            existingOrderState.OrderProfile = orderState.OrderProfile;
            existingOrderState.OrderStateStatus = orderState.OrderStateStatus;
            existingOrderState.OrderStateReason = orderState.OrderStateReason;
            existingOrderState.QuantityFilled = quantityFilled;
            existingOrderState.OrderHeader.ExchangeTimestamp = orderState.OrderHeader.ExchangeTimestamp;
            existingOrderState.OrderHeader.NicTimestamp = orderState.OrderHeader.NicTimestamp;
            orderStateEntry.ReleaseLock();
            _riskLayer.OnOrderState(in existingOrderState);
        }
        return ref existingOrderState;
    }

    // The entry point for every refused target, the server's own (OnOrderTarget) and the exchange's (see Spec.md).
    public OrderRejected OnOrderRejected(ref OrderRejected orderRejected, string message)
    {
        // Why per reason: a refusal made only of races (a done order's OrderNotFound, an in-flight NotInSession) is discarded (see Spec.md)
        ref OrderState orderState = ref _serverContext.GetOrderState(orderRejected.OrderHeader.OrderId).GetRef();
        if (orderState.OrderStateStatus == OrderStateStatus.Done)
            orderRejected.OrderRejectedReasons.Replace((int)OrderRejectedReason.OrderNotFound, (int)OrderRejectedReason.StateIsDone);
        OrderRejectedReason notInSessionReason = RiskLayer.GetNotInSessionReason(in _serverContext.GetInstrument(orderRejected.OrderHeader.OrderId.InstrumentId).Header);
        orderRejected.OrderRejectedReasons.Replace((int)OrderRejectedReason.NotInSession, (int)notInSessionReason);

        if (orderState.OrderHeader.OrderId == orderRejected.OrderHeader.OrderId)
        {
            // A refused Create ends its order: the Done (which releases its risk) is published before the reject that explains it (see Spec.md).
            if (orderRejected.OrderTargetAction == OrderTargetAction.Create)
            {
                orderState.NewRejected(in orderRejected, out OrderState rejectedState);
                OnOrderState(ref rejectedState);
            }
            _riskLayer.OnOrderRejected(in orderRejected);
            Reject(in orderRejected, message);
            return orderRejected;
        }
        else
        {
            return new OrderRejected();
        }
    }

    public void Reject(in OrderRejected orderRejected, string message)
    {
        WriteToExecution(in orderRejected.OrderHeader, in orderRejected);
        if (orderRejected.IsDiscarded)
            return;
        // A manual order is not the algo's: its refusal is reported but never stops the strategy it books to (see Spec.md).
        if (orderRejected.OrderHeader.OrderId.IsAlgoOrder())
            OnControlAlgoStatus(orderRejected.OrderHeader.OrderId.StrategyId, orderRejected.OrderHeader.OrderId.InstrumentId, AlgoStatus.Stopped);
        OrderRejected?.Invoke(orderRejected, message);
    }

    // comes from client so parameter is consistent with framework
    public void OnOrderTarget(in OrderTarget orderTarget)
    {
        ref SharedArrayEntry<OrderState> orderStateEntry = ref _serverContext.GetOrderState(orderTarget.OrderHeader.OrderId);
        ref OrderState orderState = ref orderStateEntry.GetRef();

        bool isValid = _riskLayer.ValidateOrder(in orderTarget, out Bitset64 orderRejectedReasons);

        if (orderTarget.OrderTargetAction == OrderTargetAction.Create)
        {
            ref readonly MarketByPrice64 mbp64 = ref _serverContext.GetMarketByPrice64(orderTarget.OrderHeader.OrderId.InstrumentId).GetReadonlyRef();
            int quantityAhead = orderTarget.OrderProfile.Side == Side.Buy ? mbp64.Bids.GetQuantity(orderTarget.OrderProfile.Ticks) : mbp64.Asks.GetQuantity(orderTarget.OrderProfile.Ticks);
            orderStateEntry.AcquireLock();
            Execution.OrderState.NewInFlight(in orderTarget, out orderState);   // Why: qualified: inside Server, OrderState names the event
            orderState.QuantityAhead = quantityAhead;
            orderState.OrderHeader.NicTimestamp = Clock.Now;
            orderStateEntry.ReleaseLock();
            WriteToExecution(in orderState.OrderHeader, in orderState);
        }

        if (isValid)
        {
            OrderTarget?.Invoke(in orderTarget);
        }
        else
        {
            orderTarget.NewOrderRejected(orderRejectedReasons, OrderRejectedSource.Server, out OrderRejected orderRejected);
            orderRejected.OrderHeader.NicTimestamp = Clock.Now;   // Why: the server's own refusal is made now; the header it copied carries the client's send time
            OnOrderRejected(ref orderRejected, "Rejected by Server Risk Layer");
        }
    }

    public int OnAllocateInstrument(ref AllocateInstrument allocateInstrument)
    {
        ref ServerHeader serverHeader = ref _serverContext.ServerHeader.GetRef();
        if (allocateInstrument.InstrumentHeaderId >= serverHeader.InstrumentsCount)
            throw new ArgumentOutOfRangeException(nameof(allocateInstrument), "Server.AllocateInstrument: instrumentHeaderId out of range");

        int instrumentId = _serverContext.AllocateInstrument(allocateInstrument.InstrumentHeaderId);
        allocateInstrument.InstrumentId = instrumentId;

        ref InstrumentHeader instrumentHeader = ref _serverContext.GetInstrumentHeader(allocateInstrument.InstrumentHeaderId).GetRef();
        allocateInstrument.Symbol = instrumentHeader.Symbology.Symbol;
        allocateInstrument.ExchangeInstrumentId = instrumentHeader.Definition.ExchangeInstrumentId;

        if (_instrumentData[instrumentId] != null)
            return instrumentId; // already attached + seeded

        OpenInstrumentData(instrumentId, allocateInstrument.Symbol.ToString());

        WriteToAudit(SocketChannel.Admin, in allocateInstrument);
        // Why: the ServerStrategy is allocated every instrument (OnAllocateInstrument below) but never asked, so it gets the admin reply a
        // strategy gets for its own request, from which Logging's tap names its fill and position files
        WriteToAdmin(OrderIdAllocator.ServerStrategyId, in allocateInstrument);

        return instrumentId;
    }

    public void OnAllocateInstrument(int clientId, ref AllocateInstrument allocateInstrument)
    {
        ref ServerHeader serverHeader = ref _serverContext.ServerHeader.GetRef();
        if (clientId >= serverHeader.ClientIds.Length)
            throw new ArgumentOutOfRangeException(nameof(clientId), "Server.OnInstrumentAllocated: clientId out of range");

        // Spread ⇒ legs: a spread's legs must exist BEFORE the spread — CreateInstrument resolves
        // them and throws otherwise. Each leg is fully client-allocated too (the client tracks leg
        // positions and fills), but only the SPREAD — the instrument the client asked for — echoes
        // an admin reply: the client's GetInstrument handshake reads exactly one. See Spec.md.
        ref InstrumentHeader instrumentHeader = ref _serverContext.GetInstrumentHeader(allocateInstrument.InstrumentHeaderId).GetRef();
        if (instrumentHeader.Definition.InstrumentType == InstrumentType.Spread)
        {
            AllocateInstrument allocateLegInstrument = allocateInstrument;
            ref LeggedHeader leggedHeader = ref instrumentHeader.AsLegged();
            foreach (ref readonly LegHeader legHeader in leggedHeader.Legs)
            {
                allocateLegInstrument.InstrumentHeaderId = legHeader.InstrumentHeaderId;
                OnAllocateInstrument(clientId, ref allocateLegInstrument, writeAdminReply: false);
            }
        }

        OnAllocateInstrument(clientId, ref allocateInstrument, writeAdminReply: true);
    }

    private void OnAllocateInstrument(int clientId, ref AllocateInstrument allocateInstrument, bool writeAdminReply)
    {
        int instrumentId = OnAllocateInstrument(ref allocateInstrument);

        _serverContext.AllocateInstrument(clientId, instrumentId);

        // Strategy 0 is the ServerStrategy: it holds the union of every client's allocations (see Spec.md).
        if (clientId != OrderIdAllocator.ServerStrategyId)
            _serverContext.AllocateInstrument(OrderIdAllocator.ServerStrategyId, instrumentId);

        // After the work, not before: on entry InstrumentId is still -1 and Symbol is empty.
        Console.WriteLine($"{ServerName}::OnAllocateInstrument()\n{allocateInstrument}");

        AllocateInstrument?.Invoke(allocateInstrument);

        // Why last: a step that throws after the reply would make ReadAdmin send a refusal as well, a second reply the client never reads
        if (writeAdminReply)
            WriteToAdmin(clientId, in allocateInstrument);
    }

    // A client's position in an instrument it already reads. A spread's legs first: the client tracks leg positions and
    // fills, and only the spread, the position the client asked for, echoes an admin reply (as OnAllocateInstrument).
    public void OnAllocatePosition(int clientId, ref AllocatePosition allocatePosition)
    {
        int instrumentId = allocatePosition.InstrumentId;
        _serverContext.ThrowIfInstrumentIdOutOfRange(instrumentId);
        ref InstrumentHeader instrumentHeader = ref _serverContext.GetInstrumentHeaderByInstrumentId(instrumentId).GetRef();
        if (instrumentHeader.Definition.InstrumentType == InstrumentType.Spread)
        {
            foreach (ref readonly LegHeader legHeader in instrumentHeader.AsLegged().Legs)
                OnAllocatePosition(clientId, _serverContext.GetInstrumentHeader(legHeader.InstrumentHeaderId).GetReadonlyRef().State.InstrumentId);
        }

        OnAllocatePosition(clientId, instrumentId);
        allocatePosition.ClientId = clientId;
        WriteToAdmin(clientId, in allocatePosition);
        Console.WriteLine($"{ServerName}::OnAllocatePosition()\n{allocatePosition}");
    }

    private void OnAllocatePosition(int clientId, int instrumentId)
    {
        // The server's own position rows first: the instrument's first position makes them
        _serverContext.AllocatePosition(instrumentId);
        _serverContext.AllocatePosition(clientId, instrumentId);

        // Strategy 0 is the ServerStrategy: it holds the union of every client's positions (see Spec.md).
        if (clientId != OrderIdAllocator.ServerStrategyId)
            _serverContext.AllocatePosition(OrderIdAllocator.ServerStrategyId, instrumentId);

        // Remember this client now trades the instrument's CoreGroup, so ReadExecution polls that channel.
        int coreGroupId = _serverContext.GetInstrument(instrumentId).Header.State.CoreGroupId;
        _clientIdsByCoreGroupId[coreGroupId].AtomicSet(clientId);
    }

    // One fill event: the order's resulting state plus its fills. fills[0] is the order's own instrument (for a spread its
    // id, units and price, accounting only), then a spread's legs, one each (OrderId.InstrumentId rewritten to the leg); an
    // outright's span is fills[0] alone (see Spec.md "Fill span"). The fills' position rows take the fills; the RISK release
    // stays on the ORDER's instrument in order units — that is where ValidateOrder reserved — sized by the state-merge
    // delta, so a state that fails to apply releases nothing. Requires an order's legs to share the order's CoreGroup owner thread.
    public void OnFill(ref OrderState orderState, Span<Fill> fills)
    {
        ref readonly OrderState existingOrderState = ref _serverContext.GetOrderState(orderState.OrderHeader.OrderId).GetReadonlyRef();

        if (existingOrderState.OrderHeader.OrderId != orderState.OrderHeader.OrderId)
            throw new ArgumentOutOfRangeException(nameof(orderState), "Server.OnFill: unknown clientOrderId");

        // A resent fill (iLink PossRetransFlag) repeats a cumulative filled quantity the row already holds: drop it whole (see Spec.md).
        if (Math.Abs(orderState.QuantityFilled) <= Math.Abs(existingOrderState.QuantityFilled))
            return;

        // Why no stamp here: the receiver gave the state and its fills one NIC stamp, which keeps ring order (state, fill, position) in the audit
        foreach (ref readonly Fill fill in fills)
        {
            // Leg ids differ from the order's only in the InstrumentId bits, so GlobalIndex (client +
            // local slot) is the belongs-to-this-order check plain id equality can no longer be.
            if (fill.OrderHeader.OrderId.GlobalIndex != orderState.OrderHeader.OrderId.GlobalIndex)
                throw new ArgumentOutOfRangeException(nameof(fills), "Server.OnFill: fill does not belong to the order");
        }

        int strategyId = orderState.OrderHeader.OrderId.StrategyId;

        // Fill is atomic - no torn orderstate/position reads by clients. Acquire in fills order,
        // server row before local row per instrument: single-writer makes this a mirror convention,
        // not deadlock avoidance. WriteOrderState, not OnOrderState: row write + ledger only — the
        // forwards and callbacks run after release below.
        foreach (ref readonly Fill fill in fills)
        {
            int instrumentId = fill.OrderHeader.OrderId.InstrumentId;
            _serverContext.GetPositionHeader(instrumentId).AcquireLock();
            _serverContext.GetPositionHeader(strategyId, instrumentId).AcquireLock();
        }

        WriteOrderState(ref orderState);

        // A leg fill IS an outright fill: its instrument, quantity (spread qty × weight) and sign are
        // the leg's, so RiskLayer.OnFill releases the leg's own reservation directly — same as an
        // outright. Raw fill quantity, not a state delta: per-fill releases + the Done remainder
        // telescope to exactly the reserved worst, per leg.
        foreach (ref readonly Fill fill in fills)
        {
            int instrumentId = fill.OrderHeader.OrderId.InstrumentId;
            Instrument instrument = _serverContext.GetInstrument(instrumentId);
            _serverContext.GetPositionHeader(instrumentId).GetRef().OnFill(in fill, instrument);
            _serverContext.GetPositionHeader(strategyId, instrumentId).GetRef().OnFill(in fill, instrument);
            _riskLayer.OnFill(in fill);
        }

        for (int i = fills.Length - 1; i >= 0; i--)
        {
            int instrumentId = fills[i].OrderHeader.OrderId.InstrumentId;
            _serverContext.GetPositionHeader(strategyId, instrumentId).ReleaseLock();
            _serverContext.GetPositionHeader(instrumentId).ReleaseLock();
        }

        int coreGroupId = _serverContext.GetInstrument(orderState.OrderHeader.OrderId.InstrumentId).Header.State.CoreGroupId;
        WriteToExecution(in existingOrderState.OrderHeader, in existingOrderState);
        foreach (ref readonly Fill fill in fills)
        {
            WriteToExecution(strategyId, coreGroupId, in fill);
            WriteToExecution(strategyId, coreGroupId, in _serverContext.GetPositionHeader(strategyId, fill.OrderHeader.OrderId.InstrumentId).GetRef());
        }

        foreach (ref readonly Fill fill in fills)
        {
            WriteToAudit(coreGroupId, in fill);
            WriteToAudit(coreGroupId, in _serverContext.GetPositionHeader(fill.OrderHeader.OrderId.InstrumentId).GetRef());
        }

        OrderState?.Invoke(in existingOrderState);
        foreach (ref readonly Fill fill in fills)
            Fill?.Invoke(in fill);
    }

    // The exchange sends a trade ahead of the book message that tells the same change: the book takes the trade's lots at once.
    // Only the trade is broadcast: a client takes the same lots off its own book the same way (see Spec.md "A trade moves the book").
    public void OnTrade(in Trade trade, ReadOnlySpan<byte> src)
    {
        int instrumentId = trade.TickHeader.InstrumentId;

        ref SharedArrayEntry<MarketByPrice64> entry = ref _serverContext.GetMarketByPrice64(instrumentId);
        Span<byte> deltaSpan = stackalloc byte[trade.SizeOfDelta()];   // the levels' change, not broadcast: a client works it out from the trade

        // Why the ring write is inside the lock: a client copying the book never sees it changed with its message not yet on the ring (see Spec.md)
        entry.AcquireLock();
        entry.GetRef().OnTrade(in trade, src, deltaSpan);
        _instrumentData[instrumentId]?.Write(src);
        entry.ReleaseLock();
    }

    // Opens (once) the per-instrument broadcast ring this server writes market data to.
    public void OpenInstrumentData(int instrumentId, string symbol)
    {
        if (_instrumentData[instrumentId] != null)
            return;

        string name = SocketChannel.GetInstrumentDataName(ServerName, symbol);
        _instrumentData[instrumentId] = new WriteOnlySocket(name, SharedMemory.CreateOrOpen(name, SocketChannel.InstrumentDataChannelLength));
        _instrumentData[instrumentId]!.Recover();
    }

    // Broadcast a trade or a generic tick verbatim to the instrument's ring.
    public void WriteToInstrumentData<T>(in T tick) where T : unmanaged
    {
        ref readonly TickHeader tickHeader = ref MemoryMarshal.AsRef<TickHeader>(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in tick, 1)));
        _instrumentData[tickHeader.InstrumentId]?.Write(in tick);
    }

    // Moves the instrument's status; the exchange closing it ends its session: its product group's message-efficiency day and its fills count (see Spec.md)
    private void OnTradingStatusUpdate(ref InstrumentState instrumentState, in TradingStatusUpdate tradingStatusUpdate)
    {
        if (instrumentState.TradingStatus != tradingStatusUpdate.TradingStatus)
        {
            // Why: the time before the status, so a reader that sees the new status sees its time (see Spec.md)
            instrumentState.TradingStatusTimestamp = tradingStatusUpdate.TickHeader.ExchangeTimestamp;
            Volatile.Write(ref Unsafe.As<TradingStatus, byte>(ref instrumentState.TradingStatus), (byte)tradingStatusUpdate.TradingStatus);
        }
        if (tradingStatusUpdate.TradingStatus.IsClosed())
        {
            EndMessageEfficiencyDay(in instrumentState, in tradingStatusUpdate);
            _riskLayer.OnSessionClosed(tradingStatusUpdate.TickHeader.InstrumentId);
        }
    }

    // Moves one side of the price band; a deleted limit leaves that side unbounded
    private static void OnPriceLimitUpdate(ref InstrumentState instrumentState, in PriceLimitUpdate priceLimitUpdate)
    {
        bool isUpperPriceLimit = priceLimitUpdate.Side == Side.Buy;
        ref int ticksBound = ref isUpperPriceLimit ? ref instrumentState.UpperTicksBound : ref instrumentState.LowerTicksBound;
        int unboundedTicks = isUpperPriceLimit ? int.MaxValue : int.MinValue;
        Volatile.Write(ref ticksBound, priceLimitUpdate.StatisticHeader.IsDeleted ? unboundedTicks : priceLimitUpdate.Ticks);
    }

    // Moves the price grid when the tick says a new one; a day's restatement of the same grid changes nothing
    private static void OnTickSizeUpdate(ref InstrumentHeader instrumentHeader, in TickSizeUpdate tickSizeUpdate)
    {
        if (instrumentHeader.State.TickSize == tickSizeUpdate.TickSize)
            return;
        // Why refused: a variable-tick instrument's grid is its rule's finest step and its rule's bands are counted in it (see Spec.md "Tick bands")
        if (instrumentHeader.Definition.TickRuleType != TickRuleType.None)
            throw new InvalidDataException($"Server.OnTickSizeUpdate: tick size {tickSizeUpdate.TickSize} for instrument {tickSizeUpdate.TickHeader.InstrumentId}, which is on tick rule {instrumentHeader.Definition.TickRuleType}, must not happen; the converter must not write one");
        instrumentHeader.State.SetTickSize(tickSizeUpdate.TickSize);
    }

    /// Publishes a generic tick; one that changes the instrument's header changes it first, so a reader that sees the tick sees
    /// its header (see Spec.md "Generic ticks").
    public void OnGenericTick(in Tick tick)
    {
        // Step 1: the instrument's header
        ref InstrumentHeader instrumentHeader = ref _serverContext.GetInstrumentHeaderByInstrumentId(tick.TickHeader.InstrumentId).GetRef();

        // Step 2: what the tick changes in it
        switch (tick.TickHeader.GenericTickType)
        {
            case GenericTickType.TradingStatus:
                OnTradingStatusUpdate(ref instrumentHeader.State, in tick.As<TradingStatusUpdate>());
                break;
            case GenericTickType.PriceLimit:
                OnPriceLimitUpdate(ref instrumentHeader.State, in tick.As<PriceLimitUpdate>());
                break;
            case GenericTickType.ImpliedMatchingStatus:
                Volatile.Write(ref instrumentHeader.State.IsImpliedMatching, tick.As<ImpliedMatchingStatusUpdate>().IsImpliedMatching);
                break;
            case GenericTickType.ShortSaleStatus:
                Volatile.Write(ref Unsafe.As<ShortSaleStatus, byte>(ref instrumentHeader.AsStock().ShortSaleStatus), (byte)tick.As<ShortSaleStatusUpdate>().ShortSaleStatus);
                break;
            case GenericTickType.TickSize:
                OnTickSizeUpdate(ref instrumentHeader, in tick.As<TickSizeUpdate>());
                break;
        }

        // Step 3: to the instrument's subscribers
        WriteToInstrumentData(in tick);
    }

    // Starts the next message-efficiency day of this instrument's product group; in Realtime the day that ended is posted on the
    // audit channel and Logging appends it to the group's file. CoreGroup thread: no I/O.
    private void EndMessageEfficiencyDay(in InstrumentState instrumentState, in TradingStatusUpdate tradingStatusUpdate)
    {
        ref MessageEfficiency messageEfficiency = ref _serverContext.GetMessageEfficiency(instrumentState.ProductGroupId).GetRef();
        MessageEfficiency endedMessageEfficiency = messageEfficiency;
        DateTime local = Session.CME.ConvertToLocal(tradingStatusUpdate.TickHeader.ExchangeTimestamp);
        // Why only on a change: every instrument of the group closes; the first ends the day, the rest find it already ended
        if (messageEfficiency.Reset(local) && Clock.Mode == ClockMode.Realtime)
            WriteToAudit(instrumentState.CoreGroupId, in endedMessageEfficiency);
    }

    // Posts every product group's message-efficiency row on the audit channel at shutdown; Logging appends each to its group's file,
    // read back when the group is next allocated. Call before the audit link closes: Logging drains it on close.
    private void PostMessageEfficiencies()
    {
        int productGroupCount = _serverContext.ServerHeader.GetReadonlyRef().InstrumentIds.Length;
        for (int productGroupId = 0; productGroupId < productGroupCount; productGroupId++)
        {
            ref SharedArrayEntry<MessageEfficiency> messageEfficiencyEntry = ref _serverContext.GetMessageEfficiency(productGroupId);
            if (messageEfficiencyEntry.IsEmpty())
                return;
            // Why a plain read: a strategy that died mid-write would make a seqlocked read spin for ever and hang the close
            WriteToAudit(SocketChannel.Admin, in messageEfficiencyEntry.GetReadonlyRef());
        }
    }

    public void OnMarketByPrice(in MarketByPrice marketByPrice, Span<byte> src)
    {
        int instrumentId = marketByPrice.TickHeader.InstrumentId;
        ref SharedArrayEntry<MarketByPrice64> entry = ref _serverContext.GetMarketByPrice64(instrumentId);
        ref MarketByPrice64 mbp64 = ref entry.GetRef();

        // Snapshot->update conversion writes here. Must outlive the Write() below, since deltaSpan
        // points into it on the snapshot path, so it lives at function scope (not inside the branch).
        // Worst case the diff touches book + snapshot levels = up to 128 per side.
        Span<byte> updateBuffer = stackalloc byte[MarketByPrice.SizeOf(128, 128)];
        // scoped: without it deltaSpan defaults to caller-scope and cannot take a slice of the
        // stackalloc above. Nothing here escapes the method, so local scope is what we want.
        scoped Span<byte> deltaSpan = default;
        bool isDeltas = false;

        if (marketByPrice.TickHeader.TickType == TickType.MarketByPriceSnapshot)
        {
            Span<byte> pastSpan = stackalloc byte[MarketByPrice.SizeOf(64, 64)];
            mbp64.CopyToSnapshot(instrumentId, ref pastSpan);

            ref MarketByPrice update = ref MarketByPrice.SnapshotAsUpdate(pastSpan, src, updateBuffer);
            deltaSpan = updateBuffer.Slice(0, update.SizeOf());

            entry.AcquireLock();
            isDeltas = mbp64.TrySetAsDeltas(deltaSpan);
        }
        else if (marketByPrice.TickHeader.TickType == TickType.MarketByPriceUpdate)
        {
            deltaSpan = src;

            entry.AcquireLock();
            isDeltas = mbp64.TrySetAsDeltas(deltaSpan);
        }
        else if (marketByPrice.TickHeader.TickType == TickType.MarketByPriceDelta)
        {
            deltaSpan = src;

            entry.AcquireLock();
            isDeltas = mbp64.TrySet(deltaSpan);
        }
        else
            return;

        // Why the ring write is inside the lock: a client copying the book never sees it changed with its message not yet on the ring (see Spec.md)
        if (isDeltas)
            _instrumentData[instrumentId]?.Write(deltaSpan);
        entry.ReleaseLock();
    }

    // Canonical return-channel writer. EVERY write to a CoreGroup channel (fill, state, reject,
    // position) funnels through here. The CoreGroup thread is the only writer today; the
    // per-CoreGroup spinlock stays so a rare off-thread writer on the same CCD can never tear the
    // SPSC ring, and an uncontended lock costs nothing on this (hot) path.
    public void WriteToExecution<T>(int clientId, int coreGroupId, in T value) where T : unmanaged
    {
        using RAIISpinLock spinLock = new(ref _recvFromExchangeLocks[coreGroupId].Flag);
        _serverSocket.Write(clientId, coreGroupId, in value);
    }

    // Convenience overload for the order/admin/reject paths: derive (clientId, CoreGroupId) from the
    // message's OrderHeader, then funnel through the locked writer above. C++ read value.OrderHeader
    // off the template parameter; C# cannot, so the caller passes it.
    public void WriteToExecution<T>(in OrderHeader orderHeader, in T value) where T : unmanaged
    {
        int coreGroupId = _serverContext.GetInstrument(orderHeader.OrderId.InstrumentId).Header.State.CoreGroupId;
        WriteToExecution(orderHeader.OrderId.ClientId, coreGroupId, in value);
    }

    // Per-CoreGroup audit: channelId == CoreGroupId (0 = admin). Each CoreGroup thread owns its own
    // audit channel and admin owns channel 0, so every channel is single-writer => no lock and no
    // cross-CCD bounce on the fill path.
    public void WriteToAudit<T>(int channelId, in T value) where T : unmanaged
    {
        _audit.Write(channelId, in value);
    }

    public void WriteToAdmin<T>(int clientId, in T value) where T : unmanaged
    {
        _serverSocket.Write(clientId, SocketChannel.Admin, in value);
    }

    public void Stop()
    {
        _serverSocket.Stop();
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;
        _isDisposed = true;

        _serverSocket.Dispose();

        foreach (WriteOnlySocket? instrumentData in _instrumentData)
            instrumentData?.Dispose();

        // Why after the server socket: its listen thread, the injection sockets' writer, has stopped
        foreach (InProcessSocket<OrderTarget>? orderTargetSocket in _orderTargetSockets)
            orderTargetSocket?.Dispose();

        // Why after the server socket: its admin thread, the admin channel's only other writer, has stopped
        if (Clock.Mode == ClockMode.Realtime)
            PostMessageEfficiencies();
        _audit.Dispose();
        _loggingServer.Dispose();
        _serverContext.Dispose();
        _serverHeaderBox.Dispose();
    }

    public void LoadClients(Timestamp date)
    {
        FileSystemPath clientsFilePath = _serverContext.GetClientsFilePath(date);
        if (!File.Exists(clientsFilePath))
            return;

        foreach (string line in File.ReadLines(clientsFilePath))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            SocketHeader socketHeader = Json.Deserialize<SocketHeader>(line);
            socketHeader.ClientId = _serverContext.AllocateClientId(in socketHeader);
            // Why: at startup a refused client is a broken clients file, not a connect to answer: stop loudly
            if (socketHeader.ClientId < 0)
                throw new InvalidOperationException($"Server.LoadClients: {socketHeader.ClientName} refused: {(ConnectRefusal)socketHeader.ClientId}.");
            _serverSocket.CreateDetatchedClient(in socketHeader);
            OnClientAllocated(in socketHeader);
        }
    }

    public void LoadInstruments(Timestamp date)
    {
        FileSystemPath instrumentsFilePath = _serverContext.GetInstrumentsFilePath(date);
        if (!File.Exists(instrumentsFilePath))
            return;

        foreach (string line in File.ReadLines(instrumentsFilePath))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            AllocateInstrument allocateInstrument = Json.Deserialize<AllocateInstrument>(line);
            allocateInstrument.InstrumentHeaderId = _serverContext.GetInstrumentHeaderIdByExchangeInstrumentId(allocateInstrument.ExchangeInstrumentId);
            if (allocateInstrument.InstrumentHeaderId < 0)
            {
                Console.WriteLine($"Server.LoadInstruments: {allocateInstrument.Symbol} (exchange instrument id {allocateInstrument.ExchangeInstrumentId}) is no longer listed; not restored.");
                continue;
            }
            // The full client path, not the server-only one: it restores the client and ServerStrategy
            // allocations and fires AllocateInstrument, which an exchange adapter needs to rebuild routers
            // and market data for orders still working at the exchange after a restart.
            OnAllocateInstrument(allocateInstrument.ClientId, ref allocateInstrument);
        }
    }

    /// At startup, loads every position this server holds that is not flat, whether or not anyone asks for it: its own (the
    /// instrument, the server's rows and strategy 0's) and each strategy's whose last position line this server wrote (the
    /// strategy's name is given a client id with no process behind it), so a workspace shows the positions and can trade them
    /// out (see Spec.md "A position the server holds is always loaded"). Call once the instrument headers are published and
    /// before Connect(). Throws, after loading the rest, if a file names an instrument that is not listed.
    public void LoadPositions()
    {
        List<string> _unlistedSymbols = new();

        // Step 1: the server's own positions (the instrument, then the server's rows and strategy 0's)
        foreach (string positionFilePath in Directory.EnumerateFiles(ServerContext.GetPositionsDirectoryPath(_serverContext.DirectoryPath), "*.position"))
        {
            if (!TryGetLoadableInstrumentHeaderId(positionFilePath, isServerNameRequired: false, _unlistedSymbols, out int instrumentHeaderId))
                continue;
            AllocateInstrument allocateInstrument = new AllocateInstrument() { InstrumentHeaderId = instrumentHeaderId, ClientId = OrderIdAllocator.ServerStrategyId };
            OnAllocateInstrument(OrderIdAllocator.ServerStrategyId, ref allocateInstrument, writeAdminReply: false);
            _serverContext.AllocatePosition(allocateInstrument.InstrumentId);
            _serverContext.AllocatePosition(OrderIdAllocator.ServerStrategyId, allocateInstrument.InstrumentId);
        }

        // Step 2: each strategy's positions that this server wrote. Why not strategy 0's folder or a GUI's: strategy 0 is loaded above, and a GUI books to its principal
        foreach (string clientName in Directory.EnumerateDirectories(ClientContext.DirectoriesPath))
        {
            string positionsDirectoryPath = ServerContext.GetPositionsDirectoryPath(clientName);
            bool isStrategy = clientName != _serverContext.ServerStrategyName.ToString() && !ManualClient.IsGuiName(clientName) && Directory.Exists(positionsDirectoryPath);
            if (!isStrategy)
                continue;
            foreach (string positionFilePath in Directory.EnumerateFiles(positionsDirectoryPath, "*.position"))
            {
                if (!TryGetLoadableInstrumentHeaderId(positionFilePath, isServerNameRequired: true, _unlistedSymbols, out int instrumentHeaderId))
                    continue;
                int clientId = AllocateDetachedClient(clientName);
                AllocateInstrument allocateInstrument = new AllocateInstrument() { InstrumentHeaderId = instrumentHeaderId, ClientId = clientId };
                // Why with its admin reply, though no process reads it: Logging's tap names the client's fill and position files from it
                OnAllocateInstrument(clientId, ref allocateInstrument);
                OnAllocatePosition(clientId, allocateInstrument.InstrumentId);
            }
        }

        if (_unlistedSymbols.Count > 0)
            throw new InvalidOperationException($"Server.LoadPositions: {string.Join(", ", _unlistedSymbols)}, must be listed instruments: the server holds a position in each; flatten its position file if the contract has expired, or publish its instrument and restart");
    }

    // The instrument of a position file that is to be loaded. False for an empty or flat file; for a strategy's file whose last line
    // another server wrote, or no server (a line from before 2026-12-04); and for a symbol that is not listed, which is added to unlistedSymbols.
    private bool TryGetLoadableInstrumentHeaderId(string positionFilePath, bool isServerNameRequired, List<string> unlistedSymbols, out int instrumentHeaderId)
    {
        instrumentHeaderId = -1;
        string? positionLine = Tools.Tools.ReadLastLine(positionFilePath);
        if (positionLine == null || Json.Deserialize<PositionHeader>(positionLine).Quantity == 0)
            return false;
        if (isServerNameRequired && GetServerName(positionLine) != ServerName.ToString())
            return false;

        string symbol = Path.GetFileNameWithoutExtension(positionFilePath);
        instrumentHeaderId = _serverContext.GetInstrumentHeaderIdBySymbol(symbol);
        if (instrumentHeaderId < 0 && !unlistedSymbols.Contains(symbol))
            unlistedSymbols.Add(symbol);
        return instrumentHeaderId >= 0;
    }

    // The server that wrote a position line (Logging writes it into each line of a client's position files), or "" when the line names none.
    private static string GetServerName(string positionLine)
    {
        using System.Text.Json.JsonDocument jsonDocument = System.Text.Json.JsonDocument.Parse(positionLine);
        bool isServerNamed = jsonDocument.RootElement.TryGetProperty("OrderHeader", out System.Text.Json.JsonElement orderHeader) && orderHeader.TryGetProperty("ServerName", out System.Text.Json.JsonElement serverName);
        return isServerNamed ? orderHeader.GetProperty("ServerName").GetString() ?? "" : "";
    }

    // The id of the client of this name; one the server has not seen is created Detached, with no process behind it, as LoadClients creates a persisted one.
    private int AllocateDetachedClient(string clientName)
    {
        if (_serverContext.TryGetClientId(new String256(clientName), out int clientId))
            return clientId;

        SocketHeader socketHeader = new SocketHeader(ServerName.ToString(), clientName, SocketChannel.ChannelLengths, SocketChannel.ChannelLengths, clientProcessId: 0);
        socketHeader.ClientId = _serverContext.AllocateClientId(in socketHeader);
        if (socketHeader.ClientId < 0)
            throw new InvalidOperationException($"Server.AllocateDetachedClient: {clientName} refused: {(ConnectRefusal)socketHeader.ClientId}, must be given a client id to load its positions; free a client id and restart");
        _serverSocket.CreateDetatchedClient(in socketHeader);
        OnClientAllocated(in socketHeader);
        return socketHeader.ClientId;
    }

    public void SaveClient(in SocketHeader socketHeader, Timestamp date)
    {
        FileSystemPath clientsFilePath = _serverContext.GetClientsFilePath(date);
        string line = Json.SerializeToLine(socketHeader);
        File.AppendAllLines(clientsFilePath, new string[] { line });
    }

    public void SaveInstrument(in AllocateInstrument allocateInstrument, Timestamp date)
    {
        FileSystemPath instrumentsFilePath = _serverContext.GetInstrumentsFilePath(date);
        string line = Json.SerializeToLine(allocateInstrument);
        File.AppendAllLines(instrumentsFilePath, new string[] { line });
    }

    private void OnClientAllocated(in SocketHeader socketHeader)
    {
        Console.WriteLine($"{ServerName}::OnClientAllocated()\n{socketHeader}");

        // this is the open signal for the logger
        _loggingServer.Write(in socketHeader);
        AllocateClient?.Invoke(in socketHeader);
    }

    // Fired by the listen thread only (exactly-once per close — see Spec.md "Socket close
    // protocol"), which is what lets the cross-segment TryCloseOutOrders and bitset clearing live
    // here instead of a hub-side PollDisconnects.
    private void OnClientClosed(int clientId)
    {
        // Why: Interlocked, a full fence: a CoreGroup thread that reads the new request also sees the client Detached
        _drainRequestAtCloseByClientId[clientId] = Interlocked.Increment(ref _drainRequest.Value);
        TryCloseOutOrders(clientId);

        for (int coreGroupId = 0; coreGroupId < _clientIdsByCoreGroupId.Length; coreGroupId++)
        {
            _clientIdsByCoreGroupId[coreGroupId].AtomicClear(clientId);
        }

        ClientClosed?.Invoke(clientId);
    }

    private void OnClientOpened(int clientId)
    {
        Console.WriteLine("OnClientOpened: clientId " + clientId);
        foreach (int instrumentId in _serverContext.GetPositionIdsByClientId(clientId).GetReadonlyRef())
        {
            _clientIdsByCoreGroupId[_serverContext.GetInstrument(instrumentId).Header.State.CoreGroupId].AtomicSet(clientId);
            Console.WriteLine($"Trades instrumentId {instrumentId} ({_serverContext.GetInstrument(instrumentId).Symbol})");
        }
            
    }

    private void OnClientDeallocated(in SocketHeader socketHeader)
    {
        SocketHeader clientSocketHeaderCopy = socketHeader;
        clientSocketHeaderCopy.ClientToServerChannelCount = 0;
        clientSocketHeaderCopy.ServerToClientChannelCount = 0;
        // this is the close signal for logger
        _loggingServer.Write(in clientSocketHeaderCopy);
    }
}
//END_FILE HFT/Provider/Server.cs
