//BEGIN_FILE HFT/Provider/Context.cs
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using Data;
using Execution;
using Socket;
using Tools;

namespace Provider;

public static class ContextManager
{
    private static readonly object s_lock = new object();
    private static readonly Dictionary<string, ClientContext> s_clientContexts = new Dictionary<string, ClientContext>();
    private static readonly List<Context> s_retiredContexts = new();   // contexts a Renew replaced: still mapped, disposed with the rest

    public static FileSystemPath ServerName { get; private set; } = null!;
    public static ServerContext ServerContext { get; private set; } = null!;
    public static InstrumentFeed InstrumentFeed { get; private set; } = null!;   // the process's market data, shared by its algo clients

    public static bool IsInitialized { get; private set; }

    public static void Initialize(FileSystemPath serverName)
    {
        Console.WriteLine($"ContextManager::Initialize({serverName})");

        lock (s_lock)
        {
            if (!IsInitialized)
            {
                ServerName = serverName;
                ServerContext = new ServerContext(serverName, Access.Read);
                InstrumentFeed = new InstrumentFeed(ServerContext.ServerHeader.GetReadonlyRef().InstrumentIdsCapacity);
                IsInitialized = true;
            }
        }
    }

    public static ClientContext GetClientContext(FileSystemPath clientName)
    {
        lock (s_lock)
        {
            ClientContext? context;
            if (!s_clientContexts.TryGetValue(clientName, out context))
            {
                context = new ClientContext(clientName, ServerName, Access.Read);
                s_clientContexts[clientName] = context;
            }
            return context;
        }
    }

    // Fresh contexts for a remote desk rebuilt on a restarted server: everything a context learnt of the old run (its cached
    // instruments, positions, symbol strings, a client's id) starts over. The old ones stay mapped, views of the same copy, so a
    // thread still reading through one never touches freed memory; they are disposed at exit (see Spec.md "Remote workspaces").
    public static void Renew()
    {
        lock (s_lock)
        {
            s_retiredContexts.Add(ServerContext);
            s_retiredContexts.AddRange(s_clientContexts.Values);
            s_clientContexts.Clear();
            ServerContext = new ServerContext(ServerName, Access.Read);
        }
    }

    // Keeps a context its owner is done with mapped until exit, like those Renew replaces: something may still read through it.
    public static void Retire(Context context)
    {
        lock (s_lock)
            s_retiredContexts.Add(context);
    }

    public static void Dispose()
    {
        lock (s_lock)
        {
            if (IsInitialized)
            {
                foreach (ClientContext context in s_clientContexts.Values)
                {
                    context.Dispose();
                }
                s_clientContexts.Clear();
                ServerContext.Dispose();
                foreach (Context retiredContext in s_retiredContexts)
                    retiredContext.Dispose();
                s_retiredContexts.Clear();
                IsInitialized = false;
            }
        }
    }
}

public abstract class Context
{
    public FileSystemPath ServerName { get; }
    public FileSystemPath LoggingServerName { get; }
    // Strategy 0's directory: the ServerStrategy lives in the Strategies tree like any other strategy (see Spec.md).
    public FileSystemPath ServerStrategyName { get; }
    public FileSystemPath DirectoryPath { get; }

    /// The last part of DirectoryPath (the server's or client's leaf name), or the whole path when it has none.
    public string DirectoryName => Path.GetFileName(DirectoryPath.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) is { Length: > 0 } directoryName ? directoryName : DirectoryPath.Path;

    public Access ServerAccess { get; }
    public Access ClientAccess { get; }

    // Root of every server and strategy directory: S:\ (/mnt/S/ on Linux) unless a program sets it at startup, before any path is built.
    public static FileSystemPath DirectoriesRoot { get; set; } = @"S:\";

    public static FileSystemPath GetAlertsFilePath(FileSystemPath directoryPath, DateTime date)
    {
        string fileName = $"{date:yyyy-MM-dd}.alert";
        return Path.Combine(GetAlertsDirectoryPath(directoryPath), fileName);
    }

    public static FileSystemPath GetAlertsDirectoryPath(FileSystemPath directoryPath)
    {
        return Path.Combine(directoryPath, "Alerts");
    }

    public static FileSystemPath GetPositionFilePath(FileSystemPath directoryPath, string symbol)
    {
        return Path.Combine(GetPositionsDirectoryPath(directoryPath), $"{symbol}.position");
    }

    public static FileSystemPath GetPositionsDirectoryPath(FileSystemPath directoryPath)
    {
        return Path.Combine(directoryPath, "Positions");
    }

    public static FileSystemPath GetFillsFilePath(FileSystemPath directoryPath, string symbol)
    {
        return Path.Combine(directoryPath, "Fills", $"{symbol}.fill");
    }

    public static FileSystemPath GetMarkoutsFilePath(FileSystemPath directoryPath, string symbol, DateTime date)
    {
        string fileName = $"{date:yyyy-MM-dd}.markout";
        return Path.Combine(GetMarkoutsDirectoryPath(directoryPath), symbol, fileName);
    }

    public static FileSystemPath GetMarkoutsDirectoryPath(FileSystemPath directoryPath)
    {
        return Path.Combine(directoryPath, "Markouts");
    }

    public static FileSystemPath GetAuditFilePath(FileSystemPath directoryPath, DateTime date)
    {
        string fileName = $"{date:yyyy-MM-dd}.audit";
        return Path.Combine(GetAuditDirectoryPath(directoryPath), fileName);
    }

    public static FileSystemPath GetAuditDirectoryPath(FileSystemPath directoryPath)
    {
        return Path.Combine(directoryPath, "Audit");
    }

    public static FileSystemPath GetWorkspacesDirectoryPath(FileSystemPath directoryPath)
    {
        return Path.Combine(directoryPath, "Workspaces");
    }

    public static FileSystemPath GetWorkspaceFilePath(FileSystemPath directoryPath, string workspaceName)
    {
        return Path.Combine(GetWorkspacesDirectoryPath(directoryPath), workspaceName + ".workspace");
    }

    public static FileSystemPath GetRiskLimitsFilePath(FileSystemPath directoryPath, string symbol)
    {
        return Path.Combine(directoryPath, "RiskLimits", symbol + ".risklimit");
    }

    public static FileSystemPath GetMessageEfficiencyFilePath(FileSystemPath directoryPath, string productGroupRoot)
    {
        return Path.Combine(directoryPath, "MessageEfficiency", productGroupRoot + ".messageefficiency");
    }

    public static FileSystemPath GetRateLimitFilePath(FileSystemPath directoryPath, string coreGroupName)
    {
        return Path.Combine(directoryPath, "RateLimits", coreGroupName + ".ratelimit");
    }

    public static FileSystemPath GetCoreGroupFilePath(FileSystemPath directoryPath, string coreGroupName)
    {
        return Path.Combine(directoryPath, "CoreGroups", coreGroupName + ".coregroup");
    }

    // One file per destination, named for its channel: the server's "Alert" is the only one read today (see Spec.md).
    public static FileSystemPath GetTelegramFilePath(FileSystemPath directoryPath, string channelName)
    {
        return Path.Combine(directoryPath, "Telegram", channelName + ".telegramconfig");
    }

    public static FileSystemPath GetExchangeRateFilePath(FileSystemPath directoryPath, Currency currency)
    {
        return Path.Combine(directoryPath, "ExchangeRates", currency.ToString() + ".exchangerate");
    }

    // One file per product: every expiry of an exchange's root pays the same fees (a spread pays its legs').
    public static FileSystemPath GetFeesFilePath(FileSystemPath directoryPath, string exchange, string root)
    {
        return Path.Combine(directoryPath, "Fees", exchange + " " + root + ".fees");
    }

    public static FileSystemPath GetLoggingServerDirectoryPath(FileSystemPath directoryPath)
    {
        return Path.Combine(directoryPath, "LoggingServer");
    }

    public FileSystemPath FillsDirectoryPath { get; }
    public FileSystemPath PositionsDirectoryPath { get; }
    public FileSystemPath AlertsDirectoryPath { get; }
    public FileSystemPath RiskLimitsDirectoryPath { get; }
    public FileSystemPath MessageEfficiencyDirectoryPath { get; }
    public FileSystemPath RateLimitsDirectoryPath { get; }
    public FileSystemPath CoreGroupsDirectoryPath { get; }
    public FileSystemPath ExchangeRatesDirectoryPath { get; }
    public FileSystemPath FeesDirectoryPath { get; }
    public FileSystemPath TickRulesDirectoryPath { get; }
    public FileSystemPath AuditDirectoryPath { get; }
    public FileSystemPath SeriesDirectoryPath { get; }
    /// The file a series of this name and item type is written to, in the Series directory: "Profit ES Dec26.point".
    public FileSystemPath GetSeriesFilePath<T>(string seriesName) => Path.Combine(SeriesDirectoryPath, $"{seriesName}.{typeof(T).Name.ToLower()}");
    public FileSystemPath WorkspaceDirectoryPath { get; }


    // server
    protected readonly LetterBox<ServerHeader> _serverHeaderBox;
    protected readonly SharedArray<SocketHeader> _clientSocketHeaders;

    // instruments
    protected readonly SharedArray<InstrumentHeader> _instrumentHeaders;
    protected readonly SharedArray<int> _instrumentHeaderIdByInstrumentId;
    protected readonly SharedArray<int> _serverPositionIdByInstrumentId;   // -1 until the server holds a position in the instrument

    // subscriptions
    protected readonly SharedArray<Bitset64> _clientIdsByInstrumentId;   // per instrument: the clients that read it
    protected readonly SharedArray<MarketByPrice64> _marketsByPrice;

    // positions, limits and exposure, in two pools: the server's by ServerPositionId, the strategies' by StrategyPositionId (see Spec.md "Two pools of positions")
    protected readonly SharedArray<PositionHeader> _serverPositionHeaders;   // every strategy's fills summed; its AlgoStatus is the master switch
    protected readonly SharedArray<PositionHeader> _strategyPositionHeaders;
    protected readonly SharedArray<RiskLimit> _serverRiskLimits;             // the firm's limit, every order the server reads
    protected readonly SharedArray<RiskLimit> _strategyRiskLimits;           // the strategy's limit, its own algo orders
    protected readonly SharedArray<RiskLimitRequest> _serverRiskLimitRequests;   // the waiting request for new firm limits; the server's CoreGroup thread writes
    protected readonly SharedArray<WorkingRisk> _serverWorkingRisks;         // every order on the instrument, written by the server's RiskLayer
    protected readonly SharedArray<WorkingRisk> _strategyWorkingRisks;       // the strategy's own orders, written by its RiskLayer

    // orders: a manual order's row is in its client's block of 64, an algo order's in its position's block (see Spec.md "Order rows")
    protected readonly SharedArray<OrderState> _manualOrderStates;
    protected readonly SharedArray<OrderTarget> _manualOrderTargets;
    protected readonly SharedArray<OrderState> _algoOrderStates;
    protected readonly SharedArray<OrderTarget> _algoOrderTargets;

    // each strategy position's algo, by StrategyPositionId
    protected readonly SharedArray<PositionOrderTarget> _positionOrderTargets;   // the server's CoreGroup thread writes, the algo and widgets read
    protected readonly SharedArray<PositionOrderState> _positionOrderStates;     // the strategy's algo writes, the server resets each row at allocation
    protected readonly SharedArray<AlgoState> _algoStates;                       // the strategy's algo writes, the server resets each row at allocation

    // this context's own pool, the one its RiskLayer moves and checks: the server's on the server, the strategies' on a client
    internal readonly SharedArray<PositionHeader> _positionHeaders;
    internal readonly SharedArray<RiskLimit> _riskLimits;
    internal readonly SharedArray<WorkingRisk> _workingRisks;

    // execution
    protected readonly SharedArray<MessageEfficiency> _messageEfficiency;
    protected readonly SharedArray<RollingRateLimit> _rateLimits;
    protected readonly SharedArray<CoreGroup> _coreGroups;
    protected readonly SharedArray<Duration> _latencies;   // per CoreGroup's link; below 0: disconnected
    protected readonly SharedArray<double> _exchangeRates;   // per Currency; dollars for one of its units, server-written at startup
    protected readonly SharedArray<TickBands> _tickBands;     // per TickRuleType; a rule's bands, shared by every instrument on it, server-written at startup

    protected readonly Instrument[] _instruments;
    protected readonly Position[] _positions;


