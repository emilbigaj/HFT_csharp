//BEGIN_FILE HFT/Provider/Server.cs
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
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
    private readonly WriteOnlySocket?[] _instrumentData;   // per instrument in use: its product group's broadcast ring, one socket shared by the group (see Spec.md "One ring per product group")
    private readonly Dictionary<string, WriteOnlySocket> _marketDataRingsByName = new();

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

    // Per-CoreGroup injection socket: what another thread wants done to an order or a position, it writes here (Inject), and the
    // ReadExecution(cg) thread reads it as it reads a client's channel, so it stays the sole order sender and the positions' only writer
    // (see Spec.md "A position has one writer").
    private readonly InProcessSocket?[] _injectionSockets = new InProcessSocket?[8];

    // What ReadExecution reads messages from: a client's channel or the injection socket. Structs, so the shared loop is compiled for each and inlined.
    private interface IMessageSource
    {
        ReadStatus TryRead(out ReadOnlySpan<byte> rdst);
    }

    private readonly struct ClientChannel(ServerSocket serverSocket, int clientId, int coreGroupId) : IMessageSource
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadStatus TryRead(out ReadOnlySpan<byte> rdst) => serverSocket.TryRead(clientId, coreGroupId, out rdst);
    }

    private readonly struct InjectionChannel(InProcessSocket injectionSocket) : IMessageSource
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadStatus TryRead(out ReadOnlySpan<byte> rdst) => injectionSocket.TryRead(out rdst);
    }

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

    private readonly uint _firstGeneration = (uint)OrderIdAllocator.GetFirstGeneration(DateTime.UtcNow);   // an order id below it was made before this server started
    private Timestamp _weekBegin = Timestamp.FromDateTime(OrderIdAllocator.GetWeekBegin(DateTime.UtcNow));   // of the week whose position ids this server holds (LoadAllocatedPositions); a fill from before it names another week's

    // The fills each book's files held at startup, and the missed ones booked since: the server's own, and every strategy's. Read by OnMissedFill only.
    private readonly HashSet<BookedFill> _bookedServerFills = new();
    private readonly HashSet<BookedFill> _bookedStrategyFills = new();
    private bool _bookedFillsLock;   // guards both: after a restart several CoreGroup threads can book missed fills at once
    private readonly record struct BookedFill(ulong ClientOrderId, ulong FillId);   // Why both: the exchange repeats a fill id on other orders (see Spec.md "A fill the last server missed")

    private bool _isDisposed;

    public ServerContext Context => _serverContext;

    // Whether a live server refuses to start without its CalendarPublisher; a backtest's ServerSimulator publishes itself (see Spec.md "Production calendar processes")
    public static bool IsCalendarRequired { get; set; } = true;

    public static readonly ServerHeader DefaultServerHeader = new ServerHeader()
    {
        ServerName = new String256("ServerName"),
    };

    public OrderTargetHandler? OrderTarget;
    public OrderStatedHandler? OrderState;
    public Action<OrderRejected, string>? OrderRejected;
    public FillHandler? Fill;
    public Action<string>? Alert;   // what the owner must send the operator at once; raised on a CoreGroup thread

    public Action<AllocateInstrument>? AllocateInstrument;
    public Action<AllocatePosition>? AllocatePosition;   // a position was made, not merely asked for: the caller keeps it in the week's file (SavePosition)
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

        _instrumentData = new WriteOnlySocket?[serverHeader.InstrumentIdsCapacity];
        // One slot per channel: channel index == CoreGroupId.
        _clientIdsByCoreGroupId = new Bitset64[SocketChannel.ChannelCount];
        _drainAcknowledgedByCoreGroupId = new PaddedLong[SocketChannel.ChannelCount];
        _drainRequestAtCloseByClientId = new long[serverHeader.ClientIds.Length];


        // One injection socket per EXECUTION CoreGroup (admin carries none). Its writer waits while it is full, so its length bounds no close-out
        foreach (int coreGroupId in serverHeader.CoreGroupIds)
        {
            if (coreGroupId != SocketChannel.Admin)
                _injectionSockets[coreGroupId] = new InProcessSocket($"{ServerName}.Injection{coreGroupId}", OrderIdAllocator.ManualOrderRowsCapacity, Unsafe.SizeOf<PositionOrderTarget>());   // the largest message injected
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

    // Hands a message about an order or a position to the thread that owns it, its instrument's CoreGroup's. The listen and admin threads
    // call this instead of writing a row or sending; a full socket makes them wait for the CoreGroup thread to read (see Spec.md "The injection queue is the sockets' ring").
    private void Inject<T>(OrderId orderId, in T message) where T : unmanaged => Inject(_serverContext.GetInstrumentId(orderId), in message);
    private void Inject<T>(int instrumentId, in T message) where T : unmanaged => _injectionSockets[_serverContext.GetInstrument(instrumentId).Header.State.CoreGroupId]!.Write(in message);

    // Refuses a fill that is then in no position: the algo stops on the position it names, and the exception tells the caller, who alerts. Why no
    // text at the callers: it would grow the frame every ordinary fill sets up.
    [DoesNotReturn, MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowFillRefused(in Fill fill, OrderId orderId)
    {
        if (_serverContext.IsPositionAllocated(orderId))
            Inject(orderId, new ControlAlgoStatus() { OrderId = orderId, AlgoStatus = AlgoStatus.Stopped });   // Why not here: an unknown id may name a position of another CoreGroup's thread
        throw new InvalidOperationException($"Server.OnFill: fill {fill.FillId} of {fill.Quantity} at {fill.Price}, order {fill.OrderHeader.OrderId.ClientOrderId}, traded {fill.OrderHeader.ExchangeTimestamp}, in an event of order {orderId.ClientOrderId}, must be of that order, and it one this server holds or one made before it started on a position it restored; it is not booked and the algo is stopped on its position: correct the position by hand and find out why before resuming");
    }

    // Per-CoreGroup hot loop: ONE thread per CoreGroup runs ReadFromIlink() then this with its own
    // coreGroupId, so exchange fills/states/rejects and every connected client's targets and controls
    // for THIS segment apply on the same thread — every row the segment owns has exactly one writer.
    // One reader thread per (client, channel) => SPSC-safe; different segments touch different
    // ReadOnlySockets. It reads the injection socket first, by the same code (what other threads want done).
    // Realtime: the caller wraps this in try/catch -> AlertManager.OnException (as Scenario's ReadSocket loop); simulation: the Clock's exceptions go to the AlertManager.
    /// Drains the injection socket and every client's channel for this CoreGroup. Returns true if it read anything.
    public bool ReadExecution(int coreGroupId)
    {
        // Why the clients before the injection socket: a client polled from this pass on was announced after what was injected for it, so that is read first
        Bitset64 clientIds = new Bitset64(_clientIdsByCoreGroupId[coreGroupId].AtomicLoad());
        bool isRead = ReadInjectionSocket(coreGroupId);
        foreach (int clientId in clientIds)
            isRead |= ReadMessages(new ClientChannel(_serverSocket, clientId, coreGroupId), isInjected: false);

        // Why: one cached read per pass; a write only after a client closed: everything this pass read is now handled (see Spec.md)
        long drainRequest = Volatile.Read(ref _drainRequest.Value);
        if (drainRequest != _drainAcknowledgedByCoreGroupId[coreGroupId].Value)
            Volatile.Write(ref _drainAcknowledgedByCoreGroupId[coreGroupId].Value, drainRequest);
        return isRead;
    }

    // The CoreGroup thread's, and before the threads run the loader's (LoadAllocatedPositions).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool ReadInjectionSocket(int coreGroupId)
    {
        InProcessSocket? injectionSocket = _injectionSockets[coreGroupId];
        return injectionSocket != null && ReadMessages(new InjectionChannel(injectionSocket), isInjected: true);
    }

    // Reads and handles every message waiting on a client's channel or the injection socket. Returns true if it read anything. Hot path: no allocation.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool ReadMessages<TMessageSource>(TMessageSource messageSource, bool isInjected) where TMessageSource : struct, IMessageSource
    {
        bool _isRead = false;
        while (messageSource.TryRead(out ReadOnlySpan<byte> rdst) == ReadStatus.New)
        {
            if (rdst.IsEmpty)
                continue;
            _isRead = true;
            OnExecutionMessage(rdst, isInjected);
        }
        return _isRead;
    }

    // One message for this CoreGroup, whoever sent it. CoreGroup thread only.
    private void OnExecutionMessage(ReadOnlySpan<byte> rdst, bool isInjected)
    {
        switch (rdst[0])
        {
            case (byte)OrderType.OrderTarget:
            {
                ref readonly OrderTarget orderTarget = ref MemoryMarshal.AsRef<OrderTarget>(rdst);
                // Why: Logging's tap records what a client sent; what the server sends itself it puts on record here
                if (isInjected)
                    SendServerOrderTarget(in orderTarget);
                else
                    OnOrderTarget(in orderTarget);
                break;
            }
            case (byte)OrderType.OrderRejected:
            {
                ref readonly OrderRejected orderRejected = ref MemoryMarshal.AsRef<OrderRejected>(rdst);
                // A manual order is not the algo's: its refusal never stops the strategy it books to (see Spec.md).
                if (orderRejected.OrderHeader.OrderId.IsAlgoOrder())
                    OnControlAlgoStatus(orderRejected.OrderHeader.OrderId, AlgoStatus.Stopped);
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
                // Why: a user's stop or reduce-only ends the algo's orders now, not on its next tick (a working order could still grow
                // the position); the algo sends again what reduce-only allows; a reject's stop (above) leaves them to the algo
                OnControlAlgoStatus(controlAlgoStatus.OrderId, controlAlgoStatus.AlgoStatus, shouldCancelAlgoOrders: controlAlgoStatus.AlgoStatus != AlgoStatus.Live);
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
            case (byte)ControlType.PositionRows when isInjected:   // Why only then: no client may move a position's order rows
            {
                ref readonly ControlPositionRows controlPositionRows = ref MemoryMarshal.AsRef<ControlPositionRows>(rdst);
                OnControlPositionRows(in controlPositionRows);
                break;
            }
            case (byte)ControlType.SessionClosed when isInjected:
            {
                OnControlSessionClosed(in MemoryMarshal.AsRef<ControlSessionClosed>(rdst));
                break;
            }

        }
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
    // WorkingRisk, so an edit cannot rewind a reservation (see Spec.md). A server position's (a server workspace's) is the firm's limit.
    public void OnControlRiskLimit(in ControlRiskLimit controlRiskLimit) =>
        SetRiskLimit(controlRiskLimit.OrderId, controlRiskLimit.NewRiskLimit(_serverContext.GetInstrumentId(controlRiskLimit.OrderId)));

    // CoreGroup thread only — the request row's sole writer. A request replaces the one waiting; an answer counts only for the request
    // it copies, and either answer clears the row, so it leaves every widget (see Spec.md "Risk limit requests").
    public void OnRiskLimitRequest(in RiskLimitRequest riskLimitRequest)
    {
        // Step 1: the request waiting on this server position; a strategy's own limit is edited at once, never asked for
        if (!riskLimitRequest.OrderId.IsServerPosition)
            return;
        ref SharedArrayEntry<RiskLimitRequest> pendingEntry = ref _serverContext.GetRiskLimitRequest(riskLimitRequest.OrderId.PositionId);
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
            SetRiskLimit(riskLimitRequest.OrderId, in pending.RiskLimit);
        pendingEntry.Write(new RiskLimitRequest());
    }

    // Sets a limit row's config fields from these limits and puts the row on record. CoreGroup thread only.
    private void SetRiskLimit(OrderId orderId, in RiskLimit limits)
    {
        // Step 1: the row: the firm's for a server position, else that strategy's
        ref SharedArrayEntry<RiskLimit> riskLimitEntry = ref _serverContext.GetRiskLimit(orderId);

        // Step 2: its config fields
        ref RiskLimit riskLimit = ref riskLimitEntry.GetRef();
        riskLimitEntry.AcquireLock();
        riskLimit.MaxOrderQuantity = limits.MaxOrderQuantity;
        riskLimit.MaxPositionQuantity = limits.MaxPositionQuantity;
        riskLimit.MaxFillsPerSession = limits.MaxFillsPerSession;
        riskLimit.Timestamp = Clock.Now;
        riskLimitEntry.ReleaseLock();

        // Step 3: on record, where its file is read back at allocation
        WriteToRecord(orderId, in riskLimit);
    }

    // Puts a position's server-owned row on record: a server position's on the audit channel, Logging keeping it under <server>; a
    // strategy's on its execution channel, Logging's tap keeping it under <strategy>. CoreGroup thread only.
    private void WriteToRecord<T>(OrderId orderId, in T row) where T : unmanaged
    {
        int coreGroupId = _serverContext.GetCoreGroupId(orderId);
        if (orderId.IsServerPosition)
            WriteToAudit(coreGroupId, in row);
        else
            WriteToExecution(_serverContext.GetStrategyId(orderId), coreGroupId, in row);
    }

    // CoreGroup thread only (ReadExecution, Reject): the position row's writer alongside OnFill. A strategy position's switch is its
    // own; a server position's (a server workspace's) is the master switch, which every algo on the instrument also needs Live. A spread has
    // no switch: setting it sets its legs', and every spread of the book that trades one of them follows (see Spec.md "Algo stop").
    public void OnControlAlgoStatus(OrderId orderId, AlgoStatus algoStatus, bool shouldCancelAlgoOrders = false)
    {
        // Step 1: the outright's own switch, or each of the spread's legs'
        ref readonly PositionHeader positionHeader = ref _serverContext.GetPositionHeader(orderId).GetReadonlyRef();
        Instrument instrument = _serverContext.GetInstrument(positionHeader.InstrumentId);
        for (int legIndex = 0; legIndex < instrument.Legs.Length; legIndex++)
        {
            OrderId legOrderId = instrument.IsLegged ? orderId.NewLegOrderId(positionHeader.LegPositionIds[legIndex]) : orderId;
            SetAlgoStatus(legOrderId, algoStatus, shouldCancelAlgoOrders, isNamedByUser: !instrument.IsLegged);
        }

        // Step 2: every spread of the same book that trades one of them, from its legs. Why the fence: a spread made meanwhile is either
        // counted here or sees the legs just written (IsAlgoStatusStale has the other one)
        Interlocked.MemoryBarrier();
        ref readonly ServerHeader serverHeader = ref _serverContext.ServerHeader.GetReadonlyRef();
        int positionsCount = orderId.IsServerPosition ? serverHeader.ServerPositionsCount : serverHeader.StrategyPositionsCount;
        for (int positionId = 0; positionId < positionsCount; positionId++)
        {
            OrderId spreadOrderId = orderId with { PositionId = positionId };
            ref readonly PositionHeader spreadPositionHeader = ref _serverContext.GetPositionHeader(spreadOrderId).GetReadonlyRef();
            if (!spreadPositionHeader.IsAllocated || spreadPositionHeader.StrategyId != positionHeader.StrategyId)
                continue;
            Instrument spreadInstrument = _serverContext.GetInstrument(spreadPositionHeader.InstrumentId);
            if (spreadInstrument.IsLegged && spreadInstrument.SharesLegWith(instrument))
                SetAlgoStatus(spreadOrderId, algoStatus, shouldCancelAlgoOrders, isNamedByUser: !instrument.IsLegged || positionId == orderId.PositionId);
        }
    }

    // What the admin thread found missing on a position it had just handed out: its block of order rows, or, on a spread, a click on a leg
    // that came before the spread could be found. CoreGroup thread only.
    private void OnControlPositionRows(in ControlPositionRows controlPositionRows)
    {
        if (controlPositionRows.OrderRowCount > 0)
            _serverContext.SetOrderRows(in controlPositionRows);
        AlgoStatus algoStatus = _serverContext.GetPositionHeader(controlPositionRows.OrderId).GetReadonlyRef().AlgoStatus;
        SetAlgoStatus(controlPositionRows.OrderId, algoStatus, shouldCancelAlgoOrders: false, isNamedByUser: false);   // an outright keeps its own, a spread takes its legs'
    }

    // One row's status, on record when it changed, as a fill's rows are. Its orders are cancelled when it changed or the user named it. Why not
    // always: Stop All names every row, and each leg's orders would be cancelled again for every spread on it.
    private void SetAlgoStatus(OrderId orderId, AlgoStatus algoStatus, bool shouldCancelAlgoOrders, bool isNamedByUser)
    {
        bool isChanged = _serverContext.TrySetAlgoStatus(orderId, algoStatus);
        if (isChanged)
            WriteToRecord(orderId, in _serverContext.GetPositionHeader(orderId).GetRef());
        if (shouldCancelAlgoOrders && (isChanged || isNamedByUser))
            CancelAlgoOrders(orderId);
    }

    // CoreGroup thread only: the position rows' writer, as OnFill. Moves part of one book's position into another as Transfer fills at
    // the request's price; the firm's row, the exchange and every fill count stay as they were (see Spec.md "Position transfer"). The
    // ServerStrategy's book has no row: it is what the firm holds beyond its strategies, so a transfer from or to it is the other book's
    // one fill. A transfer the check refuses moves nothing and is dropped silently: the dialog checks the same, so only a race gets here.
    public void OnControlTransferPosition(in ControlTransferPosition controlTransferPosition)
    {
        // Step 1: the dialog's own check, against the rows as they are now
        if (!_serverContext.CanTransferPosition(in controlTransferPosition))
            return;

        // Step 2: one fill out of the from book, one into the to book, at one price and time; none for the ServerStrategy's
        Timestamp now = Clock.Now;
        Span<Fill> fills = stackalloc Fill[2];
        int _fillsCount = 0;
        if (!controlTransferPosition.FromOrderId.IsServerPosition)
            fills[_fillsCount++] = controlTransferPosition.NewTransferFill(controlTransferPosition.FromOrderId, -controlTransferPosition.Quantity, now);
        if (!controlTransferPosition.ToOrderId.IsServerPosition)
            fills[_fillsCount++] = controlTransferPosition.NewTransferFill(controlTransferPosition.ToOrderId, controlTransferPosition.Quantity, now);
        fills = fills[.._fillsCount];

        // Step 3: the rows, all locked at once so no reader sees one book moved and the other not, released in reverse, as OnFill does
        Instrument instrument = _serverContext.GetInstrument(_serverContext.GetInstrumentId(controlTransferPosition.FromOrderId));
        foreach (ref readonly Fill fill in fills)
            _serverContext.GetPositionHeader(fill.OrderHeader.OrderId).AcquireLock();
        foreach (ref readonly Fill fill in fills)
            _serverContext.GetPositionHeader(fill.OrderHeader.OrderId).GetRef().OnFill(in fill, instrument);
        for (int fillIndex = fills.Length - 1; fillIndex >= 0; fillIndex--)
            _serverContext.GetPositionHeader(fills[fillIndex].OrderHeader.OrderId).ReleaseLock();

        // Step 4: each on record once the rows are consistent, as OnFill writes a fill: the fill and its book's row on the book's channel,
        // the fill in the audit. Never the firm's row: the firm traded nothing
        foreach (ref readonly Fill fill in fills)
        {
            WriteToRecord(fill.OrderHeader.OrderId, in fill);
            WriteToRecord(fill.OrderHeader.OrderId, in _serverContext.GetPositionHeader(fill.OrderHeader.OrderId).GetRef());
            WriteToAudit(instrument.Header.State.CoreGroupId, in fill);
        }
    }

    // CoreGroup thread only: the position order target rows' sole writer. Numbers and stamps a client's target and writes it to its
    // position's row: one row per position, so a new one replaces the working one, and Done cancels it. Cold: a user's click.
    public void OnPositionOrderTarget(in PositionOrderTarget positionOrderTarget)
    {
        // Step 1: a target the algo could not work, or one for a server position, which has no algo, is dropped; the widget checks the same (see Spec.md "Position orders")
        OrderId orderId = positionOrderTarget.OrderHeader.OrderId;
        if (!positionOrderTarget.IsValid() || orderId.IsServerPosition)
            return;

        // Step 2: numbered past the row's revision and stamped as a position row is: the creep counts from here
        ref SharedArrayEntry<PositionOrderTarget> positionOrderTargetEntry = ref _serverContext.GetPositionOrderTarget(orderId.PositionId);
        Timestamp now = Clock.Now;
        PositionOrderTarget acceptedPositionOrderTarget = positionOrderTarget;
        acceptedPositionOrderTarget.OrderHeader.Seq = positionOrderTargetEntry.GetReadonlyRef().OrderHeader.Seq + 1;
        acceptedPositionOrderTarget.OrderHeader.ExchangeTimestamp = now;
        acceptedPositionOrderTarget.OrderHeader.NicTimestamp = now;

        // Step 3: the row, then on record as a switch's row is
        positionOrderTargetEntry.AcquireLock();
        positionOrderTargetEntry.GetRef() = acceptedPositionOrderTarget;
        positionOrderTargetEntry.ReleaseLock();
        WriteToRecord(orderId, in acceptedPositionOrderTarget);
    }

    // Cancels the working algo orders a user's stop or reduce-only governs: the master switch every strategy's on the instrument, a strategy
    // position's switch that position's. Algo orders only: a manual order (a GUI's, the ServerStrategy's) is never touched. CoreGroup thread only.
    private void CancelAlgoOrders(OrderId orderId)
    {
        int governedStrategyId = orderId.IsServerPosition ? -1 : _serverContext.GetStrategyId(orderId);
        foreach ((OrderState orderState, OrderTarget orderTarget) in _serverContext.EnumerateOrders(_serverContext.GetInstrumentId(orderId), governedStrategyId, isManualIncluded: false))
        {
            // Orders the server has and still works (an unread Create is refused AlgoIsStopped when it arrives): a cancel numbered past
            // the algo's own seqs, as a GUI's cancel of an algo order is (see Spec.md "Manual orders")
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

    // Closes out a gone client's orders: its block of 64 manual order rows (a GUI's) and the block of each position it holds (an
    // algo's). Returns true once nothing waits on the exchange (see Spec.md "Client restart").
    public bool TryCloseOutOrders(int clientId)
    {
        // Step 1: its manual orders
        bool isClientDrained = IsClientDrained(clientId);
        OrderId manualOrderId = new() { ClientId = clientId, IsManual = true };
        bool _isClosedOut = TryCloseOutOrders(manualOrderId, OrderIdAllocator.MaxOrdersPerPosition, isClientDrained);

        // Step 2: its algo's, position by position
        int strategyPositionsCount = _serverContext.ServerHeader.GetReadonlyRef().StrategyPositionsCount;
        for (int strategyPositionId = 0; strategyPositionId < strategyPositionsCount; strategyPositionId++)
        {
            ref readonly PositionHeader positionHeader = ref _serverContext.GetStrategyPositionHeader(strategyPositionId).GetReadonlyRef();
            if (positionHeader.IsAllocated && positionHeader.StrategyId == clientId)
                _isClosedOut &= TryCloseOutOrders(new OrderId() { PositionId = strategyPositionId }, positionHeader.OrderRowCount, isClientDrained);
        }
        return _isClosedOut;
    }

    // One block of order rows, blockOrderId naming it: cancels what is working, marks a Create the server never read Done, repairs a
    // row left mid-write. Returns true once nothing in it waits on the exchange.
    private bool TryCloseOutOrders(OrderId blockOrderId, int orderRowCount, bool isClientDrained)
    {
        bool _isClosedOut = true;
        for (int localArrayIndex = 0; localArrayIndex < orderRowCount; localArrayIndex++)
        {
            // Step 1: working? The server's row decides once it is about this order, before that the client's row
            OrderId rowOrderId = blockOrderId with { LocalArrayIndex = localArrayIndex };
            ref SharedArrayEntry<OrderTarget> orderTargetEntry = ref _serverContext.GetOrderTarget(rowOrderId);
            if (orderTargetEntry.IsEmpty())
                continue;
            OrderTarget orderTarget = orderTargetEntry.GetReadonlyRef();
            // Why: TryRead waits out a write in progress: the CoreGroup thread may be writing this state right now, and a torn read can skip a live order
            _serverContext.GetOrderState(rowOrderId).TryRead(out OrderState orderState);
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
                Inject(orderTarget.OrderHeader.OrderId, in orderTarget);
        }
        return _isClosedOut;
    }

    // Ready once the client's previous process left nothing working; until then its orders are cancelled again (the cancel
    // on close can fail, e.g. while iLink is down). Asked only for a name no live process holds, so its algos start over here,
    // stopped in realtime, before the new process maps a row (see Spec.md "Client restart").
    private bool IsClientReady(int clientId)
    {
        if (!TryCloseOutOrders(clientId))
            return false;
        ResetStrategyPositions(clientId);
        return true;
    }

    // A strategy about to be admitted again starts as a new one does: on every position it holds, its algo's switch, behaviours and
    // position order start over; its quantity, price and profit stay. The position's rows are its CoreGroup thread's, so that thread is
    // asked, by the messages a user's clicks send; it reads them before the new process's first order (see Spec.md "A position has one writer"). Listen thread.
    private void ResetStrategyPositions(int strategyId)
    {
        int strategyPositionsCount = _serverContext.ServerHeader.GetReadonlyRef().StrategyPositionsCount;
        for (int strategyPositionId = 0; strategyPositionId < strategyPositionsCount; strategyPositionId++)
        {
            // Step 1: the strategy's own
            ref readonly PositionHeader positionHeader = ref _serverContext.GetStrategyPositionHeader(strategyPositionId).GetReadonlyRef();
            if (!positionHeader.IsAllocated || positionHeader.StrategyId != strategyId)
                continue;
            OrderId orderId = new() { PositionId = strategyPositionId };

            // Step 2: its switch and its position order, if they are on; a spread has no switch: its legs' turn it
            bool isSpread = _serverContext.GetInstrument(positionHeader.InstrumentId).IsLegged;
            if (!isSpread && positionHeader.AlgoStatus != ServerContext.AdmittedAlgoStatus)
                Inject(orderId, new ControlAlgoStatus() { OrderId = orderId, AlgoStatus = ServerContext.AdmittedAlgoStatus });
            if (_serverContext.GetPositionOrderTarget(strategyPositionId).GetReadonlyRef().PositionOrderTargetStatus == OrderStateStatus.Active)
                Inject(orderId, new PositionOrderTarget() { OrderHeader = new() { OrderId = orderId }, PositionOrderTargetStatus = OrderStateStatus.Done });

            // Step 3: the two rows its algo writes. Why here: their writer is gone, and it may have died mid-write
            _serverContext.GetPositionOrderState(strategyPositionId).RecoveryWrite(new PositionOrderState());
            _serverContext.GetAlgoState(strategyPositionId).RecoveryWrite(new AlgoState());
        }
    }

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

    /// Publishes one instrument. The caller sorts: a spread's legs before the spread, and a product's spreads nearest first, by their
    /// first leg's last trade, then their last leg's. The library never sorts them: it throws on one out of order (see Spec.md "The order of spreads").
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

    // The entry point for every refused target, the server's own (OnOrderTarget) and the exchange's or its adapter's, which the server had
    // accepted and reserved lots for (see Spec.md).
    public OrderRejected OnOrderRejected(ref OrderRejected orderRejected, string message, bool isReserved = true)
    {
        // Why per reason: a refusal made only of races (a done order's OrderNotFound, an in-flight NotInSession) is discarded (see Spec.md)
        ref OrderState orderState = ref _serverContext.GetOrderState(orderRejected.OrderHeader.OrderId).GetRef();
        if (orderState.OrderStateStatus == OrderStateStatus.Done)
            orderRejected.OrderRejectedReasons.Replace((int)OrderRejectedReason.OrderNotFound, (int)OrderRejectedReason.StateIsDone);
        OrderRejectedReason notInSessionReason = RiskLayer.GetNotInSessionReason(in _serverContext.GetInstrument(_serverContext.GetInstrumentId(orderRejected.OrderHeader.OrderId)).Header);
        orderRejected.OrderRejectedReasons.Replace((int)OrderRejectedReason.NotInSession, (int)notInSessionReason);

        if (orderState.OrderHeader.OrderId == orderRejected.OrderHeader.OrderId)
        {
            // A refused Create ends its order: the Done (which releases its risk) is published before the reject that explains it (see Spec.md).
            if (orderRejected.OrderTargetAction == OrderTargetAction.Create)
            {
                orderState.NewRejected(in orderRejected, out OrderState rejectedState);
                OnOrderState(ref rejectedState);
            }
            _riskLayer.OnOrderRejected(in orderRejected, isReserved);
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
            OnControlAlgoStatus(orderRejected.OrderHeader.OrderId, AlgoStatus.Stopped);
        OrderRejected?.Invoke(orderRejected, message);
    }

    // comes from client so parameter is consistent with framework
    public void OnOrderTarget(in OrderTarget orderTarget)
    {
        ref SharedArrayEntry<OrderState> orderStateEntry = ref _serverContext.GetOrderState(orderTarget.OrderHeader.OrderId);
        ref OrderState orderState = ref orderStateEntry.GetRef();

        bool isValid = _riskLayer.ValidateOrder(in orderTarget, out Bitset64 orderRejectedReasons);

        bool isCreate = orderTarget.OrderTargetAction == OrderTargetAction.Create;
        // Why: a create refused over its row (another order is live there, or it is another position's) must write nothing in it (see Spec.md "Order rows")
        bool isRowFree = orderState.OrderStateStatus != OrderStateStatus.Active && !orderRejectedReasons.Overlaps(Execution.OrderRejected.OrderRowNotOwned);
        if (isCreate && isRowFree)
        {
            ref readonly MarketByPrice64 mbp64 = ref _serverContext.GetMarketByPrice64(_serverContext.GetInstrumentId(orderTarget.OrderHeader.OrderId)).GetReadonlyRef();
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
            if (isCreate && !isRowFree)
                Reject(in orderRejected, "Rejected by Server Risk Layer");   // Why: OnOrderRejected answers for the order in the row, and this one has none
            else
                OnOrderRejected(ref orderRejected, "Rejected by Server Risk Layer", isReserved: false);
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

        OpenMarketDataRing(instrumentId, in instrumentHeader.Definition);

        WriteToAudit(SocketChannel.Admin, in allocateInstrument);

        return instrumentId;
    }

    public void OnAllocateInstrument(int clientId, ref AllocateInstrument allocateInstrument)
    {
        ref ServerHeader serverHeader = ref _serverContext.ServerHeader.GetRef();
        if (clientId >= serverHeader.ClientIds.Length)
            throw new ArgumentOutOfRangeException(nameof(clientId), "Server.OnInstrumentAllocated: clientId out of range");
        OnAllocateInstrument(clientId, ref allocateInstrument, writeAdminReply: true);
    }

    private void OnAllocateInstrument(int clientId, ref AllocateInstrument allocateInstrument, bool writeAdminReply)
    {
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

        int instrumentId = OnAllocateInstrument(ref allocateInstrument);

        _serverContext.AllocateInstrument(clientId, instrumentId);

        // After the work, not before: on entry InstrumentId is still -1 and Symbol is empty.
        Console.WriteLine($"{ServerName}::OnAllocateInstrument()\n{allocateInstrument}");

        AllocateInstrument?.Invoke(allocateInstrument);

        // Why last: a step that throws after the reply would make ReadAdmin send a refusal as well, a second reply the client never reads
        if (writeAdminReply)
            WriteToAdmin(clientId, in allocateInstrument);
    }

    // A client asks to send on a position: an algo on its own strategy's, a GUI on its principal's or, from a server workspace, on any
    // strategy's whose orders it cancels. Only the strategy itself, or a server workspace for the server's own, makes one that is not
    // there yet: a GUI must not fix a strategy's number of order rows for it. A spread's legs' are made with it, and only the position
    // asked for echoes an admin reply. Admin thread.
    public void OnAllocatePosition(int clientId, ref AllocatePosition allocatePosition)
    {
        // Step 1: may it be made for this client
        int instrumentId = allocatePosition.InstrumentId;
        int strategyId = allocatePosition.StrategyId;
        _serverContext.ThrowIfInstrumentIdOutOfRange(instrumentId);
        bool isMaker = strategyId == clientId || strategyId == OrderIdAllocator.ServerStrategyId;
        if (!isMaker && !_serverContext.TryGetStrategyPositionId(strategyId, instrumentId, out _))
            throw new InvalidOperationException($"Server.OnAllocatePosition: strategy {strategyId} holds no position in {_serverContext.GetInstrument(instrumentId).Symbol}, must hold one before client {clientId} can send on it; the strategy itself asks for it first");

        // Step 2: the position, and its ids and names for the reply. Why no order rows for a GUI's ask: only the strategy's own says how many it wants
        if (strategyId != clientId)
            allocatePosition.OrderRowCount = 0;
        AllocatePositionRows(ref allocatePosition);
        allocatePosition.ClientId = clientId;

        // Step 3: ReadExecution reads this client on the instrument's CoreGroup from here on
        _clientIdsByCoreGroupId[_serverContext.GetInstrument(instrumentId).Header.State.CoreGroupId].AtomicSet(clientId);
        WriteToAdmin(clientId, in allocatePosition);
        Console.WriteLine($"{ServerName}::OnAllocatePosition()\n{allocatePosition}");
    }

    // Refuses a position no CoreGroup thread would own: one in a CoreGroup without a thread, or a spread in another than its legs. While the
    // server starts it ends the start; a client's ask is refused (the user's: fail loudly; see Spec.md "A position has one writer").
    private void ThrowIfNotServed(Instrument instrument)
    {
        int coreGroupId = instrument.Header.State.CoreGroupId;
        if (_injectionSockets[coreGroupId] == null)
            throw new InvalidOperationException($"Server.ThrowIfNotServed: {instrument.Symbol} has a position but is in CoreGroup {coreGroupId}, must be in one with a thread; configure its segment and market-data channel on {ServerName}, the server does not start without them");
        foreach (InstrumentLeg leg in instrument.Legs)
        {
            Instrument legInstrument = _serverContext.GetInstrument(leg.InstrumentId);
            if (legInstrument.Header.State.CoreGroupId != coreGroupId)
                throw new InvalidOperationException($"Server.ThrowIfNotServed: {instrument.Symbol} is in CoreGroup {coreGroupId}, its leg {legInstrument.Symbol} in {legInstrument.Header.State.CoreGroupId}, must be in one; configure the leg's segment and market-data channel with the spread's");
        }
    }

    // Makes a position that is not there yet, a spread's legs' and then the server's own in the instrument before it, each with the
    // ids the message names (the week's file's) or the next ones; then fills the message in with what the position is. Each one made,
    // and one given its order rows later, is posted to the audit, which names the position's fills there, and to the AllocatePosition event.
    private void AllocatePositionRows(ref AllocatePosition allocatePosition)
    {
        ThrowIfNotServed(_serverContext.GetInstrument(allocatePosition.InstrumentId));

        // Step 1: a spread's legs', with as many order rows as the spread; one that is there keeps what it has
        ref InstrumentHeader instrumentHeader = ref _serverContext.GetInstrumentHeaderByInstrumentId(allocatePosition.InstrumentId).GetRef();
        AllocatePosition unnumberedAllocatePosition = allocatePosition with { StrategyPositionId = -1, ServerPositionId = -1, OrderRowStart = -1 };
        if (instrumentHeader.Definition.InstrumentType == InstrumentType.Spread)
        {
            foreach (ref readonly LegHeader legHeader in instrumentHeader.AsLegged().Legs)
            {
                AllocatePosition legAllocatePosition = unnumberedAllocatePosition;
                legAllocatePosition.InstrumentHeaderId = legHeader.InstrumentHeaderId;
                legAllocatePosition.InstrumentId = _serverContext.GetInstrumentHeader(legHeader.InstrumentHeaderId).GetReadonlyRef().State.InstrumentId;
                AllocatePositionRows(ref legAllocatePosition);
            }
        }

        // Step 2: the server's own position first: every fill of a strategy's moves it too
        bool isServerPosition = allocatePosition.StrategyId == OrderIdAllocator.ServerStrategyId;
        if (!isServerPosition)
        {
            AllocatePosition serverAllocatePosition = unnumberedAllocatePosition with { StrategyId = OrderIdAllocator.ServerStrategyId, ServerPositionId = allocatePosition.ServerPositionId };
            AllocatePositionRows(ref serverAllocatePosition);
        }

        // Step 3: the position itself
        ServerHeader serverHeaderBefore = _serverContext.ServerHeader.GetReadonlyRef();
        int _newOrderRowStart = -1;   // of a block just handed to a position that was there: not in its row yet
        ref readonly PositionHeader positionHeader = ref isServerPosition
            ? ref _serverContext.GetServerPositionHeader(_serverContext.AllocateServerPosition(allocatePosition.InstrumentId, allocatePosition.ServerPositionId)).GetReadonlyRef()
            : ref _serverContext.GetStrategyPositionHeader(_serverContext.AllocateStrategyPosition(in allocatePosition, out _newOrderRowStart)).GetReadonlyRef();

        // Step 4: what it is; what its row still lacks goes to its CoreGroup's thread, the row's writer once the position is out (see Spec.md "A position has one writer")
        bool hasNewOrderRows = _newOrderRowStart >= 0;
        allocatePosition.StrategyPositionId = positionHeader.StrategyPositionId;
        allocatePosition.ServerPositionId = positionHeader.ServerPositionId;
        allocatePosition.OrderRowStart = hasNewOrderRows ? _newOrderRowStart : positionHeader.OrderRowStart;
        allocatePosition.OrderRowCount = hasNewOrderRows ? allocatePosition.OrderRowCount : positionHeader.OrderRowCount;
        if (hasNewOrderRows || _serverContext.IsAlgoStatusStale(in positionHeader))
            Inject(allocatePosition.NewOrderId(), new ControlPositionRows() { OrderId = allocatePosition.NewOrderId(), OrderRowStart = _newOrderRowStart, OrderRowCount = hasNewOrderRows ? allocatePosition.OrderRowCount : 0 });
        allocatePosition.InstrumentHeaderId = instrumentHeader.State.InstrumentHeaderId;
        allocatePosition.ExchangeInstrumentId = instrumentHeader.Definition.ExchangeInstrumentId;
        allocatePosition.Symbol = instrumentHeader.Symbology.Symbol;
        allocatePosition.StrategyName = new String256(Path.GetFileName(_serverContext.GetClientName(allocatePosition.StrategyId)));

        // Step 5: on record when it was made, and again when a loaded one got its order rows
        ref readonly ServerHeader serverHeader = ref _serverContext.ServerHeader.GetReadonlyRef();
        bool isMade = serverHeader.ServerPositionsCount > serverHeaderBefore.ServerPositionsCount || serverHeader.StrategyPositionsCount > serverHeaderBefore.StrategyPositionsCount;
        if (!isMade && serverHeader.AlgoOrderRowsCount == serverHeaderBefore.AlgoOrderRowsCount)
            return;
        WriteToAudit(SocketChannel.Admin, in allocatePosition);
        AllocatePosition?.Invoke(allocatePosition);
    }

    // One fill event: the order's resulting state plus its fills. fills[0] is the order's own instrument (for a spread its
    // position, units and price, accounting only), then a spread's legs, one each (the order's id with the leg's position in it: the
    // spread's row names them); an outright's span is fills[0] alone (see Spec.md "Fill span"). Each fill moves its position's row and
    // the server's in the instrument; the RISK release stays on the ORDER's position in order units — that is where ValidateOrder
    // reserved — sized by the state-merge delta, so a state that fails to apply releases nothing. Requires an order's legs to share
    // the order's CoreGroup owner thread. A leg fill never names a leg's order rows: its slot is the spread order's.
    public void OnFill(ref OrderState orderState, Span<Fill> fills)
    {
        OrderId orderId = orderState.OrderHeader.OrderId;
        ref SharedArrayEntry<OrderState> orderStateEntry = ref _serverContext.GetOrderState(orderId);
        ref OrderState existingOrderState = ref orderStateEntry.GetRef();

        if (existingOrderState.OrderHeader.OrderId != orderId)
        {
            OnMissedFill(fills);
            return;
        }

        // A resent fill (iLink PossRetransFlag) repeats a cumulative filled quantity the row already holds: drop it whole (see Spec.md).
        if (Math.Abs(orderState.QuantityFilled) <= Math.Abs(existingOrderState.QuantityFilled))
            return;

        // Why no time stamp here: the receiver gave the state and its fills one NIC stamp, which keeps ring order (state, fill, position) in the audit
        bool isLate = existingOrderState.OrderStateStatus == OrderStateStatus.Done;   // Why before the state is written: an order's normal last fill ends it below
        foreach (ref Fill fill in fills)
        {
            if (!fill.OrderHeader.OrderId.IsSameOrder(orderId))
                ThrowFillRefused(in fill, orderId);
            fill.IsLate = isLate;
        }

        // Fill is atomic - no torn orderstate/position reads by clients. Acquire in fills order,
        // server row before strategy row per instrument: single-writer makes this a mirror convention,
        // not deadlock avoidance. WriteOrderState, not OnOrderState: row write + ledger only — the
        // forwards and callbacks run after release below.
        bool isStrategyPosition = !orderId.IsServerPosition;   // a server workspace's order books to the server's row alone
        foreach (ref readonly Fill fill in fills)
        {
            ref SharedArrayEntry<PositionHeader> positionEntry = ref _serverContext.GetPositionHeader(fill.OrderHeader.OrderId);
            _serverContext.GetServerPositionHeader(positionEntry.GetReadonlyRef().ServerPositionId).AcquireLock();
            if (isStrategyPosition)
                positionEntry.AcquireLock();
        }

        if (isLate)
        {
            // Why only this: the order stays ended as it did; the larger quantity makes the same fill sent again a repeat, dropped above
            orderStateEntry.AcquireLock();
            existingOrderState.QuantityFilled = orderState.QuantityFilled;
            orderStateEntry.ReleaseLock();
        }
        else
            WriteOrderState(ref orderState);

        // A leg fill IS an outright fill: its position, quantity (spread qty × weight) and sign are
        // the leg's, so RiskLayer.OnFill releases the leg's own reservation directly — same as an
        // outright. Raw fill quantity, not a state delta: per-fill releases + the Done remainder
        // telescope to exactly the reserved worst, per leg.
        foreach (ref readonly Fill fill in fills)
        {
            ref PositionHeader positionHeader = ref _serverContext.GetPositionHeader(fill.OrderHeader.OrderId).GetRef();
            Instrument instrument = _serverContext.GetInstrument(positionHeader.InstrumentId);
            _serverContext.GetServerPositionHeader(positionHeader.ServerPositionId).GetRef().OnFill(in fill, instrument);
            if (isStrategyPosition)
                positionHeader.OnFill(in fill, instrument);
            _riskLayer.OnFill(in fill);
        }

        for (int fillIndex = fills.Length - 1; fillIndex >= 0; fillIndex--)
        {
            ref SharedArrayEntry<PositionHeader> positionEntry = ref _serverContext.GetPositionHeader(fills[fillIndex].OrderHeader.OrderId);
            if (isStrategyPosition)
                positionEntry.ReleaseLock();
            _serverContext.GetServerPositionHeader(positionEntry.GetReadonlyRef().ServerPositionId).ReleaseLock();
        }

        // Why nothing for the ServerStrategy: it is no client; its fills are the audit's, below
        ref readonly PositionHeader orderPositionHeader = ref _serverContext.GetPositionHeader(orderId).GetReadonlyRef();
        int coreGroupId = _serverContext.GetInstrument(orderPositionHeader.InstrumentId).Header.State.CoreGroupId;
        WriteToExecution(orderId.ClientId, coreGroupId, in existingOrderState);
        if (isStrategyPosition)
        {
            foreach (ref readonly Fill fill in fills)
            {
                WriteToExecution(orderPositionHeader.StrategyId, coreGroupId, in fill);
                WriteToExecution(orderPositionHeader.StrategyId, coreGroupId, in _serverContext.GetPositionHeader(fill.OrderHeader.OrderId).GetRef());
            }
        }

        foreach (ref readonly Fill fill in fills)
        {
            WriteToAudit(coreGroupId, in fill);
            WriteToAudit(coreGroupId, in _serverContext.GetServerPositionHeader(_serverContext.GetPositionHeader(fill.OrderHeader.OrderId).GetReadonlyRef().ServerPositionId).GetRef());
        }

        OrderState?.Invoke(in existingOrderState);
        foreach (ref readonly Fill fill in fills)
            Fill?.Invoke(in fill);
        if (isLate)
            OnLateFill(in fills[0], existingOrderState.OrderStateReason);
    }

    // A fill of an order that had ended: booked right, but no exchange that keeps its order can send one, so the algo stops on its position, a
    // spread's on its legs, until the operator has looked (see Spec.md "A fill after its order ended"). CoreGroup thread; may allocate.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void OnLateFill(in Fill fill, OrderStateReason orderStateReason)
    {
        OnControlAlgoStatus(fill.OrderHeader.OrderId, AlgoStatus.Stopped, shouldCancelAlgoOrders: true);
        string message = $"Server.OnLateFill: {_serverContext.GetInstrument(_serverContext.GetInstrumentId(fill.OrderHeader.OrderId)).Symbol} fill {fill.FillId} of {fill.Quantity} at {fill.Price}, order {fill.OrderHeader.OrderId.ClientOrderId}, traded {fill.OrderHeader.ExchangeTimestamp}, came after its order had ended ({orderStateReason}); it is booked and the algo is stopped on its position: find out why before resuming";
        Console.WriteLine(message);
        Alert?.Invoke(message);
    }

    // A fill for an order this server does not know. An order made before it started is one whose fill the last server missed and the
    // exchange sends again: it is booked to the positions its ids name, in each book whose files lack it, with no order state and no
    // release, as nothing is reserved for it (IsLate). Any other order throws, as does a position not restored. CoreGroup thread; recovery, so it may allocate.
    private void OnMissedFill(Span<Fill> fills)
    {
        // Step 1: an order from before this server started, on positions it restored
        OrderId orderId = fills[0].OrderHeader.OrderId;
        foreach (ref readonly Fill fill in fills)
        {
            OrderId fillOrderId = fill.OrderHeader.OrderId;
            // Why first: its id names another position now, which must not be stopped
            if (_serverContext.IsPositionAllocated(fillOrderId) && fill.OrderHeader.ExchangeTimestamp < _weekBegin)
                throw new ArgumentOutOfRangeException(nameof(fills), $"Server.OnFill: fill {fill.FillId} of {fill.Quantity} at {fill.Price}, order {fillOrderId.ClientOrderId}, traded {fill.OrderHeader.ExchangeTimestamp}, must be of this week (from {_weekBegin}): an earlier week's ids name other positions (this one is {_serverContext.GetInstrument(_serverContext.GetInstrumentId(fillOrderId)).Symbol} now); the fill is not booked, correct the position by hand");
            if (!fillOrderId.IsSameOrder(orderId) || fillOrderId.Generation >= _firstGeneration || !_serverContext.IsPositionAllocated(fillOrderId))
                ThrowFillRefused(in fill, orderId);
        }

        // Step 2: each fill in each book that lacks it, then on record as OnFill's are
        foreach (ref Fill fill in fills)
        {
            fill.IsLate = true;
            OrderId fillOrderId = fill.OrderHeader.OrderId;
            ref SharedArrayEntry<PositionHeader> positionEntry = ref _serverContext.GetPositionHeader(fillOrderId);
            ref readonly PositionHeader positionHeader = ref positionEntry.GetReadonlyRef();
            Instrument instrument = _serverContext.GetInstrument(positionHeader.InstrumentId);
            int coreGroupId = instrument.Header.State.CoreGroupId;
            BookedFill bookedFill = new(fillOrderId.ClientOrderId, fill.FillId);

            bool isMissedByStrategy = !fillOrderId.IsServerPosition && TryAddBookedFill(_bookedStrategyFills, bookedFill);
            if (isMissedByStrategy)
            {
                BookFill(ref positionEntry, in fill, instrument);
                WriteToExecution(positionHeader.StrategyId, coreGroupId, in fill);
                WriteToExecution(positionHeader.StrategyId, coreGroupId, in positionHeader);
            }

            bool isMissedByServer = TryAddBookedFill(_bookedServerFills, bookedFill);
            if (isMissedByServer)
            {
                ref SharedArrayEntry<PositionHeader> serverPositionEntry = ref _serverContext.GetServerPositionHeader(positionHeader.ServerPositionId);
                BookFill(ref serverPositionEntry, in fill, instrument);
                _riskLayer.OnFill(in fill);
                WriteToAudit(coreGroupId, in fill);
                WriteToAudit(coreGroupId, in serverPositionEntry.GetReadonlyRef());
                Fill?.Invoke(in fill);
            }
            Console.WriteLine($"Server.OnMissedFill: {instrument.Symbol} fill {fill.FillId} of {fill.Quantity} at {fill.Price}, order {fillOrderId.ClientOrderId}: booked to the strategy {isMissedByStrategy}, to the server {isMissedByServer}");
        }
    }

    // Adds the fill to a book's; false when the book has it.
    private bool TryAddBookedFill(HashSet<BookedFill> bookedFills, BookedFill bookedFill)
    {
        using RAIISpinLock spinLock = new(ref _bookedFillsLock);
        return bookedFills.Add(bookedFill);
    }

    private static void BookFill(ref SharedArrayEntry<PositionHeader> positionEntry, in Fill fill, Instrument instrument)
    {
        positionEntry.AcquireLock();
        positionEntry.GetRef().OnFill(in fill, instrument);
        positionEntry.ReleaseLock();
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

    // Gives the instrument its product group's broadcast ring, opened by the group's first instrument. Why Recover only then: the
    // group's market-data thread may be writing to an open one. Why the map entry last: that thread writes as soon as it sees one.
    private void OpenMarketDataRing(int instrumentId, in InstrumentDefinition instrumentDefinition)
    {
        string name = SocketChannel.GetMarketDataRingName(ServerName, instrumentDefinition.ProductGroupRoot.ToString(), instrumentDefinition.MarketDataChannelId);
        if (!_marketDataRingsByName.TryGetValue(name, out WriteOnlySocket? marketDataRing))
        {
            marketDataRing = new WriteOnlySocket(name, SharedMemory.CreateOrOpen(name, SocketChannel.MarketDataRingLength));
            marketDataRing.Recover();
            _marketDataRingsByName.Add(name, marketDataRing);
        }
        Volatile.Write(ref _instrumentData[instrumentId], marketDataRing);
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
            Inject(tradingStatusUpdate.TickHeader.InstrumentId, new ControlSessionClosed() { InstrumentId = tradingStatusUpdate.TickHeader.InstrumentId, ExchangeTimestamp = tradingStatusUpdate.TickHeader.ExchangeTimestamp });
    }

    // The session's end: its product group's message-efficiency day and its fills count. CoreGroup thread only: the writer of both and of its audit channel.
    private void OnControlSessionClosed(in ControlSessionClosed controlSessionClosed)
    {
        EndMessageEfficiencyDay(in _serverContext.GetInstrument(controlSessionClosed.InstrumentId).Header.State, controlSessionClosed.ExchangeTimestamp);
        _riskLayer.OnSessionClosed(controlSessionClosed.InstrumentId);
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
    private void EndMessageEfficiencyDay(in InstrumentState instrumentState, Timestamp closedTimestamp)
    {
        ref MessageEfficiency messageEfficiency = ref _serverContext.GetMessageEfficiency(instrumentState.ProductGroupId).GetRef();
        MessageEfficiency endedMessageEfficiency = messageEfficiency;
        DateTime local = Session.CME.ConvertToLocal(closedTimestamp);
        // Why only on a change: every instrument of the group closes; the first ends the day, the rest find it already ended
        if (messageEfficiency.Reset(local) && Clock.Mode == ClockMode.Realtime)
            WriteToAudit(instrumentState.CoreGroupId, in endedMessageEfficiency);
    }

    // Posts every product group's message-efficiency row on the audit channel at shutdown; Logging appends each to its group's file,
    // read back when the group is next allocated. Call before the audit link closes: Logging drains it on close.
    private void PostMessageEfficiencies()
    {
        int productGroupCount = _serverContext.ServerHeader.GetReadonlyRef().ProductGroupsCapacity;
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
        WriteToExecution(orderHeader.OrderId.ClientId, _serverContext.GetCoreGroupId(orderHeader.OrderId), in value);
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

        foreach (WriteOnlySocket marketDataRing in _marketDataRingsByName.Values)
            marketDataRing.Dispose();

        // Why after the server socket: its listen thread, the injection sockets' writer, has stopped
        foreach (InProcessSocket? injectionSocket in _injectionSockets)
            injectionSocket?.Dispose();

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

            SocketHeader socketHeader = Json.Deserialize<SocketHeader>(line, clientsFilePath);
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

            AllocateInstrument allocateInstrument = Json.Deserialize<AllocateInstrument>(line, instrumentsFilePath);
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

    /// At startup, before LoadPositions, hands out every position id the week's file names, each with its order rows, as they were
    /// before the restart: a process that outlived the server still maps rows by them. A contract no longer listed is skipped and its ids stay unused
    /// for the week. The caller appends a line per AllocatePosition event (SavePosition) from after this call on, so a position is in
    /// the file once.
    public void LoadAllocatedPositions(Timestamp date)
    {
        _weekBegin = Timestamp.FromDateTime(OrderIdAllocator.GetWeekBegin(date.ToDateTime));   // Why not the clock's: a server may start on a Saturday for the week to come
        FileSystemPath positionsFilePath = _serverContext.GetPositionsFilePath(date);
        if (!File.Exists(positionsFilePath))
            return;

        foreach (string line in File.ReadLines(positionsFilePath))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            // Step 1: its instrument, by the exchange's id: a header id is this run's own
            AllocatePosition allocatePosition = Json.Deserialize<AllocatePosition>(line, positionsFilePath);
            int instrumentHeaderId = _serverContext.GetInstrumentHeaderIdByExchangeInstrumentId(allocatePosition.ExchangeInstrumentId);
            if (instrumentHeaderId < 0)
            {
                Console.WriteLine($"Server.LoadAllocatedPositions: {allocatePosition.Symbol} (exchange instrument id {allocatePosition.ExchangeInstrumentId}) is no longer listed; its position ids stay unused.");
                continue;
            }

            // Step 2: its strategy, by name: a client id is this run's own too
            bool isServerPosition = allocatePosition.StrategyId == OrderIdAllocator.ServerStrategyId;
            int strategyId = isServerPosition ? OrderIdAllocator.ServerStrategyId : AllocateDetachedClient(ClientContext.GetDirectoryPath(allocatePosition.StrategyName.ToString()));
            AllocateInstrument allocateInstrument = new AllocateInstrument() { InstrumentHeaderId = instrumentHeaderId, ClientId = strategyId };
            OnAllocateInstrument(strategyId, ref allocateInstrument, writeAdminReply: !isServerPosition);

            // Step 3: the position with the ids it had, and the admin line Logging's tap names it from
            allocatePosition.StrategyId = strategyId;
            allocatePosition.ClientId = strategyId;
            allocatePosition.InstrumentId = allocateInstrument.InstrumentId;
            AllocatePositionRows(ref allocatePosition);
            ReadInjectionSocket(_serverContext.GetInstrument(allocatePosition.InstrumentId).Header.State.CoreGroupId);   // Why here: a position's second line, with its order rows, injects them, and no CoreGroup thread runs yet

            // Step 4: the fills its files hold, so one the exchange sends again is not booked twice
            LoadBookedFills(_serverContext.DirectoryPath, allocatePosition.Symbol.ToString(), _bookedServerFills);
            if (!isServerPosition)
                LoadBookedFills(ClientContext.GetDirectoryPath(allocatePosition.StrategyName.ToString()), allocatePosition.Symbol.ToString(), _bookedStrategyFills);
            if (!isServerPosition)
                WriteToAdmin(strategyId, in allocatePosition);
        }
    }

    // Adds the fills this book's file of the symbol holds. A fill later than the book's last position line is left out: the crash came
    // between the two lines, so the restored position lacks it (see Spec.md "A fill the last server missed"). Startup.
    private static void LoadBookedFills(string directoryPath, string symbol, HashSet<BookedFill> bookedFills)
    {
        string fillsFilePath = ServerContext.GetFillsFilePath(directoryPath, symbol).ToString();
        string positionFilePath = ServerContext.GetPositionFilePath(directoryPath, symbol).ToString();
        string? positionLine = Tools.Tools.ReadLastLine(positionFilePath);
        if (!File.Exists(fillsFilePath) || positionLine == null)
            return;

        Timestamp positionTimestamp = Json.Deserialize<PositionHeader>(positionLine, positionFilePath).NicTimestamp;   // Why not the exchange time: a fill sent again keeps its first
        foreach (string line in File.ReadLines(fillsFilePath))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            Fill fill = Json.Deserialize<Fill>(line, fillsFilePath);
            if (fill.OrderHeader.NicTimestamp <= positionTimestamp)
                bookedFills.Add(new BookedFill(fill.OrderHeader.OrderId.ClientOrderId, fill.FillId));
            else
                Console.WriteLine($"Server.LoadBookedFills: {fillsFilePath} ends with fill {fill.FillId} of {fill.Quantity} at {fill.OrderHeader.NicTimestamp}, after the last position line at {positionTimestamp}: the restored position lacks it until the exchange sends it again");
        }
    }

    /// At startup, loads every position this server holds that is not flat, whether or not anyone asks for it: its own (the
    /// instrument and the server's rows) and each strategy's whose last position line this server wrote (the
    /// strategy's name is given a client id with no process behind it), so a workspace shows the positions and can trade them
    /// out (see Spec.md "A position the server holds is always loaded"). Call once the instrument headers are published and
    /// before Connect(). Throws, after loading the rest, if a file names an instrument that is not listed.
    public void LoadPositions()
    {
        List<string> _unlistedSymbols = new();

        // Step 1: the server's own positions (the instrument, then the server's rows)
        foreach (string positionFilePath in Directory.EnumerateFiles(ServerContext.GetPositionsDirectoryPath(_serverContext.DirectoryPath), "*.position"))
        {
            if (!TryGetLoadableInstrumentHeaderId(positionFilePath, isServerNameRequired: false, _unlistedSymbols, out int instrumentHeaderId))
                continue;
            AllocateInstrument allocateInstrument = new AllocateInstrument() { InstrumentHeaderId = instrumentHeaderId, ClientId = OrderIdAllocator.ServerStrategyId };
            OnAllocateInstrument(OrderIdAllocator.ServerStrategyId, ref allocateInstrument, writeAdminReply: false);
            AllocatePosition allocatePosition = new AllocatePosition() { StrategyId = OrderIdAllocator.ServerStrategyId, InstrumentId = allocateInstrument.InstrumentId };
            AllocatePositionRows(ref allocatePosition);
        }

        // Step 2: each strategy's positions that this server wrote. Why not strategy 0's old folder or a GUI's: strategy 0's book is the server's own, and a GUI books to its principal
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
                // Why with their admin replies, though no process reads them: Logging's tap names the client's fill and position files from them
                OnAllocateInstrument(clientId, ref allocateInstrument);
                // Why no order rows: how many is the strategy's to say, when it first asks
                AllocatePosition allocatePosition = new AllocatePosition() { StrategyId = clientId, InstrumentId = allocateInstrument.InstrumentId, OrderRowCount = 0 };
                OnAllocatePosition(clientId, ref allocatePosition);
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
        if (positionLine == null || Json.Deserialize<PositionHeader>(positionLine, positionFilePath).Quantity == 0)
            return false;
        if (isServerNameRequired && GetServerName(positionLine) != ServerName.ToString())
            return false;

        string symbol = Path.GetFileNameWithoutExtension(positionFilePath);
        instrumentHeaderId = _serverContext.GetInstrumentHeaderIdBySymbol(symbol);
        if (instrumentHeaderId < 0 && !unlistedSymbols.Contains(symbol))
            unlistedSymbols.Add(symbol);
        return instrumentHeaderId >= 0;
    }

    // The server that wrote a position line (Logging writes it at the front of each line of a client's position files), or "" when the line names none.
    private static string GetServerName(string positionLine)
    {
        using System.Text.Json.JsonDocument jsonDocument = System.Text.Json.JsonDocument.Parse(positionLine);
        return jsonDocument.RootElement.TryGetProperty("ServerName", out System.Text.Json.JsonElement serverName) ? serverName.GetString() ?? "" : "";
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

    public void SavePosition(in AllocatePosition allocatePosition, Timestamp date)
    {
        FileSystemPath positionsFilePath = _serverContext.GetPositionsFilePath(date);
        string line = Json.SerializeToLine(allocatePosition);
        File.AppendAllLines(positionsFilePath, new string[] { line });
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

    // Why no CoreGroup is polled for it yet: a new process asks for each position it trades, and each ask sets the instrument's (OnAllocatePosition)
    private void OnClientOpened(int clientId) => Console.WriteLine("OnClientOpened: clientId " + clientId);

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