    protected Context(FileSystemPath serverName, FileSystemPath directoryPath, Access serverAccess, Access clientAccess)
    {
        Console.WriteLine($"{GetType().Name}({serverName}, {directoryPath}, {serverAccess}, {clientAccess})");

        ServerContext.ThrowIfInvalidServerName(serverName);

        ServerName = serverName;
        LoggingServerName = GetLoggingServerDirectoryPath(ServerName);
        ServerStrategyName = ClientContext.GetDirectoryPath(ServerName);
        DirectoryPath = directoryPath;
        ServerAccess = serverAccess;
        ClientAccess = clientAccess;

        FillsDirectoryPath = Path.Combine(DirectoryPath, "Fills");
        Directory.CreateDirectory(FillsDirectoryPath);
        PositionsDirectoryPath = Path.Combine(DirectoryPath, "Positions");
        Directory.CreateDirectory(PositionsDirectoryPath);
        RiskLimitsDirectoryPath = Path.Combine(DirectoryPath, "RiskLimits");
        Directory.CreateDirectory(RiskLimitsDirectoryPath);
        MessageEfficiencyDirectoryPath = Path.Combine(DirectoryPath, "MessageEfficiency");
        Directory.CreateDirectory(MessageEfficiencyDirectoryPath);
        RateLimitsDirectoryPath = Path.Combine(DirectoryPath, "RateLimits");
        Directory.CreateDirectory(RateLimitsDirectoryPath);
        CoreGroupsDirectoryPath = Path.Combine(DirectoryPath, "CoreGroups");
        Directory.CreateDirectory(CoreGroupsDirectoryPath);
        ExchangeRatesDirectoryPath = Path.Combine(DirectoryPath, "ExchangeRates");
        Directory.CreateDirectory(ExchangeRatesDirectoryPath);
        FeesDirectoryPath = Path.Combine(DirectoryPath, "Fees");
        Directory.CreateDirectory(FeesDirectoryPath);
        TickRulesDirectoryPath = Path.Combine(DirectoryPath, "TickRules");
        Directory.CreateDirectory(TickRulesDirectoryPath);
        AlertsDirectoryPath = Path.Combine(DirectoryPath, "Alerts");
        Directory.CreateDirectory(AlertsDirectoryPath);
        AuditDirectoryPath = GetAuditDirectoryPath(DirectoryPath);
        Directory.CreateDirectory(AuditDirectoryPath);
        SeriesDirectoryPath = Path.Combine(DirectoryPath, "Series");
        Directory.CreateDirectory(SeriesDirectoryPath);
        WorkspaceDirectoryPath = Path.Combine(DirectoryPath, "Workspaces");
        Directory.CreateDirectory(WorkspaceDirectoryPath);

        // Region names are PATH-JOINED, not concatenated — Tools.Memory sanitizes every character
        // outside [A-Za-z0-9_\-.] to '_', so the separator becomes the same '_' the C++ side's
        // std::filesystem::path join produces. Concatenating here opens a different, empty region:
        // CreateOrOpen happily creates it, so the symptom is a hang in EnsureConnected or a
        // permanently empty read, never an error. Keep every site below joined.
        _serverHeaderBox = new LetterBox<ServerHeader>(ServerName / "ServerHeader", ServerAccess);

        EnsureConnected();

        ServerHeader serverHeader = ServerHeader.GetReadonlyRef();
        Access algoAccess = ServerAccess == Access.Write ? Access.Write : ClientAccess;   // the rows the strategy moves and the server resets at allocation
        Func<int> instrumentIdsCount = () => ServerHeader.GetReadonlyRef().InstrumentIdsCount;
        Func<int> serverPositionsCount = () => ServerHeader.GetReadonlyRef().ServerPositionsCount;
        Func<int> strategyPositionsCount = () => ServerHeader.GetReadonlyRef().StrategyPositionsCount;
        Func<int> algoOrderRowsCount = () => ServerHeader.GetReadonlyRef().AlgoOrderRowsCount;

        // Creation order is each array's id in the Mirror; both ends must agree (GetLayoutHash), so they deploy together
        _clientSocketHeaders = NewSharedArray<SocketHeader>(serverName / "ClientHeaders", serverHeader.ClientIds.Length, ServerAccess);

        _instrumentHeaders = NewSharedArray<InstrumentHeader>(serverName / "InstrumentHeaders", serverHeader.InstrumentsCapacity, ServerAccess, () => ServerHeader.GetReadonlyRef().InstrumentsCount);
        _instrumentHeaderIdByInstrumentId = NewSharedArray<int>(serverName / "InstrumentHeaderIdByInstrumentId", serverHeader.InstrumentIdsCapacity, ServerAccess, instrumentIdsCount);
        _serverPositionIdByInstrumentId = NewSharedArray<int>(serverName / "ServerPositionIdByInstrumentId", serverHeader.InstrumentIdsCapacity, ServerAccess, instrumentIdsCount);

        _clientIdsByInstrumentId = NewSharedArray<Bitset64>(serverName / "ClientIdsByInstrumentId", serverHeader.InstrumentIdsCapacity, ServerAccess, instrumentIdsCount);
        // The server's book, which the server writes and every other process reads; a strategy's own book is a field of its Instrument
        _marketsByPrice = NewSharedArray<MarketByPrice64>(serverName / "MarketsByPrice", serverHeader.InstrumentIdsCapacity, ServerAccess, instrumentIdsCount);

        // Why every context maps the server's: its AlgoStatus is the master switch each algo checks
        _serverPositionHeaders = NewSharedArray<PositionHeader>(serverName / "ServerPositionHeaders", serverHeader.ServerPositionsCapacity, ServerAccess, serverPositionsCount);
        _strategyPositionHeaders = NewSharedArray<PositionHeader>(serverName / "StrategyPositionHeaders", serverHeader.StrategyPositionsCapacity, ServerAccess, strategyPositionsCount);
        _serverRiskLimits = NewSharedArray<RiskLimit>(serverName / "ServerRiskLimits", serverHeader.ServerPositionsCapacity, ServerAccess, serverPositionsCount);
        // The server loads and edits every row, a strategy's RiskLayer reads its own
        _strategyRiskLimits = NewSharedArray<RiskLimit>(serverName / "StrategyRiskLimits", serverHeader.StrategyPositionsCapacity, ServerAccess, strategyPositionsCount);
        _serverRiskLimitRequests = NewSharedArray<RiskLimitRequest>(serverName / "ServerRiskLimitRequests", serverHeader.ServerPositionsCapacity, ServerAccess, serverPositionsCount);
        _serverWorkingRisks = NewSharedArray<WorkingRisk>(serverName / "ServerWorkingRisks", serverHeader.ServerPositionsCapacity, ServerAccess, serverPositionsCount);
        // Under the server's name so the Mirror copies them to a remote desk
        _strategyWorkingRisks = NewSharedArray<WorkingRisk>(serverName / "StrategyWorkingRisks", serverHeader.StrategyPositionsCapacity, algoAccess, strategyPositionsCount);

        _manualOrderStates = NewSharedArray<OrderState>(serverName / "ManualOrderStates", OrderIdAllocator.ManualOrderRowsCapacity, ServerAccess);
        _manualOrderTargets = NewSharedArray<OrderTarget>(serverName / "ManualOrderTargets", OrderIdAllocator.ManualOrderRowsCapacity, ClientAccess);
        _algoOrderStates = NewSharedArray<OrderState>(serverName / "AlgoOrderStates", serverHeader.AlgoOrderRowsCapacity, ServerAccess, algoOrderRowsCount);
        _algoOrderTargets = NewSharedArray<OrderTarget>(serverName / "AlgoOrderTargets", serverHeader.AlgoOrderRowsCapacity, ClientAccess, algoOrderRowsCount);

        _positionOrderTargets = NewSharedArray<PositionOrderTarget>(serverName / "PositionOrderTargets", serverHeader.StrategyPositionsCapacity, ServerAccess, strategyPositionsCount);
        _positionOrderStates = NewSharedArray<PositionOrderState>(serverName / "PositionOrderStates", serverHeader.StrategyPositionsCapacity, algoAccess, strategyPositionsCount);
        _algoStates = NewSharedArray<AlgoState>(serverName / "AlgoStates", serverHeader.StrategyPositionsCapacity, algoAccess, strategyPositionsCount);

        // Why writable on both sides: the server claims, loads and ends each group's day; strategies count into it
        _messageEfficiency = NewSharedArray<MessageEfficiency>(serverName / "MessageEfficiency", serverHeader.ProductGroupsCapacity, algoAccess);
        _rateLimits = NewSharedArray<RollingRateLimit>(serverName / "RateLimits", serverHeader.CoreGroupIds.Length, ServerAccess);
        _coreGroups = NewSharedArray<CoreGroup>(serverName / "CoreGroups", serverHeader.CoreGroupIds.Length, ServerAccess);
        _latencies = NewSharedArray<Duration>(serverName / "Latency", serverHeader.CoreGroupIds.Length, ServerAccess);
        // Dollars for one unit of each currency, by Currency value. The server loads it at startup; the Mirror copies it to
        // every desk like any other array.
        _exchangeRates = NewSharedArray<double>(serverName / "ExchangeRates", Currencies.s_capacity, ServerAccess);
        // One row per tick rule, by TickRuleType: every instrument on a rule reads its bands here (see Spec.md "Tick bands")
        _tickBands = NewSharedArray<TickBands>(serverName / "TickBands", TickRule.s_capacity, ServerAccess);

        bool isServerContext = this is ServerContext;
        _positionHeaders = isServerContext ? _serverPositionHeaders : _strategyPositionHeaders;
        _riskLimits = isServerContext ? _serverRiskLimits : _strategyRiskLimits;
        _workingRisks = isServerContext ? _serverWorkingRisks : _strategyWorkingRisks;

        _instruments = new Instrument[serverHeader.InstrumentIdsCapacity];
        _positions = new Position[serverHeader.InstrumentIdsCapacity];
    }

    public int SharedArraysCount => _sharedArrays.Count;
    private readonly List<SharedArray> _sharedArrays = new();
    private readonly List<Func<int>?> _rowCounts = new();   // per array: how many of its rows are in use, from the first; null = every row may be
    // Opens or creates an array and registers it for the Mirror, after the context's own: public for the calendar's rings (see Spec.md "Calendar").
    public SharedArray<T> NewSharedArray<T>(string name, int capacity, Access access, Func<int>? rowCount = null) where T : unmanaged
    {
        //because this is used for Mirror, we need a secret write ability
        _sharedArrays.Add(new SharedArray<T>(name, capacity, Access.Write));
        _rowCounts.Add(rowCount);
        return new SharedArray<T>(name, capacity, access);
    }

    // The rows of an array the Mirror reads each pass: those in use, never the thousands no id was handed out for.
    public int GetRowCount(int arrayId) => _rowCounts[arrayId]?.Invoke() ?? _sharedArrays[arrayId].Capacity;

    // True for the two arrays of algo order rows, of which the Mirror reads only the slots in use.
    public bool IsAlgoOrderArray(int arrayId) => _sharedArrays[arrayId].Name == _algoOrderStates.Name || _sharedArrays[arrayId].Name == _algoOrderTargets.Name;

    // Every array by id, in creation order, write-capable: the mirror reads and writes them (see Spec.md "Remote workspaces").
    public SharedArray GetSharedArray(int arrayId) => _sharedArrays[arrayId];

    // A fingerprint of the array layout (each array's row size and capacity, in creation order): two Mirror ends agree only when theirs match.
    public uint GetLayoutHash()
    {
        uint _layoutHash = 2166136261;   // Why FNV-1a, not HashCode: HashCode is seeded per process, so two machines would never agree
        for (int arrayId = 0; arrayId < SharedArraysCount; arrayId++)
            _layoutHash = (_layoutHash ^ (uint)GetSharedArray(arrayId).TypeSize ^ ((uint)GetSharedArray(arrayId).Capacity << 16)) * 16777619;
        return _layoutHash;
    }

    // Finds a client by its exact name; false when no client has it.
    public bool TryGetClientId(in String256 clientName, out int clientId)
    {
        foreach (int candidateClientId in ServerHeader.GetReadonlyRef().ClientIds)
        {
            if (!_clientSocketHeaders[candidateClientId].IsEmpty() && _clientSocketHeaders[candidateClientId].Read().ClientName == clientName)
            {
                clientId = candidateClientId;
                return true;
            }
        }
        clientId = -1;
        return false;
    }


    protected void EnsureConnected()
    {
        while (!_serverHeaderBox.TryPeek(out ServerHeader serverHeader))
        {
            Console.WriteLine($"Context::EnsureConnected({ServerName}) failed to connect to server {ServerName} ... will try again.");
            Thread.Sleep(1000);
        }
    }

    public virtual void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _instrumentHeaders.Dispose();
        _marketsByPrice.Dispose();
        _manualOrderStates.Dispose();
        _manualOrderTargets.Dispose();
        _algoOrderStates.Dispose();
        _algoOrderTargets.Dispose();
        _clientSocketHeaders.Dispose();
        _serverHeaderBox.Dispose();
        _instrumentHeaderIdByInstrumentId.Dispose();
        _serverPositionHeaders.Dispose();
        _serverRiskLimits.Dispose();
        _strategyRiskLimits.Dispose();
        _serverWorkingRisks.Dispose();
        _strategyWorkingRisks.Dispose();
    }

    private bool _disposed;

    // A manual order's row is its client's block of 64; an algo order's is its position's block, which its position's row names.
    // Every context maps the same rows and the id alone names one, so no caller needs to know whose order it is (see Spec.md "Order rows").
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetManualOrderRow(OrderId orderId) => orderId.ClientId * OrderIdAllocator.MaxOrdersPerPosition + orderId.LocalArrayIndex;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int GetAlgoOrderRow(OrderId orderId) => GetStrategyPositionHeader(orderId.PositionId).GetReadonlyRef().OrderRowStart + orderId.LocalArrayIndex;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref SharedArrayEntry<OrderState> GetOrderState(OrderId orderId) =>
        ref orderId.IsManual ? ref _manualOrderStates.GetEntry(GetManualOrderRow(orderId)) : ref _algoOrderStates.GetEntry(GetAlgoOrderRow(orderId));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref SharedArrayEntry<OrderTarget> GetOrderTarget(OrderId orderId) =>
        ref orderId.IsManual ? ref _manualOrderTargets.GetEntry(GetManualOrderRow(orderId)) : ref _algoOrderTargets.GetEntry(GetAlgoOrderRow(orderId));

    // One number per order row of either kind, the manual ones first: for a process's own array beside the shared rows.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetOrderRow(OrderId orderId) => orderId.IsManual ? GetManualOrderRow(orderId) : OrderIdAllocator.ManualOrderRowsCapacity + GetAlgoOrderRow(orderId);

    public int OrderRowsCapacity => OrderIdAllocator.ManualOrderRowsCapacity + ServerHeader.GetReadonlyRef().AlgoOrderRowsCapacity;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref SharedArrayEntry<PositionHeader> GetStrategyPositionHeader(int strategyPositionId) => ref _strategyPositionHeaders.GetEntry(strategyPositionId);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref SharedArrayEntry<PositionHeader> GetServerPositionHeader(int serverPositionId) => ref _serverPositionHeaders.GetEntry(serverPositionId);

    // The position an order id names, a strategy's or the server's own.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref SharedArrayEntry<PositionHeader> GetPositionHeader(OrderId orderId) =>
        ref orderId.IsServerPosition ? ref _serverPositionHeaders.GetEntry(orderId.PositionId) : ref _strategyPositionHeaders.GetEntry(orderId.PositionId);

    // True when the id names a position this server run has handed out: any other id (a torn row's, another system's order) is no order of ours.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsPositionAllocated(OrderId orderId)
    {
        SharedArray<PositionHeader> positionHeaders = orderId.IsServerPosition ? _serverPositionHeaders : _strategyPositionHeaders;
        return (uint)orderId.PositionId < (uint)positionHeaders.Capacity && positionHeaders.GetEntry(orderId.PositionId).GetReadonlyRef().IsAllocated;
    }

    // The instrument an order trades: what its position's row says; -1 when the id names no position.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetInstrumentId(OrderId orderId)
    {
        // Why not IsPositionAllocated and then the row: this is asked several times per order message, and one look at the row answers both
        SharedArray<PositionHeader> positionHeaders = orderId.IsServerPosition ? _serverPositionHeaders : _strategyPositionHeaders;
        if ((uint)orderId.PositionId >= (uint)positionHeaders.Capacity)
            return -1;
        ref readonly PositionHeader positionHeader = ref positionHeaders.GetEntry(orderId.PositionId).GetReadonlyRef();
        return positionHeader.IsAllocated ? positionHeader.InstrumentId : -1;
    }

    // The CoreGroup whose thread and channel an order travels on: its instrument's.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetCoreGroupId(OrderId orderId) => GetInstrument(GetInstrumentId(orderId)).Header.State.CoreGroupId;

    // The strategy an order books to: 0, the ServerStrategy, for the server's own position; -1 when the id names no position.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetStrategyId(OrderId orderId) => IsPositionAllocated(orderId) ? GetPositionHeader(orderId).GetReadonlyRef().StrategyId : -1;

    // This context's own position in the instrument: the server's on the server, its strategy's on a client; -1 when it holds none.
    public abstract int GetPositionId(int instrumentId);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int GetAllocatedPositionId(int instrumentId)
    {
        int positionId = GetPositionId(instrumentId);
        if (positionId < 0)
            ThrowPositionNotAllocated(instrumentId);
        return positionId;
    }

    [DoesNotReturn, MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowPositionNotAllocated(int instrumentId)
        => throw new ArgumentOutOfRangeException(nameof(instrumentId), $"{GetType().Name}.GetAllocatedPositionId: {instrumentId}, must be an instrument {DirectoryName} holds a position in; get the position first (Client.GetPosition).");

    // A template order id of this context's own position in the instrument, with no sender yet.
    public OrderId NewOrderId(int instrumentId) => new() { PositionId = GetAllocatedPositionId(instrumentId), IsServerPosition = this is ServerContext };

    // This context's own position row, limit and exposure in the instrument: the firm's on the server, the strategy's on a client (see Spec.md "Two levels of risk limit").
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref SharedArrayEntry<PositionHeader> GetPositionHeader(int instrumentId) => ref _positionHeaders.GetEntry(GetAllocatedPositionId(instrumentId));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref SharedArrayEntry<RiskLimit> GetRiskLimit(int instrumentId) => ref _riskLimits.GetEntry(GetAllocatedPositionId(instrumentId));

    // The largest position this context's own limits allow in the instrument, which a position order's target is clipped to: an outright is
    // its own single leg; a spread's own limits are never read, its legs' are, each for the leg's contracts in one spread.
    public int GetMaxPositionQuantity(Instrument instrument)
    {
        int _maxPositionQuantity = int.MaxValue;
        foreach (InstrumentLeg leg in instrument.Legs)
            _maxPositionQuantity = Math.Min(GetRiskLimit(leg.InstrumentId).GetReadonlyRef().MaxPositionQuantity / Math.Abs(leg.Weight), _maxPositionQuantity);
        return _maxPositionQuantity;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref SharedArrayEntry<WorkingRisk> GetWorkingRisk(int instrumentId) => ref _workingRisks.GetEntry(GetAllocatedPositionId(instrumentId));

    // The limit of the position an order id names: the server loads and edits them; read-only on a client.
    public ref SharedArrayEntry<RiskLimit> GetRiskLimit(OrderId orderId) =>
        ref orderId.IsServerPosition ? ref _serverRiskLimits.GetEntry(orderId.PositionId) : ref _strategyRiskLimits.GetEntry(orderId.PositionId);

    // The waiting request for new firm limits on a server position: the server writes it, every context reads it.
    public ref SharedArrayEntry<RiskLimitRequest> GetRiskLimitRequest(int serverPositionId) => ref _serverRiskLimitRequests.GetEntry(serverPositionId);

    // A strategy position's order target: the server writes it, every context reads it.
    public ref SharedArrayEntry<PositionOrderTarget> GetPositionOrderTarget(int strategyPositionId) => ref _positionOrderTargets.GetEntry(strategyPositionId);

    // Its algo's acknowledgement of that target: the algo writes it, every context reads it.
    public ref SharedArrayEntry<PositionOrderState> GetPositionOrderState(int strategyPositionId) => ref _positionOrderStates.GetEntry(strategyPositionId);

    // Its algo's order slots, and its behaviours and their reasons: the algo writes it, every context reads it.
    public ref SharedArrayEntry<AlgoState> GetAlgoState(int strategyPositionId) => ref _algoStates.GetEntry(strategyPositionId);

    // Finds a strategy's position in an instrument among every strategy's; false when it has none. Cold path: one line read per position.
    public bool TryGetStrategyPositionId(int strategyId, int instrumentId, out int strategyPositionId)
    {
        int strategyPositionsCount = ServerHeader.GetReadonlyRef().StrategyPositionsCount;
        for (strategyPositionId = 0; strategyPositionId < strategyPositionsCount; strategyPositionId++)
        {
            ref readonly PositionHeader positionHeader = ref GetStrategyPositionHeader(strategyPositionId).GetReadonlyRef();
            if (positionHeader.IsAllocated && positionHeader.StrategyId == strategyId && positionHeader.InstrumentId == instrumentId)
                return true;
        }
        strategyPositionId = -1;
        return false;
    }

    // An algo may trade its position only while neither switch is Stopped: the position's own and the server's in the instrument, the
    // master switch a server workspace turns; ReduceOnly trades; a spread's rows hold the strictest of its legs' (see Spec.md "Algo stop"). Hot path: two plain byte reads, no allocation.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool CanAlgoTrade(int strategyPositionId)
    {
        ref readonly PositionHeader positionHeader = ref GetStrategyPositionHeader(strategyPositionId).GetReadonlyRef();
        return positionHeader.AlgoStatus != AlgoStatus.Stopped && GetServerPositionHeader(positionHeader.ServerPositionId).GetReadonlyRef().AlgoStatus != AlgoStatus.Stopped;
    }

    // True while either switch makes the position's algo reduce it only: what a client's RiskLayer applies. Hot path: two byte reads.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsAlgoReduceOnly(int strategyPositionId)
    {
        ref readonly PositionHeader positionHeader = ref GetStrategyPositionHeader(strategyPositionId).GetReadonlyRef();
        return positionHeader.AlgoStatus == AlgoStatus.ReduceOnly || GetServerPositionHeader(positionHeader.ServerPositionId).GetReadonlyRef().AlgoStatus == AlgoStatus.ReduceOnly;
    }

    // The lots a book holds: a strategy's position's, or, for the server's position, the ServerStrategy's: what the firm holds beyond
    // its strategies' (see Spec.md "Two pools of positions"). Cold path.
    public int GetBookQuantity(OrderId orderId)
    {
        int _quantity = GetPositionHeader(orderId).GetReadonlyRef().Quantity;
        if (!orderId.IsServerPosition)
            return _quantity;
        int strategyPositionsCount = ServerHeader.GetReadonlyRef().StrategyPositionsCount;
        for (int strategyPositionId = 0; strategyPositionId < strategyPositionsCount; strategyPositionId++)
        {
            ref readonly PositionHeader positionHeader = ref GetStrategyPositionHeader(strategyPositionId).GetReadonlyRef();
            if (positionHeader.IsAllocated && positionHeader.ServerPositionId == orderId.PositionId)
                _quantity -= positionHeader.Quantity;
        }
        return _quantity;
    }

    // True when the transfer may go ahead against the rows as they are now: the server enforces it and a server workspace's dialog
    // checks it before sending, so the two never disagree (see Spec.md "Position transfer"). Cold path.
    public bool CanTransferPosition(in ControlTransferPosition controlTransferPosition)
    {
        // Step 1: two books, both in one instrument
        OrderId fromOrderId = controlTransferPosition.FromOrderId;
        OrderId toOrderId = controlTransferPosition.ToOrderId;
        bool isOneInstrument = IsPositionAllocated(fromOrderId) && GetInstrumentId(fromOrderId) == GetInstrumentId(toOrderId);
        if (!isOneInstrument || fromOrderId.IsSamePosition(toOrderId))
            return false;

        // Step 2: part of the from book's position, on its side
        int fromQuantity = GetBookQuantity(fromOrderId);
        int quantity = controlTransferPosition.Quantity;
        bool isPartOfPosition = quantity != 0 && Math.Sign(quantity) == Math.Sign(fromQuantity) && Math.Abs(quantity) <= Math.Abs(fromQuantity);
        if (!isPartOfPosition)
            return false;

        // Step 3: a price to book it at
        if (!double.IsFinite(controlTransferPosition.Price))
            return false;

        // Step 4: no algo may trade either position meanwhile; the ServerStrategy has none
        bool canEitherAlgoTrade = (!fromOrderId.IsServerPosition && CanAlgoTrade(fromOrderId.PositionId)) || (!toOrderId.IsServerPosition && CanAlgoTrade(toOrderId.PositionId));
        return !canEitherAlgoTrade;
    }

    public abstract bool TryGetInstrumentId(int instrumentHeaderId, out int instrumentId);

    // Whether this context reads the instrument: every one in use on the server, those its client asked for on a client.
    public abstract bool HasInstrument(int instrumentId);

    // Whether this context holds a position in the instrument: a client's own strategy's; the server's wherever any strategy or server workspace trades.
    public bool HasPosition(int instrumentId) => HasInstrument(instrumentId) && GetPositionId(instrumentId) >= 0;

    public InstrumentIdEnumerable InstrumentIds => new(this, isPositionRequired: false);
    public InstrumentIdEnumerable PositionInstrumentIds => new(this, isPositionRequired: true);

    // The strategy whose rows are this context's own: a client's id, or strategy 0 (the ServerStrategy) on the server.
    public int StrategyId => (this as ClientContext)?.ClientId ?? OrderIdAllocator.ServerStrategyId;

    /// What this context's strategy's algo is doing about its position's target, as the GUI shows it; null while either row is being
    /// written (or was never written), and on the server, whose positions have no algo. Cold path: it allocates the text, so only a GUI calls it.
    public string? NewPositionOrderStatusText(int instrumentId)
    {
        // Step 1: both rows, copied without waiting
        int strategyPositionId = this is ServerContext ? -1 : GetPositionId(instrumentId);
        if (strategyPositionId < 0)
            return null;
        bool isCopied = GetPositionOrderTarget(strategyPositionId).TryCopy(out PositionOrderTarget positionOrderTarget)
            & GetPositionOrderState(strategyPositionId).TryCopy(out PositionOrderState positionOrderState);
        if (!isCopied)
            return null;

        // Step 2: none yet, or a revision the algo has not picked up (it waits while the strategy is not running)
        int seq = positionOrderTarget.OrderHeader.Seq;
        if (seq == 0)
            return "No target: the strategy trades";
        bool isActive = positionOrderTarget.PositionOrderTargetStatus == OrderStateStatus.Active;
        if (!positionOrderTarget.IsConfirmedBy(in positionOrderState))
            return isActive ? $"#{seq}: sent, waiting for the algo" : $"#{seq}: cancel sent, waiting for the algo";

        // Step 3: what the algo does about it
        if (!isActive)
            return $"#{seq}: cancelled, the strategy trades";
        int targetPositionQuantity = positionOrderTarget.GetTargetPositionQuantity(GetMaxPositionQuantity(GetInstrument(instrumentId)));   // within the strategy's limit, as the algo trades it
        if (positionOrderState.PositionOrderStateStatus != OrderStateStatus.Active)
            return $"#{seq}: done at {targetPositionQuantity}, the strategy trades";
        int remainingQuantity = targetPositionQuantity - GetPosition(instrumentId).PositionHeader.GetReadonlyRef().Quantity;
        return $"#{seq}: {(remainingQuantity > 0 ? "buys" : "sells")} {Math.Abs(remainingQuantity)} to position {targetPositionQuantity}";
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref SharedArrayEntry<MessageEfficiency> GetMessageEfficiency(int productGroupId)
    {
        //ThrowIfInstrumentIdOutOfRange(productGroupId);
        return ref _messageEfficiency.GetEntry(productGroupId);
    }

    // One per CoreGroup, server-written. RollingRateLimit today; another model would be a different 64-byte view of the same row, cast by the caller (see Spec.md).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref SharedArrayEntry<RollingRateLimit> GetRateLimit(int coreGroupId)
    {
        return ref _rateLimits.GetEntry(coreGroupId);
    }

    // One per CoreGroup, server-written when it loads the CoreGroup's file: the name and the cores its threads pin to.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref SharedArrayEntry<CoreGroup> GetCoreGroup(int coreGroupId)
    {
        return ref _coreGroups.GetEntry(coreGroupId);
    }

    // One per CoreGroup: its link's latency, below 0 while disconnected. On a remote copy, index 0 is the
    // Mirror link to the CME box, written by the Remote Mirror (see Spec.md "Remote workspaces").
    public ref SharedArrayEntry<Duration> GetLatency(int coreGroupId) => ref _latencies.GetEntry(coreGroupId);

    // One per Currency, server-written at startup: the dollars one of its units is worth, which every
    // instrument of that currency reads its profit through.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref SharedArrayEntry<double> GetExchangeRate(Currency currency)
    {
        return ref _exchangeRates.GetEntry((int)currency);
    }

    // One per tick rule, server-written at startup: the bands every instrument on the rule trades on; empty for a fixed grid.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref SharedArrayEntry<TickBands> GetTickBands(TickRuleType tickRuleType) => ref _tickBands.GetEntry((int)tickRuleType);

    // Throws when no loaded CoreGroup has that name: a client asking for a group the server does not have is a setup error.
    public int GetCoreGroupId(String16 coreGroupName)
    {
        foreach (int coreGroupId in ServerHeader.GetReadonlyRef().CoreGroupIds)
        {
            ref SharedArrayEntry<CoreGroup> coreGroupEntry = ref _coreGroups.GetEntry(coreGroupId);
            if (!coreGroupEntry.IsEmpty() && coreGroupEntry.GetReadonlyRef().CoreGroupName == coreGroupName)
                return coreGroupId;
        }
        throw new InvalidOperationException($"{GetType()}.GetCoreGroupId({coreGroupName}), no CoreGroup with that name in {CoreGroupsDirectoryPath}");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref SharedArrayEntry<MarketByPrice64> GetMarketByPrice64(int instrumentId)
    {
        ThrowIfInstrumentIdOutOfRange(instrumentId);
        return ref _marketsByPrice.GetEntry(instrumentId);
    }

    // The newest NIC time among this context's books: every instrument's for the server's context, the strategy's own for a
    // client's. Cold path (a Workspace's clock, each refresh).
    public Timestamp GetLatestMarketDataTimestamp()
    {
        Timestamp _latestNicTimestamp = Timestamp.MinValue;
        foreach (int instrumentId in InstrumentIds)
        {
            // Why the entry, not GetMarketByPrice64: an instrument freed since InstrumentIds was read would throw; its old time does no harm
            Timestamp nicTimestamp = _marketsByPrice.GetEntry(instrumentId).GetReadonlyRef().NicTimestamp;
            _latestNicTimestamp = Timestamp.Max(nicTimestamp, _latestNicTimestamp);
        }
        return _latestNicTimestamp;
    }

    // The instrument's book, or false while its row is empty: a remote desk's copy is wiped while a restarted Remote Mirror or
    // server refills it, and a GUI then has nothing to draw yet. Cold path: copies the whole book.
    public bool TryReadMarketByPrice64(int instrumentId, out MarketByPrice64 marketByPrice64)
    {
        ref SharedArrayEntry<MarketByPrice64> marketByPriceEntry = ref GetMarketByPrice64(instrumentId);
        bool isWritten = !marketByPriceEntry.IsEmpty();
        marketByPrice64 = isWritten ? marketByPriceEntry.Read() : default;
        return isWritten;
    }

    // The instrument's quote as this context sees it: in a strategy's own context (open for writing, the only one fed) its own
    // book; in any other (a GUI, the server) the server's book, read in place between two reads of the row's sequence (no copy).
    // False while there is no quote, or the server's row is unwritten, mid-write or changes under the read.
    // Why no spin: a writer that died mid-write leaves the row odd forever; a caller just asks again on its next refresh.
    public bool TryGetQuote(int instrumentId, out Quote quote)
    {
        if (ClientAccess == Access.Write)
            return GetInstrument(instrumentId).TryGetQuote(out quote);
        ref SharedArrayEntry<MarketByPrice64> marketByPriceEntry = ref GetMarketByPrice64(instrumentId);
        ulong sequenceBefore = marketByPriceEntry.GetSeq();
        quote = default;
        if (sequenceBefore == 0UL || Protocol.IsWriteInProgress(sequenceBefore))
            return false;
        bool isQuotable = GetInstrument(instrumentId).TryGetQuote(in marketByPriceEntry.GetReadonlyRef(), out quote);
        Thread.MemoryBarrier();   // Why: the field reads above must complete before the sequence is read again (as SharedArrayEntry.TryRead)
        return isQuotable && marketByPriceEntry.GetSeq() == sequenceBefore;
    }

    // Common shared memory accessors
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref SharedArrayEntry<InstrumentHeader> GetInstrumentHeader(int instrumentHeaderId)
    {
        ThrowIfInstrumentHeaderIdOutOfRange(instrumentHeaderId);
        return ref _instrumentHeaders.GetEntry(instrumentHeaderId);
    }

    // Startup-only reverse lookup for Server.LoadInstruments: the persisted record carries the
    // exchange's id, which is stable across sessions, whereas InstrumentHeaderId is just this run's
    // load order. Returns -1 when the contract is no longer listed, so the caller can skip it.
    public int GetInstrumentHeaderIdByExchangeInstrumentId(int exchangeInstrumentId)
    {
        int instrumentsCount = ServerHeader.GetReadonlyRef().InstrumentsCount;
        for (int instrumentHeaderId = 0; instrumentHeaderId < instrumentsCount; instrumentHeaderId++)
        {
            if (_instrumentHeaders[instrumentHeaderId].GetReadonlyRef().Definition.ExchangeInstrumentId == exchangeInstrumentId)
                return instrumentHeaderId;
        }
        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref SharedArrayEntry<int> GetInstrumentHeaderIdByInstrumentId(int instrumentId)
    {
        ThrowIfInstrumentIdOutOfRange(instrumentId);
        return ref _instrumentHeaderIdByInstrumentId.GetEntry(instrumentId);
    }

    /// The header row of this instrument, through its slot in InstrumentHeaderIdByInstrumentId; throws if the id is out of range.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref SharedArrayEntry<InstrumentHeader> GetInstrumentHeaderByInstrumentId(int instrumentId) =>
        ref GetInstrumentHeader(GetInstrumentHeaderIdByInstrumentId(instrumentId).GetReadonlyRef());

    public ref SharedArrayEntry<ServerHeader> ServerHeader
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            return ref _serverHeaderBox.GetEntry();
        }
    }

    public InstrumentHeaderEnumerable EnumerateInstrumentHeaders()
    {
        return new InstrumentHeaderEnumerable(this);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Instrument GetInstrument(int instrumentId)
    {
        // Why no check before the read: an id is never taken back, so an instrument built once stays right; the array checks the bounds
        Instrument instrument = _instruments[instrumentId];
        return instrument ?? CreateInstrument(instrumentId);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Position GetPosition(int instrumentId)
    {
        Position position = _positions[instrumentId];
        return position ?? CreatePosition(instrumentId);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ThrowIfInstrumentIdOutOfRange(int instrumentId)
    {
        if (!HasInstrument(instrumentId))
            ThrowInstrumentIdOutOfRange(instrumentId);
    }

    [DoesNotReturn, MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowInstrumentIdOutOfRange(int instrumentId)
        => throw new ArgumentOutOfRangeException(nameof(instrumentId), $"{GetType()}.ThrowIfInstrumentIdOutOfRange({instrumentId}), instrumentId has not been allocated.");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ThrowIfInstrumentHeaderIdOutOfRange(int instrumentHeaderId)
    {
        int maxCount = ServerHeader.GetReadonlyRef().InstrumentsCount;
        if ((uint)instrumentHeaderId >= (uint)maxCount)
            ThrowInstrumentHeaderIdOutOfRange(instrumentHeaderId, maxCount);
    }

    [DoesNotReturn, MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowInstrumentHeaderIdOutOfRange(int instrumentHeaderId, int maxCount)
        => throw new ArgumentOutOfRangeException(nameof(instrumentHeaderId), $"{GetType()}.ThrowIfInstrumentHeaderIdOutOfRange({instrumentHeaderId}), instrumentHeaderId should be less than: {maxCount}");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ThrowIfClientIdOutOfRange(int clientId)
    {
        if (!ServerHeader.GetReadonlyRef().ClientIds[clientId])
            ThrowClientIdOutOfRange(clientId);
    }

    [DoesNotReturn, MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowClientIdOutOfRange(int clientId)
        => throw new ArgumentOutOfRangeException(nameof(clientId), $"{GetType()}.ThrowIfClientIdOutOfRange({clientId}), clientId has not been allocated.");

    private bool _lock;
    [MethodImpl(MethodImplOptions.NoInlining)]
    private Instrument CreateInstrument(int instrumentId)
    {
        ThrowIfInstrumentIdOutOfRange(instrumentId);

        // Why: a process has one Instrument per instrument, the server context's; every client context hands that one out, so its clients share one book (see Spec.md "One feed per process")
        if (this is ClientContext)
            return _instruments[instrumentId] = ContextManager.ServerContext.GetInstrument(instrumentId);

        // Materialize a spread's legs BEFORE taking the non-reentrant lock: the Spread branch below
        // resolves them via GetInstrument, which must hit the cache, not re-enter CreateInstrument.
        int instrumentHeaderId = GetInstrumentHeaderIdByInstrumentId(instrumentId).Read();
        if (GetInstrumentHeader(instrumentHeaderId).GetReadonlyRef().Definition.InstrumentType == InstrumentType.Spread)
        {
            // Value copy via GetReadonlyRef: clients open headers read-only, GetRef would throw.
            LeggedHeader leggedHeader = GetInstrumentHeader(instrumentHeaderId).GetReadonlyRef().AsLegged();
            foreach (ref readonly LegHeader legHeader in leggedHeader.Legs)
                GetInstrument(GetInstrumentId(legHeader.InstrumentHeaderId));
        }

        using RAIISpinLock spinLock = new(ref _lock);
        if (_instruments[instrumentId] != null)
            return _instruments[instrumentId];
        ref SharedArrayEntry<InstrumentHeader> instrumentHeaderEntry = ref GetInstrumentHeader(instrumentHeaderId);
        InstrumentDefinition definition = instrumentHeaderEntry.GetReadonlyRef().Definition;
        SharedArrayEntry<double> exchangeRateEntry = GetExchangeRate(definition.Currency);

        return _instruments[instrumentId] = definition.InstrumentType switch
        {
            InstrumentType.Future => new Future(instrumentHeaderEntry.Cast<FutureHeader>(), exchangeRateEntry),
            InstrumentType.Option => new Option(instrumentHeaderEntry.Cast<OptionHeader>(), exchangeRateEntry),
            InstrumentType.Stock => new Stock(instrumentHeaderEntry.Cast<StockHeader>(), exchangeRateEntry),
            InstrumentType.Index => new Data.Index(instrumentHeaderEntry, exchangeRateEntry),
            InstrumentType.Forex => new Forex(instrumentHeaderEntry, exchangeRateEntry),
            InstrumentType.Perpetual => new Perpetual(instrumentHeaderEntry.Cast<PerpetualHeader>(), exchangeRateEntry),
            InstrumentType.Spread => new Spread(instrumentHeaderEntry.Cast<LeggedHeader>(), exchangeRateEntry, GetLegInstruments(instrumentHeaderEntry.GetReadonlyRef().AsLegged())),
            _ => throw new InvalidOperationException($"{GetType()}.CreateInstrument({instrumentId}), Unknown instrument type: {(int)definition.InstrumentType}"),
        };
    }

    // A spread's legs' instruments, in the header's order; built before the lock (see CreateInstrument), so these hit the cache
    private Instrument[] GetLegInstruments(LeggedHeader leggedHeader)
    {
        Instrument[] legInstruments = new Instrument[leggedHeader.LegCount];
        for (int legIndex = 0; legIndex < legInstruments.Length; legIndex++)
            legInstruments[legIndex] = GetInstrument(GetInstrumentId(leggedHeader.Legs[legIndex].InstrumentHeaderId));
        return legInstruments;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Position CreatePosition(int instrumentId)
    {
        Instrument instrument = GetInstrument(instrumentId);   // Why first: it takes the same lock
        using RAIISpinLock spinLock = new(ref _lock);
        return _positions[instrumentId] ??= new Position(instrument, this, NewOrderId(instrumentId));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected int GetInstrumentId(int instrumentHeaderId)
    {
        ThrowIfInstrumentHeaderIdOutOfRange(instrumentHeaderId);

        ref readonly InstrumentHeader instrumentHeader = ref _instrumentHeaders[instrumentHeaderId].GetReadonlyRef();

        return instrumentHeader.State.InstrumentId;
    }

    // Every client's orders, or only those booked to strategyId (from whichever client sent them); -1 means any. Without the manual
    // ones it reads the governed positions' rows alone.
    // An order the server has not answered yet is listed only for inFlightClientId (the workspace's own GUI; see Spec.md).
    public OrderEnumerable EnumerateOrders(int instrumentId = -1, int strategyId = -1, int inFlightClientId = -1, bool isManualIncluded = true)
        => new OrderEnumerable(this, instrumentId, strategyId, inFlightClientId, isManualIncluded);

    // One order row's target and state, by its block and slot: the two walks over rows (OrderEnumerator, Server.TryCloseOutOrders) have no id to ask with.
    internal ref SharedArrayEntry<OrderState> GetManualOrderState(int orderRow) => ref _manualOrderStates.GetEntry(orderRow);
    internal ref SharedArrayEntry<OrderTarget> GetManualOrderTarget(int orderRow) => ref _manualOrderTargets.GetEntry(orderRow);
    internal ref SharedArrayEntry<OrderState> GetAlgoOrderState(int orderRow) => ref _algoOrderStates.GetEntry(orderRow);
    internal ref SharedArrayEntry<OrderTarget> GetAlgoOrderTarget(int orderRow) => ref _algoOrderTargets.GetEntry(orderRow);

    public PositionEnumerable EnumeratePositions()
    {
        return new PositionEnumerable(this);
    }
    public InstrumentEnumerable EnumerateInstruments()
    {
        return new InstrumentEnumerable(this);
    }

    public MessageEfficiencyEnumerable EnumerateMessageEfficiency()
    {
        return new MessageEfficiencyEnumerable(_messageEfficiency, _messageEfficiency.Capacity);
    }

    public RateLimitEnumerable EnumerateRateLimits()
    {
        return new RateLimitEnumerable(_rateLimits, ServerHeader.GetReadonlyRef().CoreGroupIds);
    }

    public CoreGroupEnumerable EnumerateCoreGroups()
    {
        return new CoreGroupEnumerable(_coreGroups, ServerHeader.GetReadonlyRef().CoreGroupIds);
    }
}

public sealed class ClientContext : Context
{
    public FileSystemPath ClientName { get; }
    public int ClientId => _clientId;
    private readonly int _clientId;

    /// This client's markout file for a symbol and date.
    public FileSystemPath GetMarkoutsFilePath(string symbol, DateTime date) => GetMarkoutsFilePath(DirectoryPath, symbol, date);

    public ClientContext(FileSystemPath clientName, FileSystemPath serverName, Access access)
        : base(serverName, clientName, Access.Read, access)
    {
        if (clientName.ToString().Contains(serverName))
        {
            ServerContext.ThrowIfInvalidServerName(clientName);
        }
        else
        {
            ThrowIfInvalidClientName(clientName);
        }

        if (string.IsNullOrWhiteSpace(clientName))
        {
            throw new ArgumentException($"{GetType()}.ClientContext(), Client name must be non-empty.", nameof(clientName));
        }

        ClientName = clientName;
        _clientId = GetClientIdFromMap(ClientName);
        _positionIdByInstrumentId = new int[ServerHeader.GetReadonlyRef().InstrumentIdsCapacity];
        Array.Fill(_positionIdByInstrumentId, -1);
    }

    public static void ThrowIfInvalidClientName(FileSystemPath clientName)
    {
        string validDirectoryPath = GetDirectoryPath("");
        if (!clientName.ToString().StartsWith(validDirectoryPath))
        {
            throw new ArgumentException($"ClientContext.ThrowIfInvalidClientName({clientName}), clientName is invalid, must start with: {validDirectoryPath}");
        }
    }

    public static FileSystemPath DirectoriesPath => DirectoriesRoot / "Strategies" / Clock.Mode.ToString();

    public static FileSystemPath GetDirectoryPath(string clientName)
    {
        clientName = Path.GetFileName(clientName);
        return Path.Combine(DirectoriesPath, clientName);
    }


    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int GetClientIdFromMap(string clientName)
    {
        if (TryGetClientId(new String256(clientName), out int clientId))
            return clientId;
        throw new InvalidOperationException($"{GetType()}.GetClientIdFromMap({clientName}), Client not connected to server '{ServerName}'.");
    }

    

    // --- Local Implementations ---
    private readonly int[] _positionIdByInstrumentId;   // this strategy's position in each instrument as far as the rows have been read; -1 none seen
    private int _readStrategyPositionsCount;            // the rows below it are all allocated and read into the table

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override int GetPositionId(int instrumentId)
    {
        int positionId = _positionIdByInstrumentId[instrumentId];
        return positionId >= 0 ? positionId : ReadPositionId(instrumentId);
    }

    // Reads the strategy position rows handed out since the last call into the table: a position is never taken back, so a row is read
    // once. Any thread: a race reads the same rows twice.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int ReadPositionId(int instrumentId)
    {
        int strategyPositionsCount = ServerHeader.GetReadonlyRef().StrategyPositionsCount;
        bool _isEveryRowAllocated = true;
        for (int strategyPositionId = _readStrategyPositionsCount; strategyPositionId < strategyPositionsCount; strategyPositionId++)
        {
            ref readonly PositionHeader positionHeader = ref GetStrategyPositionHeader(strategyPositionId).GetReadonlyRef();
            if (positionHeader.IsAllocated && positionHeader.StrategyId == _clientId)
                _positionIdByInstrumentId[positionHeader.InstrumentId] = strategyPositionId;
            // Why: on a remote desk the count arrives before the rows, so an unwritten one is read again next time
            _isEveryRowAllocated &= positionHeader.IsAllocated;
            if (_isEveryRowAllocated)
                _readStrategyPositionsCount = strategyPositionId + 1;
        }
        return _positionIdByInstrumentId[instrumentId];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override bool HasInstrument(int instrumentId) =>
        (uint)instrumentId < (uint)ServerHeader.GetReadonlyRef().InstrumentIdsCount && _clientIdsByInstrumentId.GetEntry(instrumentId).GetReadonlyRef()[_clientId];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override bool TryGetInstrumentId(int instrumentHeaderId, out int instrumentId)
    {
        instrumentId = GetInstrumentId(instrumentHeaderId);
        if (HasInstrument(instrumentId))
            return true;
        instrumentId = -1;
        return false;
    }

    public override void Dispose()
    {
        _strategyPositionHeaders.Dispose();
        base.Dispose();
    }
}

/// A header's symbology strings, as GUI grids show them.
public sealed record SymbolStrings(string Symbol, string ShortSymbol);

public sealed class ServerContext : Context
{
    private static readonly SymbolStrings s_unknownSymbolStrings = new("?", "?");
    private SymbolStrings?[]? _symbolStrings;   // per instrument header id, built on first use (a GUI's; the trading server never asks)
    private readonly Dictionary<(String8 Exchange, String8 Root), SpreadExpiry> _lastSpreadExpiryByExchangeAndRoot = new();   // each product's last spread's (the publishing thread only)
    private readonly Dictionary<(String8 Exchange, String8 Root), Fees> _feesByExchangeAndRoot = new();   // each product's fees file, read once, at its first header (the publishing thread only)

    // Server-only: the durable record of which clients and instruments were allocated, replayed at
    // startup. Shared memory is never the durable store — it is unlinked once the last mapper drops.
    public FileSystemPath ClientsDirectoryPath { get; }
    public FileSystemPath InstrumentsDirectoryPath { get; }

    public FileSystemPath GetClientsFilePath(Timestamp date)
    {
        return ClientsDirectoryPath / (date.ToDateString() + ".allocateclient");
    }

    public FileSystemPath GetInstrumentsFilePath(Timestamp date)
    {
        return InstrumentsDirectoryPath / (date.ToDateString() + ".allocateinstrument");
    }

    // Beside the .position files, which hold what each position is worth: this one holds which position each id is, for the week.
    public FileSystemPath GetPositionsFilePath(Timestamp date)
    {
        return PositionsDirectoryPath / (date.ToDateString() + ".allocateposition");
    }

    public ServerContext(FileSystemPath serverName, Access access)
        : base(serverName, serverName, access, Access.Read)
    {
        ThrowIfInvalidServerName(serverName);

        // Why a ServerContext: it lives as long as its process; a ClientContext (a Mirror's stand-in) can close while the process trades on (see Spec.md)
        LeggedHeader.GetLegHeader ??= instrumentHeaderId => GetInstrumentHeader(instrumentHeaderId).Read();

        ClientsDirectoryPath = ServerName / "Clients";
        Directory.CreateDirectory(ClientsDirectoryPath);
        InstrumentsDirectoryPath = ServerName / "Instruments";
        Directory.CreateDirectory(InstrumentsDirectoryPath);

        // Write mode: the server names its CoreGroups in files, one static JSON CoreGroup each, and each group's rate
        // limit follows by name from its .ratelimit file, static JSON too; Max in simulation and Min in realtime without one, like .risklimit.
        // The channel and thread for an id were built from ServerHeader.CoreGroupIds, so a file outside that set is fatal.
        if (access == Access.Write)
        {
            ref readonly ServerHeader serverHeader = ref ServerHeader.GetReadonlyRef();
            foreach (string coreGroupPath in Directory.GetFiles(CoreGroupsDirectoryPath, "*.coregroup"))
            {
                CoreGroup coreGroup = Json.Deserialize<CoreGroup>(File.ReadAllText(coreGroupPath));
                int coreGroupId = coreGroup.CoreGroupId;
                if (!serverHeader.CoreGroupIds[coreGroupId])
                    throw new InvalidOperationException($"{GetType()}({serverName}), {coreGroupPath}: CoreGroupId {coreGroupId} is not set in ServerHeader.CoreGroupIds");
                _coreGroups.GetEntry(coreGroupId).Write(in coreGroup);

                string rateLimitPath = GetRateLimitFilePath(DirectoryPath, coreGroup.CoreGroupName.ToString()).ToString();
                RateLimit rateLimit = File.Exists(rateLimitPath) ? Json.Deserialize<RateLimit>(File.ReadAllText(rateLimitPath)) : Clock.Mode == ClockMode.Simulation ? RateLimit.GetMaxLimits(coreGroupId) : RateLimit.GetMinLimits(coreGroupId);
                rateLimit.RateLimitId = coreGroupId;
                _rateLimits.GetEntry(coreGroupId).Write(new RollingRateLimit(rateLimit));
            }

            // USD and USc are conversions, not quotes: nothing fetches them, so they are not worth a daily file. A file still wins.
            _exchangeRates.GetEntry((int)Currency.USD).Write(1.0);
            _exchangeRates.GetEntry((int)Currency.USc).Write(0.01);

            // Dollars for one unit of every currency that has a file, its last line, as .risklimit is read. Why only the files
            // present: a box that trades no yen needs no yen file, and an instrument whose currency has none is refused at
            // allocation instead of being priced at zero. A replay values its yen at the file's newest rate (see Spec.md).
            foreach (string exchangeRatePath in Directory.GetFiles(ExchangeRatesDirectoryPath, "*.exchangerate"))
            {
                Currency currency = Currencies.FromString(Path.GetFileNameWithoutExtension(exchangeRatePath));
                string? exchangeRateLine = Tools.Tools.ReadLastLine(exchangeRatePath);
                double usdRate = exchangeRateLine != null ? Json.Deserialize<ExchangeRate>(exchangeRateLine).UsdRate : double.NaN;
                ThrowIfExchangeRateIsNotValid(currency, usdRate);
                _exchangeRates.GetEntry((int)currency).Write(in usdRate);
            }

            // Every tick rule that has a file, one static JSON TickRule each; a rule with none is a fixed grid (see Spec.md "Tick bands")
            foreach (string tickRulePath in Directory.GetFiles(TickRulesDirectoryPath, "*.tickrule"))
            {
                TickRule tickRule = Json.Deserialize<TickRule>(File.ReadAllText(tickRulePath));
                _tickBands.GetEntry((int)tickRule.TickRuleType).Write(TickBands.FromBands(tickRule.TickBands));
            }
        }
    }

    // A currency's rate must exist and be positive: NaN means its file is empty, 0 means it has no file at all.
    // Why not on the read path: it is written once at startup and cannot change during the run (see Spec.md).
    private static void ThrowIfExchangeRateIsNotValid(Currency currency, double usdRate)
    {
        // Why not <= 0: every comparison against NaN is false, so a missing rate would walk straight past that test
        if (!(usdRate > 0))
            throw new InvalidOperationException($"ServerContext.ThrowIfExchangeRateIsNotValid({currency}): rate is {usdRate}, must be greater than 0; add {currency}.exchangerate to the server's ExchangeRates folder and restart.");
    }

    // What the server can price: a point value above 0 for every traded type (0 means its catalog file predates PointValue), and
    // a linear perpetual only. Why not a spread or an index: a spread's fills post to its legs, and an index is never traded.
    private static void ThrowIfNotPriceable(in InstrumentHeader instrumentHeader)
    {
        ref readonly InstrumentDefinition definition = ref instrumentHeader.Definition;
        bool isPriced = definition.InstrumentType != InstrumentType.Spread && definition.InstrumentType != InstrumentType.Index;
        if (isPriced && !(definition.PointValue > 0))
            throw new InvalidOperationException($"ServerContext.ThrowIfNotPriceable({definition.Root}): PointValue is {definition.PointValue}, must be greater than 0; rebuild its InstrumentDetails with a PointValue.");
        if (definition.InstrumentType == InstrumentType.Perpetual && instrumentHeader.AsPerpetual().Perpetual.IsInverse)
            throw new NotSupportedException($"ServerContext.ThrowIfNotPriceable({definition.Root}): an inverse perpetual pays profit in its base asset, which positions do not support yet; trade a linear one.");
    }

    public static void ThrowIfInvalidServerName(FileSystemPath serverName)
    {
        string validDirectoryPath = GetDirectoryPath("");
        if (!serverName.ToString().StartsWith(validDirectoryPath))
        {
            throw new ArgumentException($"ServerContext.ThrowIfInvalidServerName({serverName}), serverName is invalid, must start with: {validDirectoryPath}");
        }
    }

    public static FileSystemPath DirectoriesPath => DirectoriesRoot / "Servers" / Clock.Mode.ToString();

    public static FileSystemPath GetDirectoryPath(string serverName)
    {
        serverName = Path.GetFileName(serverName);
        return Path.Combine(DirectoriesPath, serverName);
    }

    public static LetterBox<ServerHeader> Connect(in ServerHeader serverHeader)
    {
        FileSystemPath serverName = serverHeader.ServerName.ToString();
        // Path-joined, matching Context's _serverHeaderBox. Concatenating here names a different
        // region, and Context.EnsureConnected() then spins forever on a box nobody writes.
        LetterBox<ServerHeader> serverHeaderBox = new LetterBox<ServerHeader>(serverName / "ServerHeader", Access.Write);

        // Reserve the ServerStrategy before anyone can connect. AllocateClientId hands out
        // ClientIds.LowestClear, so without this the FIRST client to attach takes id 0 and every
        // manual order from a server workspace would be attributed to it. Pre-setting the bit both
        // keeps it out of the allocator and makes the slot addressable — ThrowIfClientIdOutOfRange
        // and the RiskLayer's StrategyIdNotAllocated check each test this bit.
        ServerHeader reserved = serverHeader;
        reserved.ClientIds.Set(OrderIdAllocator.ServerStrategyId);
        reserved.ServerProcessId = Environment.ProcessId;

        // Why never overwrite a dead run's header: the server would start on that run's rows and rings (see Spec.md)
        if (!serverHeaderBox.TryStore(in reserved))
        {
            int previousServerProcessId = serverHeaderBox.GetReadonlyRef().ServerProcessId;
            serverHeaderBox.Dispose();
            throw new InvalidOperationException(ProcessId.IsAlive(previousServerProcessId)
                ? $"ServerContext.Connect: {serverName} is already running as process {previousServerProcessId}; stop it before starting another"
                : $"ServerContext.Connect: {serverName}'s previous server (process {previousServerProcessId}) has exited, but other processes still map its shared memory; stop its clients (Local Mirror, algos, Workspaces) and start again");
        }

        return serverHeaderBox;
    }

    // Throws unless <server>/CalendarHeader names a live CalendarPublisher; a server that requires a calendar calls it before posting
    // its header. The box is released at once, so a restarted publisher finds it gone (see Spec.md "Production calendar processes"). Startup.
    public static void ThrowIfCalendarNotRunning(FileSystemPath serverName)
    {
        using LetterBox<CalendarHeader> calendarHeaderBox = new LetterBox<CalendarHeader>(serverName / "CalendarHeader", Access.Read);
        int calendarProcessId = calendarHeaderBox.TryPeek(out CalendarHeader calendarHeader) ? calendarHeader.CalendarProcessId : 0;
        if (!ProcessId.IsAlive(calendarProcessId))
            throw new InvalidOperationException($"ServerContext.ThrowIfCalendarNotRunning: {serverName} has no running CalendarPublisher (posted process {calendarProcessId}), must have one; start its environment's CalendarPublisher first (CalendarPublisher Production for CME_Production, NewRelease for CME_NewRelease), then the server.");
    }

    // --- Global Implementations ---
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override int GetPositionId(int instrumentId) => HasInstrument(instrumentId) ? _serverPositionIdByInstrumentId.GetEntry(instrumentId).GetReadonlyRef() : -1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override bool HasInstrument(int instrumentId) => (uint)instrumentId < (uint)ServerHeader.GetReadonlyRef().InstrumentIdsCount;

    // --- Specific Server Expositions ---
    public ref readonly SharedArrayEntry<SocketHeader> GetSocketHeader(int clientId)
    {
        ThrowIfClientIdOutOfRange(clientId);
        return ref _clientSocketHeaders[clientId];
    }

    /// The directory a client's books are filed under: its socket's name, or ServerStrategyName for strategy 0, which has no socket (see Spec.md).
    public string GetClientName(int clientId) => clientId == OrderIdAllocator.ServerStrategyId ? ServerStrategyName.ToString() : GetSocketHeader(clientId).GetReadonlyRef().ClientName.ToString();

    // The client's id: its existing one, the id it asks for (LoadClients only), or the lowest free one; a negative ConnectRefusal when refused.
    public int AllocateClientId(in SocketHeader socketHeader)
    {
        // The server's leaf name is reserved for strategy 0's directory — a client named after the server would share the ServerStrategy's files (see Spec.md).
        if (socketHeader.ClientName == ServerStrategyName.Path)
            return (int)ConnectRefusal.ReservedClientName;

        ref SharedArrayEntry<ServerHeader> serverHeaderEntry = ref ServerHeader;
        ref ServerHeader serverHeader = ref serverHeaderEntry.GetRef();
        ref Bitset64 clientIds = ref ServerHeader.GetRef().ClientIds;

        if (TryGetClientId(socketHeader.ClientName, out int existingClientId))
            return existingClientId;
        int clientId = socketHeader.ClientId < 0 ? clientIds.LowestClear : socketHeader.ClientId;

        if (clientId < 0)
            return (int)ConnectRefusal.NoClientIdAvailable;
        
        serverHeaderEntry.AcquireLock();
        SocketHeader socketHeaderCopy = socketHeader;
        socketHeaderCopy.ClientId = clientId;
        _clientSocketHeaders[clientId].Write(in socketHeaderCopy);
        serverHeader.ClientIds.Set(clientId);
        serverHeaderEntry.ReleaseLock();

        return clientId;
    }

    public SocketHeader DeallocateClient(int clientId)
    {
        foreach (int instrumentId in InstrumentIds)
            _clientIdsByInstrumentId.GetEntry(instrumentId).GetRef().Clear(clientId);
        return _clientSocketHeaders[clientId].GetReadonlyRef();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override bool TryGetInstrumentId(int instrumentHeaderId, out int instrumentId)
    {
        instrumentId = GetInstrumentId(instrumentHeaderId);

        if (instrumentId < 0)
            return false;

        return true;
    }

    public void OnInstrumentHeader(in InstrumentHeader instrumentHeader)
    {
        ref SharedArrayEntry<ServerHeader> serverHeaderEntry = ref ServerHeader;
        ref ServerHeader serverHeader = ref serverHeaderEntry.GetRef();

        if (serverHeader.InstrumentsCount >= serverHeader.InstrumentsCapacity)
            throw new ArgumentOutOfRangeException(nameof(serverHeader.InstrumentsCount), $"ServerContext.OnInstrumentHeader: InstrumentsCount({serverHeader.InstrumentsCount}) >= InstrumentsCapacity({serverHeader.InstrumentsCapacity})");
        
        InstrumentHeader publishedInstrumentHeader = instrumentHeader;   // Why a copy: the caller's row is read-only here
        publishedInstrumentHeader.State.InstrumentId = -1;
        publishedInstrumentHeader.State.ProductGroupId = -1;
        publishedInstrumentHeader.State.InstrumentHeaderId = serverHeader.InstrumentsCount;
        bool isSpread = publishedInstrumentHeader.Definition.InstrumentType == InstrumentType.Spread;
        Fees fees = isSpread ? NewSpreadFees(publishedInstrumentHeader.AsLegged()) : GetFees(publishedInstrumentHeader.Definition.Exchange, publishedInstrumentHeader.Definition.Root);
        publishedInstrumentHeader.State.ExchangeMakerFee = fees.ExchangeMakerFee;
        publishedInstrumentHeader.State.ExchangeTakerFee = fees.ExchangeTakerFee;
        publishedInstrumentHeader.State.ClearingFee = fees.ClearingFee;
        if (isSpread)
            ThrowIfSpreadOutOfOrder(publishedInstrumentHeader.AsLegged());

        ref SharedArrayEntry<InstrumentHeader> instrumentHeaderEntry = ref _instrumentHeaders[publishedInstrumentHeader.State.InstrumentHeaderId];
        instrumentHeaderEntry.Write(publishedInstrumentHeader);

        serverHeaderEntry.AcquireLock();
        serverHeader.InstrumentsCount++;
        serverHeaderEntry.ReleaseLock();
    }

    // The product's fees from its file, read once and kept: every expiry of an exchange's root shares them (a spread: NewSpreadFees). No file
    // means no fees (0), as every header read before fees had files. Called as headers are published; cold path.
    private Fees GetFees(String8 exchange, String8 root)
    {
        // Step 1: already read for an earlier header of this product
        if (_feesByExchangeAndRoot.TryGetValue((exchange, root), out Fees fees))
            return fees;

        // Step 2: its file, which must name the product it is filed under
        string feesPath = GetFeesFilePath(DirectoryPath, exchange.ToString(), root.ToString()).ToString();
        fees = File.Exists(feesPath) ? Json.Deserialize<Fees>(File.ReadAllText(feesPath)) : new Fees() { Exchange = exchange, Root = root };
        if (fees.Exchange != exchange || fees.Root != root)
            throw new InvalidOperationException($"ServerContext.GetFees: {feesPath} names {fees.Exchange} {fees.Root}, must be {exchange} {root}; correct the file's Exchange and Root.");
        _feesByExchangeAndRoot.Add((exchange, root), fees);
        return fees;
    }

    // A spread's fees: its legs' own, each times the leg's contracts in one spread, as the exchange and the clearer charge them. Why not
    // the root's file times the contracts: legs may be on other roots, and a spread's root need not have a file. Cold path (see Spec.md "Fees").
    private Fees NewSpreadFees(LeggedHeader leggedHeader)
    {
        Fees spreadFees = new Fees() { Exchange = leggedHeader.Definition.Exchange, Root = leggedHeader.Definition.Root };
        foreach (ref readonly LegHeader legHeader in leggedHeader.Legs)
        {
            // Step 1: the leg's header, which must be published already, with fees that add up
            int instrumentsCount = ServerHeader.GetReadonlyRef().InstrumentsCount;
            if ((uint)legHeader.InstrumentHeaderId >= (uint)instrumentsCount)
                throw new InvalidOperationException($"ServerContext.NewSpreadFees: a {spreadFees.Exchange} {spreadFees.Root} spread names leg header {legHeader.InstrumentHeaderId}, must be below {instrumentsCount}; publish a spread's legs before the spread.");
            ref readonly InstrumentHeader legInstrumentHeader = ref GetInstrumentHeader(legHeader.InstrumentHeaderId).GetReadonlyRef();
            ref readonly InstrumentState legState = ref legInstrumentHeader.State;
            bool isPerContract = legState.ExchangeMakerFee.FeeType == FeeType.PerContract && legState.ExchangeTakerFee.FeeType == FeeType.PerContract && legState.ClearingFee.FeeType == FeeType.PerContract;
            if (!isPerContract)
                throw new NotSupportedException($"ServerContext.NewSpreadFees: a {spreadFees.Exchange} {spreadFees.Root} spread's leg {legInstrumentHeader.Definition.Exchange} {legInstrumentHeader.Definition.Root} is charged in basis points, must be PerContract; a basis-point fee depends on the leg's price, which a spread's header cannot hold.");

            // Step 2: its fees, for each of its contracts in one spread
            int legContracts = Math.Abs(legHeader.Weight);
            spreadFees.ExchangeMakerFee.Rate += legContracts * legState.ExchangeMakerFee.Rate;
            spreadFees.ExchangeTakerFee.Rate += legContracts * legState.ExchangeTakerFee.Rate;
            spreadFees.ClearingFee.Rate += legContracts * legState.ClearingFee.Rate;
        }
        return spreadFees;
    }

    // The last trade of a spread's first leg to stop trading, and of its last.
    private readonly record struct SpreadExpiry(Timestamp NearLastTradeTimestamp, Timestamp FarLastTradeTimestamp)
    {
        public bool IsNearerThan(SpreadExpiry other) => NearLastTradeTimestamp == other.NearLastTradeTimestamp ? FarLastTradeTimestamp < other.FarLastTradeTimestamp : NearLastTradeTimestamp < other.NearLastTradeTimestamp;
    }

    // Refuses a spread nearer than the one its product published before it: whoever publishes sorts them, the library never does, and
    // Strategy.GetSpread takes the first that fits (see Spec.md "The order of spreads"). Its legs are published, NewSpreadFees saw to it. Cold path.
    private void ThrowIfSpreadOutOfOrder(LeggedHeader leggedHeader)
    {
        // Step 1: when its legs stop trading; a leg that is not a future has no last trade and counts as the nearest
        Timestamp _nearLastTradeTimestamp = Timestamp.MaxValue;
        Timestamp _farLastTradeTimestamp = Timestamp.MinValue;
        foreach (ref readonly LegHeader legHeader in leggedHeader.Legs)
        {
            ref readonly InstrumentHeader legInstrumentHeader = ref GetInstrumentHeader(legHeader.InstrumentHeaderId).GetReadonlyRef();
            Timestamp lastTradeTimestamp = legInstrumentHeader.Definition.InstrumentType == InstrumentType.Future ? legInstrumentHeader.AsFuture().Future.LastTradeTimestamp : Timestamp.MinValue;
            _nearLastTradeTimestamp = Timestamp.Min(lastTradeTimestamp, _nearLastTradeTimestamp);
            _farLastTradeTimestamp = Timestamp.Max(lastTradeTimestamp, _farLastTradeTimestamp);
        }

        // Step 2: at or after the product's last one
        SpreadExpiry spreadExpiry = new(_nearLastTradeTimestamp, _farLastTradeTimestamp);
        (String8 Exchange, String8 Root) product = (leggedHeader.Definition.Exchange, leggedHeader.Definition.Root);
        if (_lastSpreadExpiryByExchangeAndRoot.TryGetValue(product, out SpreadExpiry lastSpreadExpiry) && spreadExpiry.IsNearerThan(lastSpreadExpiry))
            throw new InvalidOperationException($"ServerContext.ThrowIfSpreadOutOfOrder: {leggedHeader.Symbology.Symbol}, whose legs last trade {spreadExpiry.NearLastTradeTimestamp} and {spreadExpiry.FarLastTradeTimestamp}, must not follow a spread of {product.Exchange} {product.Root} whose legs last trade {lastSpreadExpiry.NearLastTradeTimestamp} and {lastSpreadExpiry.FarLastTradeTimestamp}; sort a product's spreads nearest first before publishing them.");
        _lastSpreadExpiryByExchangeAndRoot[product] = spreadExpiry;
    }

    public int AllocateInstrument(int instrumentHeaderId)
    {
        ref SharedArrayEntry<ServerHeader> serverHeaderEntry = ref ServerHeader;
        ref ServerHeader serverHeader = ref serverHeaderEntry.GetRef();
        ref InstrumentHeader instrumentHeader = ref GetInstrumentHeader(instrumentHeaderId).GetRef();

        int instrumentId = instrumentHeader.State.InstrumentId;
        if (instrumentId >= 0 && GetInstrumentHeaderIdByInstrumentId(instrumentId).GetReadonlyRef() == instrumentHeaderId)
        {
            return instrumentId;
        }

        if (serverHeader.InstrumentIdsCount >= serverHeader.InstrumentIdsCapacity)
            throw new InvalidOperationException($"ServerContext.AllocateInstrument: instrument {serverHeader.InstrumentIdsCount}, must be below {serverHeader.InstrumentIdsCapacity}; raise ServerHeader.InstrumentIdsCapacity and restart the server");
        // The server refuses an instrument it cannot price. Why before the lock: a throw past AcquireLock leaves the ServerHeader row odd for every reader
        ThrowIfExchangeRateIsNotValid(instrumentHeader.Definition.Currency, GetExchangeRate(instrumentHeader.Definition.Currency).GetReadonlyRef());
        ThrowIfNotPriceable(in instrumentHeader);
        instrumentId = serverHeader.InstrumentIdsCount;
        int productGroupId = AllocateProductGroupId(in instrumentHeader);

        serverHeaderEntry.AcquireLock();

        _marketsByPrice[instrumentId].Write(new MarketByPrice64());
        _clientIdsByInstrumentId[instrumentId].Write(new Bitset64());
        _instrumentHeaderIdByInstrumentId[instrumentId].Write(instrumentHeaderId);
        _serverPositionIdByInstrumentId[instrumentId].Write(-1);

        instrumentHeader.State.ProductGroupId = (short)productGroupId;   // Why it fits: ProductGroupsCapacity is 1,024
        instrumentHeader.State.InstrumentId = instrumentId;
        serverHeader.InstrumentIdsCount = instrumentId + 1;

        serverHeaderEntry.ReleaseLock();

        return instrumentId;
    }

    // Returns the message-efficiency row of this instrument's product group, claiming the first empty row and loading the group's
    // file into it on the group's first instrument. Admin thread, at allocation only.
    private int AllocateProductGroupId(in InstrumentHeader instrumentHeader)
    {
        // Step 1: an instrument of a group already claimed shares its row
        String8 productGroupRoot = instrumentHeader.Definition.ProductGroupRoot;
        if (productGroupRoot == "")
            throw new InvalidOperationException($"ServerContext.AllocateProductGroupId: instrument header {instrumentHeader.State.InstrumentHeaderId} ({instrumentHeader.Definition.Root}) has no ProductGroupRoot, must have one; the feed or simulator that builds the header sets it");
        int productGroupCount = _messageEfficiency.Capacity;
        int productGroupId = 0;
        for (; productGroupId < productGroupCount && !_messageEfficiency[productGroupId].IsEmpty(); productGroupId++)
        {
            if (_messageEfficiency[productGroupId].GetReadonlyRef().ProductGroupRoot == productGroupRoot)
                return productGroupId;
        }
        if (productGroupId == productGroupCount)
            throw new InvalidOperationException($"ServerContext.AllocateProductGroupId: {productGroupRoot} needs a row, but all {productGroupCount} are taken; raise ServerHeader.ProductGroupsCapacity and restart the server");

        // Step 2: the group's first instrument claims the next row and loads the group's last day from its file
        string? messageEfficiencyLine = Tools.Tools.ReadLastLine(GetMessageEfficiencyFilePath(DirectoryPath, productGroupRoot.ToString()).ToString());
        MessageEfficiency messageEfficiency = messageEfficiencyLine != null ? Json.Deserialize<MessageEfficiency>(messageEfficiencyLine) : Clock.Mode == ClockMode.Simulation ? MessageEfficiency.GetMaxLimits(productGroupRoot) : MessageEfficiency.GetMinLimits(productGroupRoot);
        if (Clock.Mode == ClockMode.Simulation)
            messageEfficiency.TradeDate = DateTime.MinValue;
        messageEfficiency.ProductGroupRoot = productGroupRoot;
        messageEfficiency.ProductGroupId = productGroupId;
        messageEfficiency.Reset(Session.CME.ConvertToLocal(Clock.Now));
        _messageEfficiency.GetEntry(productGroupId).Write(in messageEfficiency);
        return productGroupId;
    }

    // A position row as its file last left it (an empty one without a file): what it holds and has made, not which position it was.
    private static PositionHeader ReadPositionHeader(string directoryPath, string symbol)
    {
        string? positionLine = Tools.Tools.ReadLastLine(GetPositionFilePath(directoryPath, symbol).ToString());
        return positionLine != null ? Json.Deserialize<PositionHeader>(positionLine) : new PositionHeader();
    }

    // The next id of a pool, or the one the week's file names; throws when the pool is full.
    private static int GetNewPositionId(int positionId, int positionsCount, int positionsCapacity, string poolName)
    {
        int newPositionId = positionId >= 0 ? positionId : positionsCount;
        if (newPositionId >= Math.Min(positionsCapacity, OrderIdAllocator.MaxPositionsCapacity))
            throw new InvalidOperationException($"ServerContext.GetNewPositionId: {poolName} position {newPositionId}, must be below {positionsCapacity}; raise ServerHeader.{poolName}PositionsCapacity and restart the server");
        return newPositionId;
    }

    // The positions of a spread's legs in one book, in its instrument's leg order; zeros for an outright. The server allocates them before
    // the spread's, so a missing one is a caller's mistake.
    private Array6<int> GetLegPositionIds(int strategyId, int instrumentId)
    {
        Array6<int> legPositionIds = default;
        ref InstrumentHeader instrumentHeader = ref GetInstrumentHeaderByInstrumentId(instrumentId).GetRef();
        if (instrumentHeader.Definition.InstrumentType != InstrumentType.Spread)
            return legPositionIds;
        ReadOnlySpan<LegHeader> legHeaders = instrumentHeader.AsLegged().Legs;
        for (int legIndex = 0; legIndex < legHeaders.Length; legIndex++)
        {
            int legInstrumentId = GetInstrumentId(legHeaders[legIndex].InstrumentHeaderId);
            int legPositionId = GetPositionId(legInstrumentId);   // the server's own
            if (strategyId != OrderIdAllocator.ServerStrategyId)
                TryGetStrategyPositionId(strategyId, legInstrumentId, out legPositionId);
            if (legPositionId < 0)
                throw new InvalidOperationException($"ServerContext.GetLegPositionIds: leg {legIndex} (instrument {legInstrumentId}) of spread {instrumentId}, must have a position before the spread does; allocate a spread's legs first");
            legPositionIds[legIndex] = legPositionId;
        }
        return legPositionIds;
    }

    // The status a position's row holds: this one for an outright; for a spread, which has no switch of its own, the strictest of its legs' in the same book.
    private AlgoStatus GetRowAlgoStatus(in PositionHeader positionHeader, AlgoStatus outrightAlgoStatus)
    {
        Instrument instrument = GetInstrument(positionHeader.InstrumentId);
        if (!instrument.IsLegged)
            return outrightAlgoStatus;
        bool isServerPosition = positionHeader.StrategyPositionId < 0;
        AlgoStatus _algoStatus = AlgoStatus.Live;
        for (int legIndex = 0; legIndex < instrument.Legs.Length; legIndex++)
        {
            int legPositionId = positionHeader.LegPositionIds[legIndex];
            ref SharedArrayEntry<PositionHeader> legPositionEntry = ref isServerPosition ? ref GetServerPositionHeader(legPositionId) : ref GetStrategyPositionHeader(legPositionId);
            _algoStatus = legPositionEntry.GetReadonlyRef().AlgoStatus.GetStricter(_algoStatus);
        }
        return _algoStatus;
    }

    // Writes a position's status, a spread's from its legs' whatever is asked; true when it changed. Why the legs are read under the lock: the
    // admin thread making a spread and a click on its leg may race, and whoever writes last must have read the leg last.
    public bool TrySetAlgoStatus(OrderId orderId, AlgoStatus outrightAlgoStatus)
    {
        ref SharedArrayEntry<PositionHeader> positionEntry = ref GetPositionHeader(orderId);
        ref PositionHeader positionHeader = ref positionEntry.GetRef();
        positionEntry.AcquireLock();
        AlgoStatus algoStatus = GetRowAlgoStatus(in positionHeader, outrightAlgoStatus);
        bool isChanged = positionHeader.AlgoStatus != algoStatus;
        if (isChanged)
        {
            Timestamp now = Clock.Now;
            positionHeader.ExchangeTimestamp = now;
            positionHeader.NicTimestamp = now;
            positionHeader.AlgoStatus = algoStatus;
        }
        positionEntry.ReleaseLock();
        return isChanged;
    }

    // The server's own position in an instrument, made when the first strategy or server workspace takes one: the firm's risk limit and
    // the server's position row from its files, and its working-risk row. Once per instrument; an instrument that is only read has none.
    // Returns its ServerPositionId; serverPositionId asks for one (the week's file's), -1 for the next. Admin thread.
    public int AllocateServerPosition(int instrumentId, int serverPositionId = -1)
    {
        // Step 1: made already: the live row is fresher than its file
        int existingPositionId = GetPositionId(instrumentId);
        if (existingPositionId >= 0)
            return existingPositionId;

        // Step 2: the row, from its file; which position it is, from here
        string symbol = GetInstrumentHeaderByInstrumentId(instrumentId).GetReadonlyRef().Symbology.Symbol;
        int newPositionId = GetNewPositionId(serverPositionId, ServerHeader.GetReadonlyRef().ServerPositionsCount, ServerHeader.GetReadonlyRef().ServerPositionsCapacity, "Server");
        PositionHeader positionHeader = ReadPositionHeader(DirectoryPath, symbol);
        positionHeader.StrategyPositionId = -1;
        positionHeader.ServerPositionId = newPositionId;
        positionHeader.InstrumentId = instrumentId;
        positionHeader.StrategyId = OrderIdAllocator.ServerStrategyId;
        positionHeader.OrderRowStart = 0;
        positionHeader.OrderRowCount = 0;
        positionHeader.LegPositionIds = GetLegPositionIds(OrderIdAllocator.ServerStrategyId, instrumentId);
        // Why whatever the file says: the master switch is a kill switch, Live at every start until a server workspace stops it
        positionHeader.AlgoStatus = GetRowAlgoStatus(in positionHeader, AlgoStatus.Live);

        // Step 3: its rows, then the count and the instrument's entry, so whoever finds the position finds them written
        _serverRiskLimits.GetEntry(newPositionId).Write(RiskLimit.FromFile(GetRiskLimitsFilePath(DirectoryPath, symbol).ToString(), instrumentId));
        _serverRiskLimitRequests.GetEntry(newPositionId).Write(new RiskLimitRequest());
        _serverWorkingRisks.GetEntry(newPositionId).Write(new WorkingRisk { Position = positionHeader.Quantity });
        _serverPositionHeaders.GetEntry(newPositionId).Write(in positionHeader);
        SetServerHeaderCount(ref ServerHeader.GetRef().ServerPositionsCount, newPositionId + 1);
        _serverPositionIdByInstrumentId.GetEntry(instrumentId).Write(in newPositionId);
        if (GetInstrument(instrumentId).IsLegged)
            TrySetAlgoStatus(new OrderId { PositionId = newPositionId, IsServerPosition = true }, AlgoStatus.Live);   // Why again: a click on a leg before the count above did not find this row
        return newPositionId;
    }

    // Moves one of the ServerHeader's row counts up, under its lock. Admin thread, the counts' only writer.
    private void SetServerHeaderCount(ref int rowsCount, int newRowsCount)
    {
        ServerHeader.AcquireLock();
        Volatile.Write(ref rowsCount, Math.Max(newRowsCount, rowsCount));
        ServerHeader.ReleaseLock();
    }

    // A strategy's position in an instrument it reads: its position row from its file, its working-risk and risk-limit rows and its block
    // of order rows. Once per strategy and instrument; asked again it returns the one there is. The block is the strategy's own first
    // ask's and then fixed for the week: a position the server loaded by itself (0 rows asked) has none until then. Returns its
    // StrategyPositionId. allocatePosition says whose, where and how many order rows, and, from the week's file, which ids. Admin thread.
    public int AllocateStrategyPosition(in AllocatePosition allocatePosition)
    {
        // Step 1: made already: the live row is fresher than its file and may be mid-fill on the CoreGroup thread
        int strategyId = allocatePosition.StrategyId;
        int instrumentId = allocatePosition.InstrumentId;
        if (TryGetStrategyPositionId(strategyId, instrumentId, out int existingPositionId))
        {
            ref PositionHeader existingPositionHeader = ref GetStrategyPositionHeader(existingPositionId).GetRef();
            if (existingPositionHeader.OrderRowCount == 0 && allocatePosition.OrderRowCount > 0)
            {
                // Why the start first: a reader that sees a count reads the rows it names
                Volatile.Write(ref existingPositionHeader.OrderRowStart, AllocateOrderRows(in allocatePosition));
                Volatile.Write(ref existingPositionHeader.OrderRowCount, (byte)allocatePosition.OrderRowCount);
            }
            return existingPositionId;
        }

        // Step 2: the server's own position in the instrument, which every fill of this one moves too
        int serverPositionId = AllocateServerPosition(instrumentId, allocatePosition.ServerPositionId);

        // Step 3: the row, from its file; which position it is, from here
        string symbol = GetInstrumentHeaderByInstrumentId(instrumentId).GetReadonlyRef().Symbology.Symbol;
        string clientName = GetClientName(strategyId);
        ref readonly ServerHeader serverHeader = ref ServerHeader.GetReadonlyRef();
        int newPositionId = GetNewPositionId(allocatePosition.StrategyPositionId, serverHeader.StrategyPositionsCount, serverHeader.StrategyPositionsCapacity, "Strategy");
        PositionHeader positionHeader = ReadPositionHeader(clientName, symbol);
        positionHeader.StrategyPositionId = newPositionId;
        positionHeader.ServerPositionId = serverPositionId;
        positionHeader.InstrumentId = instrumentId;
        positionHeader.StrategyId = (byte)strategyId;
        positionHeader.OrderRowStart = AllocateOrderRows(in allocatePosition);
        positionHeader.OrderRowCount = (byte)allocatePosition.OrderRowCount;
        positionHeader.LegPositionIds = GetLegPositionIds(strategyId, instrumentId);
        positionHeader.AlgoStatus = GetRowAlgoStatus(in positionHeader, AdmittedAlgoStatus);

        // Step 4: its rows, then the count, so whoever finds the position finds them written
        // Why the server seeds its exposure too: the row is then readable (a remote desk's Risk Limits) before the strategy first runs; the strategy reseeds it at its start
        _strategyWorkingRisks.GetEntry(newPositionId).Write(new WorkingRisk { Position = positionHeader.Quantity });
        _strategyRiskLimits.GetEntry(newPositionId).Write(RiskLimit.FromFile(GetRiskLimitsFilePath(clientName, symbol).ToString(), instrumentId));
        _positionOrderTargets.GetEntry(newPositionId).Write(new PositionOrderTarget());
        _positionOrderStates.GetEntry(newPositionId).Write(new PositionOrderState());
        _algoStates.GetEntry(newPositionId).Write(new AlgoState());
        _strategyPositionHeaders.GetEntry(newPositionId).Write(in positionHeader);
        SetServerHeaderCount(ref ServerHeader.GetRef().StrategyPositionsCount, newPositionId + 1);
        if (GetInstrument(instrumentId).IsLegged)
            TrySetAlgoStatus(new OrderId { PositionId = newPositionId }, AdmittedAlgoStatus);   // Why again: as for the server's position
        return newPositionId;
    }

    // Hands out a position's block of order rows: the one the week's file names, or the next after every block handed out. Returns its
    // first row, 0 for a block of none. Admin thread.
    private int AllocateOrderRows(in AllocatePosition allocatePosition)
    {
        int orderRowCount = allocatePosition.OrderRowCount;
        if (orderRowCount == 0)
            return 0;
        ref readonly ServerHeader serverHeader = ref ServerHeader.GetReadonlyRef();
        int orderRowStart = allocatePosition.OrderRowStart >= 0 ? allocatePosition.OrderRowStart : serverHeader.AlgoOrderRowsCount;
        if ((uint)orderRowCount > OrderIdAllocator.MaxOrdersPerPosition)
            throw new ArgumentOutOfRangeException(nameof(allocatePosition), $"ServerContext.AllocateOrderRows: {orderRowCount} order rows, must be at most {OrderIdAllocator.MaxOrdersPerPosition}; ask Client.GetPosition for a number in that range");
        if (orderRowStart + orderRowCount > serverHeader.AlgoOrderRowsCapacity)
            throw new InvalidOperationException($"ServerContext.AllocateOrderRows: order rows {orderRowStart} to {orderRowStart + orderRowCount - 1}, must be below {serverHeader.AlgoOrderRowsCapacity}; raise ServerHeader.AlgoOrderRowsCapacity and restart the server");
        SetServerHeaderCount(ref ServerHeader.GetRef().AlgoOrderRowsCount, orderRowStart + orderRowCount);
        return orderRowStart;
    }

    // A backtest has no operator to start its algos, and the RiskLayer refuses a stopped algo with AlgoIsStopped. Realtime is forced
    // Stopped rather than left to whatever a restored row said: a persisted Live would otherwise re-arm a strategy with nobody asking
    // for it. Enabling a strategy in production is a deliberate human act.
    private static AlgoStatus AdmittedAlgoStatus => Clock.Mode == ClockMode.Simulation ? AlgoStatus.Live : AlgoStatus.Stopped;

    // A strategy about to be admitted again starts as a new one does: on every position it holds, its algo's switch, behaviours and
    // position order start over; its quantity, price and profit stay. Called with no process behind the name and none of its orders
    // working, on the listen thread. Why under each row's lock: the CoreGroup thread may be booking a manual order's fill or a user's click.
    public void ResetStrategyPositions(int strategyId)
    {
        int strategyPositionsCount = ServerHeader.GetReadonlyRef().StrategyPositionsCount;
        for (int strategyPositionId = 0; strategyPositionId < strategyPositionsCount; strategyPositionId++)
        {
            ref SharedArrayEntry<PositionHeader> positionHeaderEntry = ref GetStrategyPositionHeader(strategyPositionId);
            if (!positionHeaderEntry.GetReadonlyRef().IsAllocated || positionHeaderEntry.GetReadonlyRef().StrategyId != strategyId)
                continue;
            positionHeaderEntry.AcquireLock();
            positionHeaderEntry.GetRef().AlgoStatus = AdmittedAlgoStatus;
            positionHeaderEntry.ReleaseLock();
            ref SharedArrayEntry<PositionOrderTarget> positionOrderTargetEntry = ref GetPositionOrderTarget(strategyPositionId);
            positionOrderTargetEntry.AcquireLock();
            positionOrderTargetEntry.GetRef() = new PositionOrderTarget();
            positionOrderTargetEntry.ReleaseLock();
            // Why RecoveryWrite: the strategy wrote these two and may have died mid-write
            GetPositionOrderState(strategyPositionId).RecoveryWrite(new PositionOrderState());
            GetAlgoState(strategyPositionId).RecoveryWrite(new AlgoState());
        }
    }

    // The client reads the instrument: it joins the instrument's clients. No position: that is asked for apart.
    public void AllocateInstrument(int clientId, int instrumentId)
    {
        ThrowIfInstrumentIdOutOfRange(instrumentId);
        ref SharedArrayEntry<Bitset64> clientIdsEntry = ref _clientIdsByInstrumentId.GetEntry(instrumentId);
        clientIdsEntry.AcquireLock();
        clientIdsEntry.GetRef().Set(clientId);
        clientIdsEntry.ReleaseLock();
    }


    // Full state dump for debugging: every entry of every shared structure, zeroed slots included.
    // Reads are unsynchronised — a torn row under concurrent writes is acceptable here; the printed
    // seq tells you (odd = write in progress at read time).
    public void PrintDebug()
    {
        ref SharedArrayEntry<ServerHeader> serverHeaderEntry = ref ServerHeader;
        ServerHeader serverHeader = serverHeaderEntry.GetReadonlyRef();

        Console.WriteLine($"===== {GetType().Name}.PrintDebug({ServerName}) =====");
        Console.WriteLine($"DirectoryPath: {DirectoryPath}, ServerAccess: {ServerAccess}, ClientAccess: {ClientAccess}, SharedArrays: {SharedArraysCount}");
        Console.WriteLine();
        Console.WriteLine($"--- ServerHeader letterbox seq={serverHeaderEntry.GetSeq()} ---");
        Console.WriteLine(serverHeader.ToString());

        PrintSharedArray(_clientSocketHeaders, "ClientSocketHeaders [clientId]", _clientSocketHeaders.Capacity);
        PrintSharedArray(_clientIdsByInstrumentId, "ClientIdsByInstrumentId [instrumentId]", serverHeader.InstrumentIdsCount);
        PrintSharedArray(_instrumentHeaderIdByInstrumentId, "InstrumentHeaderIdByInstrumentId [instrumentId]", serverHeader.InstrumentIdsCount);
        PrintSharedArray(_serverPositionIdByInstrumentId, "ServerPositionIdByInstrumentId [instrumentId]", serverHeader.InstrumentIdsCount);

        // Custom loop: InstrumentHeader has no JSON ToString, and Symbology throws on anything
        // but Future/Spread (Forex symbology is not implemented), so print raw fields + guarded symbol.
        Console.WriteLine();
        Console.WriteLine($"--- InstrumentHeaders [instrumentHeaderId] x {serverHeader.InstrumentsCount} ---");
        for (int i = 0; i < serverHeader.InstrumentsCount; i++)
        {
            ref SharedArrayEntry<InstrumentHeader> entry = ref _instrumentHeaders.GetEntry(i);
            ref readonly InstrumentHeader instrumentHeader = ref entry.GetReadonlyRef();
            string symbol = instrumentHeader.Definition.InstrumentType == InstrumentType.Future || instrumentHeader.Definition.InstrumentType == InstrumentType.Spread ? instrumentHeader.Symbology.Symbol : "-";
            Console.WriteLine($"[{i}] seq={entry.GetSeq()} type={instrumentHeader.Definition.InstrumentType} symbol={symbol} instrumentId={instrumentHeader.State.InstrumentId} exchangeInstrumentId={instrumentHeader.Definition.ExchangeInstrumentId} coreGroupId={instrumentHeader.State.CoreGroupId} tradingStatus={instrumentHeader.State.TradingStatus} tickSize={instrumentHeader.State.TickSize}");
        }

        PrintSharedArray(_serverRiskLimits, "ServerRiskLimits [serverPositionId]", serverHeader.ServerPositionsCount);
        PrintSharedArray(_serverRiskLimitRequests, "ServerRiskLimitRequests [serverPositionId]", serverHeader.ServerPositionsCount);
        PrintSharedArray(_serverWorkingRisks, "ServerWorkingRisks [serverPositionId]", serverHeader.ServerPositionsCount);
        PrintSharedArray(_serverPositionHeaders, "ServerPositionHeaders [serverPositionId]", serverHeader.ServerPositionsCount);

        PrintSharedArray(_strategyPositionHeaders, "StrategyPositionHeaders [strategyPositionId]", serverHeader.StrategyPositionsCount);
        PrintSharedArray(_strategyRiskLimits, "StrategyRiskLimits [strategyPositionId]", serverHeader.StrategyPositionsCount);
        PrintSharedArray(_strategyWorkingRisks, "StrategyWorkingRisks [strategyPositionId]", serverHeader.StrategyPositionsCount);

        // An order's risk row lives in its process's RiskLayer, not in shared memory
        PrintSharedArray(_manualOrderTargets, "ManualOrderTargets [clientId * 64 + slot]", _manualOrderTargets.Capacity);
        PrintSharedArray(_manualOrderStates, "ManualOrderStates [clientId * 64 + slot]", _manualOrderStates.Capacity);
        PrintSharedArray(_algoOrderTargets, "AlgoOrderTargets [orderRowStart + slot]", serverHeader.AlgoOrderRowsCount);
        PrintSharedArray(_algoOrderStates, "AlgoOrderStates [orderRowStart + slot]", serverHeader.AlgoOrderRowsCount);

        PrintSharedArray(_marketsByPrice, "MarketsByPrice [instrumentId]", serverHeader.InstrumentIdsCount);
        PrintSharedArray(_messageEfficiency, "MessageEfficiency [productGroupId]", _messageEfficiency.Capacity);
        PrintSharedArray(_rateLimits, "RateLimits [coreGroupId]", _rateLimits.Capacity);
        PrintSharedArray(_coreGroups, "CoreGroups [coreGroupId]", _coreGroups.Capacity);
    }

    private static void PrintSharedArray<T>(SharedArray<T> sharedArray, string title, int rowsCount) where T : unmanaged
    {
        Console.WriteLine();
        Console.WriteLine($"--- {title} x {rowsCount} ---");
        for (int rowIndex = 0; rowIndex < rowsCount; rowIndex++)
        {
            ref SharedArrayEntry<T> entry = ref sharedArray.GetEntry(rowIndex);
            Console.WriteLine($"[{rowIndex}] seq={entry.GetSeq()} {entry.GetReadonlyRef()}");
        }
    }

    // The header's symbol strings, computed once. Why cached: building them in a grid binding froze grids of thousands of spreads.
    public SymbolStrings GetSymbolStrings(int instrumentHeaderId)
    {
        SymbolStrings?[] symbolStrings = _symbolStrings ??= new SymbolStrings?[ServerHeader.GetReadonlyRef().InstrumentsCapacity];
        if ((uint)instrumentHeaderId >= (uint)symbolStrings.Length)
            return NewSymbolStrings(instrumentHeaderId);
        return symbolStrings[instrumentHeaderId] ??= NewSymbolStrings(instrumentHeaderId);   // a race computes the same value twice: benign
    }

    // Startup-only reverse lookup for Server.LoadPositions: a position file is named after its instrument's symbol.
    // Returns -1 when no listed instrument has that symbol, so the caller can report it.
    public int GetInstrumentHeaderIdBySymbol(string symbol)
    {
        int instrumentsCount = ServerHeader.GetReadonlyRef().InstrumentsCount;
        for (int instrumentHeaderId = 0; instrumentHeaderId < instrumentsCount; instrumentHeaderId++)
        {
            if (GetSymbolStrings(instrumentHeaderId).Symbol == symbol)
                return instrumentHeaderId;
        }
        return -1;
    }

    // Computes every written header's strings off-thread, so a grid opens against a warm cache. A GUI calls it when it connects.
    public void WarmSymbolStrings() => System.Threading.Tasks.Task.Run(() =>
    {
        int instrumentsCount = ServerHeader.GetReadonlyRef().InstrumentsCount;
        for (int instrumentHeaderId = 0; instrumentHeaderId < instrumentsCount; instrumentHeaderId++)
            _ = GetSymbolStrings(instrumentHeaderId);
    });

    private SymbolStrings NewSymbolStrings(int instrumentHeaderId)
    {
        try
        {
            Symbology symbology = GetInstrumentHeader(instrumentHeaderId).Read().Symbology;
            return new SymbolStrings(symbology.Symbol, symbology.ShortSymbol);
        }
        catch
        {
            return s_unknownSymbolStrings;   // Why: an instrument type with no Symbology (or an unwritten header) must never take down a widget
        }
    }

    public override void Dispose()
    {
        // Why: a test that starts another server in this process takes the leg lookup over, never keeping a pointer into unmapped memory
        if (LeggedHeader.GetLegHeader?.Target == this)
            LeggedHeader.GetLegHeader = null;
        base.Dispose();
    }
}

// --- Enumerables ---

public readonly struct PositionEnumerable
{
    private readonly Context _context;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public PositionEnumerable(Context context)
    {
        _context = context;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public PositionEnumerator GetEnumerator()
    {
        return new PositionEnumerator(_context);
    }
}
public struct PositionEnumerator
{
    private readonly Context _context;
    private InstrumentIdEnumerator _instrumentIds;

    public Position Current { get; private set; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal PositionEnumerator(Context context)
    {
        _context = context;
        _instrumentIds = context.PositionInstrumentIds.GetEnumerator();
        Current = default!;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool MoveNext()
    {
        bool hasPosition = _instrumentIds.MoveNext();
        Current = hasPosition ? _context.GetPosition(_instrumentIds.Current) : default!;
        return hasPosition;
    }
}

/// The ids of the instruments a context reads, or of those it holds a position in: walked in id order, or asked about one. A view of the
/// shared rows, read as it is used, so it sees an instrument allocated since. Cold path: one row read per instrument in use.
public readonly struct InstrumentIdEnumerable(Context context, bool isPositionRequired)
{
    public bool this[int instrumentId] => isPositionRequired ? context.HasPosition(instrumentId) : context.HasInstrument(instrumentId);

    public InstrumentIdEnumerator GetEnumerator() => new(this, context.ServerHeader.GetReadonlyRef().InstrumentIdsCount);
}

public struct InstrumentIdEnumerator(InstrumentIdEnumerable instrumentIds, int instrumentIdsCount)
{
    public int Current { get; private set; } = -1;

    public bool MoveNext()
    {
        while (++Current < instrumentIdsCount)
        {
            if (instrumentIds[Current])
                return true;
        }
        return false;
    }
}

public readonly struct MessageEfficiencyEnumerable
{
    private readonly SharedArray<MessageEfficiency> _messageEfficiency;
    private readonly int _maxProductGroupId;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public MessageEfficiencyEnumerable(SharedArray<MessageEfficiency> messageEfficiency, int maxProductGroupId)
    {
        _messageEfficiency = messageEfficiency;
        _maxProductGroupId = maxProductGroupId;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public MessageEfficiencyEnumerator GetEnumerator()
    {
        return new MessageEfficiencyEnumerator(_messageEfficiency, _maxProductGroupId);
    }
}

public struct MessageEfficiencyEnumerator
{
    private readonly SharedArray<MessageEfficiency> _messageEfficiency;
    private readonly int _maxProductGroupId;
    private int _productGroupId;

    public MessageEfficiency Current { get; private set; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal MessageEfficiencyEnumerator(SharedArray<MessageEfficiency> messageEfficiency, int maxProductGroupId)
    {
        _messageEfficiency = messageEfficiency;
        _maxProductGroupId = maxProductGroupId;
        _productGroupId = 0;
        Current = default!;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool MoveNext()
    {
        // ProductGroups are allocated densely from 0; stop at the first empty slot.
        if (_productGroupId >= _maxProductGroupId || _messageEfficiency[_productGroupId].IsEmpty())
        {
            Current = default!;
            return false;
        }

        Current = _messageEfficiency[_productGroupId].Read();
        _productGroupId++;
        return true;
    }
}

public readonly struct CoreGroupEnumerable
{
    private readonly SharedArray<CoreGroup> _coreGroups;
    private readonly Bitset64 _coreGroupIds;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public CoreGroupEnumerable(SharedArray<CoreGroup> coreGroups, Bitset64 coreGroupIds)
    {
        _coreGroups = coreGroups;
        _coreGroupIds = coreGroupIds;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public CoreGroupEnumerator GetEnumerator()
    {
        return new CoreGroupEnumerator(_coreGroups, _coreGroupIds);
    }
}

public struct CoreGroupEnumerator
{
    private readonly SharedArray<CoreGroup> _coreGroups;
    private Bitset64 _coreGroupIds;

    public CoreGroup Current { get; private set; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal CoreGroupEnumerator(SharedArray<CoreGroup> coreGroups, Bitset64 coreGroupIds)
    {
        _coreGroups = coreGroups;
        _coreGroupIds = coreGroupIds;
        Current = default!;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool MoveNext()
    {
        // CoreGroups are not dense: walk the set bits, one row each, skipping any the server has not allocated.
        while (!_coreGroupIds.IsEmpty)
        {
            int coreGroupId = _coreGroupIds.LowestSet;
            _coreGroupIds.Clear(coreGroupId);
            if (_coreGroups[coreGroupId].IsEmpty())
                continue;
            Current = _coreGroups[coreGroupId].Read();
            return true;
        }

        Current = default!;
        return false;
    }
}

public readonly struct RateLimitEnumerable
{
    private readonly SharedArray<RollingRateLimit> _rateLimits;
    private readonly Bitset64 _coreGroupIds;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public RateLimitEnumerable(SharedArray<RollingRateLimit> rateLimits, Bitset64 coreGroupIds)
    {
        _rateLimits = rateLimits;
        _coreGroupIds = coreGroupIds;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public RateLimitEnumerator GetEnumerator()
    {
        return new RateLimitEnumerator(_rateLimits, _coreGroupIds);
    }
}

public struct RateLimitEnumerator
{
    private readonly SharedArray<RollingRateLimit> _rateLimits;
    private Bitset64 _coreGroupIds;

    public RollingRateLimit Current { get; private set; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal RateLimitEnumerator(SharedArray<RollingRateLimit> rateLimits, Bitset64 coreGroupIds)
    {
        _rateLimits = rateLimits;
        _coreGroupIds = coreGroupIds;
        Current = default!;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool MoveNext()
    {
        // CoreGroups are not dense: walk the set bits, one row each, skipping any the server has not written.
        while (!_coreGroupIds.IsEmpty)
        {
            int coreGroupId = _coreGroupIds.LowestSet;
            _coreGroupIds.Clear(coreGroupId);
            if (_rateLimits[coreGroupId].IsEmpty())
                continue;
            Current = _rateLimits[coreGroupId].Read();
            return true;
        }

        Current = default!;
        return false;
    }
}

public readonly struct OrderEnumerable(Context context, int instrumentId, int strategyId, int inFlightClientId, bool isManualIncluded)
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public OrderEnumerator GetEnumerator() => new OrderEnumerator(context, instrumentId, strategyId, inFlightClientId, isManualIncluded);
}

/// Walks the working orders: the manual clients' rows first, then each governed strategy position's block of algo order rows.
public struct OrderEnumerator
{
    private readonly Context _context;
    private readonly int _instrumentId;
    private readonly int _strategyId;
    private readonly int _inFlightClientId;
    private readonly int _strategyPositionsCount;
    private bool _isManual;               // walking the manual rows
    private int _orderRow;                // the row last looked at, in the manual rows or the algo rows
    private int _lastOrderRow;            // the last of the block being walked
    private int _strategyPositionId;      // whose block that is

    public (OrderState State, OrderTarget Target) Current { get; private set; }

    internal OrderEnumerator(Context context, int instrumentId, int strategyId, int inFlightClientId, bool isManualIncluded)
    {
        _context = context;
        _instrumentId = instrumentId;
        _strategyId = strategyId;
        _inFlightClientId = inFlightClientId;
        _strategyPositionsCount = context.ServerHeader.GetReadonlyRef().StrategyPositionsCount;
        _isManual = isManualIncluded;
        _orderRow = -1;
        _lastOrderRow = isManualIncluded ? OrderIdAllocator.ManualOrderRowsCapacity - 1 : -1;
        _strategyPositionId = -1;
        Current = default;
    }

    // Moves to the next row: within the block, else to the first row of the next governed position's. False after the last.
    private bool MoveNextRow()
    {
        while (++_orderRow > _lastOrderRow)
        {
            if (++_strategyPositionId >= _strategyPositionsCount)
                return false;
            _isManual = false;
            ref readonly PositionHeader positionHeader = ref _context.GetStrategyPositionHeader(_strategyPositionId).GetReadonlyRef();
            bool isGoverned = positionHeader.IsAllocated && (_instrumentId == -1 || positionHeader.InstrumentId == _instrumentId) && (_strategyId == -1 || positionHeader.StrategyId == _strategyId);
            _orderRow = isGoverned ? positionHeader.OrderRowStart - 1 : -1;
            _lastOrderRow = isGoverned ? _orderRow + positionHeader.OrderRowCount : -1;
        }
        return true;
    }

    public bool MoveNext()
    {
    NextOrderRow:
        while (MoveNextRow())
        {
            ref SharedArrayEntry<OrderTarget> targetEntry = ref _isManual ? ref _context.GetManualOrderTarget(_orderRow) : ref _context.GetAlgoOrderTarget(_orderRow);

            // Why: by the target row: a Create the server has not answered yet has no state row in a fresh slot
            if (targetEntry.IsEmpty())
            {
                continue;
            }

            ref SharedArrayEntry<OrderState> stateEntry = ref _isManual ? ref _context.GetManualOrderState(_orderRow) : ref _context.GetAlgoOrderState(_orderRow);

            ref readonly OrderState state = ref stateEntry.GetReadonlyRef();
            ref readonly OrderTarget target = ref targetEntry.GetReadonlyRef();

            ulong stateSeq0, stateSeq1;
            ulong targetSeq0, targetSeq1;

            do
            {
                stateSeq0 = stateEntry.GetSeq();
                targetSeq0 = targetEntry.GetSeq();

                // Why: skipped this walk, not retried: a live writer finishes in nanoseconds, but a row a dead client left mid-write would spin this forever
                if (Protocol.IsWriteInProgress(stateSeq0) || Protocol.IsWriteInProgress(targetSeq0))
                {
                    goto NextOrderRow;
                }

                // Why GetInstrumentId for a manual row only: an algo row's position was checked with its block
                OrderId orderId = target.OrderHeader.OrderId;
                bool isGoverned = !_isManual || ((_instrumentId == -1 || _context.GetInstrumentId(orderId) == _instrumentId) && (_strategyId == -1 || _context.GetStrategyId(orderId) == _strategyId));
                if (orderId == 0 || !isGoverned)
                {
                    goto NextOrderRow;
                }

                // Why: until the server's row is about this order, the client's row says whether one is in flight
                bool isSameOrder = state.OrderHeader.OrderId == orderId;
                // Why: another client's order is listed only once the server has it: a cancel from here could otherwise reach the
                // server ahead of that client's Create and be dropped; this GUI's own orders follow its channel, so they show from the click
                bool isDone = isSameOrder ? state.OrderStateStatus == OrderStateStatus.Done
                    : target.OrderTargetStatus != OrderStateStatus.Active || orderId.ClientId != _inFlightClientId;
                if (isDone)
                {
                    stateSeq1 = stateEntry.GetSeq();
                    targetSeq1 = targetEntry.GetSeq();

                    if (stateSeq0 != stateSeq1 || targetSeq0 != targetSeq1)
                    {
                        continue;
                    }

                    goto NextOrderRow;
                }

                if (isSameOrder)
                {
                    Current = (state, target);
                }
                else
                {
                    OrderState.NewInFlight(in target, out OrderState inFlightState);
                    Current = (inFlightState, target);
                }

                stateSeq1 = stateEntry.GetSeq();
                targetSeq1 = targetEntry.GetSeq();
            }
            while (stateSeq0 != stateSeq1 || targetSeq0 != targetSeq1);

            return true;
        }

        return false;
    }
}

public readonly struct InstrumentHeaderEnumerable
{
    private readonly Context _context;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public InstrumentHeaderEnumerable(Context context)
    {
        _context = context;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public InstrumentHeaderEnumerator GetEnumerator()
    {
        return new InstrumentHeaderEnumerator(_context);
    }
}

public struct InstrumentHeaderEnumerator
{
    private readonly Context _context;
    private int _instrumentHeaderId;
    private int _count;

    public InstrumentHeader Current { get; private set; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal InstrumentHeaderEnumerator(Context context)
    {
        _context = context;
        _count = context.ServerHeader.GetReadonlyRef().InstrumentsCount;
        _instrumentHeaderId = -1;
        Current = default;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool MoveNext()
    {
        while (++_instrumentHeaderId < _count)
        {
            Current = _context.GetInstrumentHeader(_instrumentHeaderId).GetReadonlyRef();
            return true;
        }
        return false;
    }
}

public readonly struct InstrumentEnumerable
{
    private readonly Context _context;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public InstrumentEnumerable(Context context)
    {
        _context = context;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public InstrumentEnumerator GetEnumerator()
    {
        return new InstrumentEnumerator(_context);
    }
}

public struct InstrumentEnumerator
{
    private readonly Context _context;
    private InstrumentIdEnumerator _instrumentIds;

    public Instrument Current { get; private set; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal InstrumentEnumerator(Context context)
    {
        _context = context;
        _instrumentIds = context.InstrumentIds.GetEnumerator();
        Current = default!;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool MoveNext()
    {
        bool hasInstrument = _instrumentIds.MoveNext();
        Current = hasInstrument ? _context.GetInstrument(_instrumentIds.Current) : default!;
        return hasInstrument;
    }
}

public class WorkspaceContext
{
    public Context Primary { get; }
    public IManualClient Manual { get; }

    public WorkspaceContext(Context primary, IManualClient manual)
    {
        Primary = primary ?? throw new ArgumentNullException(nameof(primary), $"WorkspaceContext.WorkspaceContext(), primary context cannot be null.");
        Manual = manual ?? throw new ArgumentNullException(nameof(manual), $"WorkspaceContext.WorkspaceContext(), manual client cannot be null.");
    }

    // A server workspace lists every client's orders; a strategy workspace every order booked to its strategy, whichever
    // client sent it: the algo, this GUI, a sibling GUI or a remote desk's (see Spec.md "Workspaces (GUIs)").
    public OrderEnumerable EnumerateOrders(int instrumentId = -1)
        => Primary.EnumerateOrders(instrumentId, (Primary as ClientContext)?.ClientId ?? -1, Manual.Context.ClientId);

    // The template order id of what this workspace sends on the instrument: by hand, by its manual client, booked to its principal's position.
    public OrderId NewOrderId(int instrumentId) => NewOrderId(Primary.NewOrderId(instrumentId));

    // The same for any position: a server workspace's transfer names strategies' positions.
    public OrderId NewOrderId(OrderId positionOrderId) => positionOrderId with { ClientId = Manual.Context.ClientId, IsManual = true };
}
//END_FILE HFT/Provider/Context.cs
