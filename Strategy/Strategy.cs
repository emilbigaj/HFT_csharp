
using Data;
using Execution;
using Provider;
using Socket;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Tools;
using Workspace;

namespace Strategy;

public abstract class Loggable
{
    public int Length { get; }
    public string FilePath { get; }
    public ClientSocket ClientSocket { get; private set; }
    private static SocketHeader s_socketHeader;

    public Loggable(FileSystemPath filePath, FileSystemPath loggingServerName, int length)
    {
        unsafe
        {
            if (filePath.Length > s_socketHeader.ClientName.Capacity)
                throw new ArgumentException($"Loggable FilePath: {filePath} is too long, must be <= {s_socketHeader.ClientName.Capacity} chars");
        }


        FilePath = filePath;
        Length = length;
        // Logging only needs to write out to Server, so ClientToServer > 0, ServerToClient = 0
        int[] logClientToServerLengths = new int[] { length };
        int[] logServerToClientLengths = new int[] { };

        ClientSocket = new ClientSocket(FilePath, loggingServerName, logClientToServerLengths, logServerToClientLengths);
    }
    public void Connect()
    {
        ClientSocket.Connect();
    }
}

public class LoggableManager
{
    public HashMap<string, Loggable> _loggables = new HashMap<string, Loggable>();
    public void OnLogging(Loggable logging)
    {
        if (!_loggables.TryAdd(logging.FilePath, logging))
            throw new ArgumentException($"Duplicate filePath {logging.FilePath}");
        logging.Connect();
    }
}

public class Series<T> : Loggable where T : unmanaged
{
    // Live, 64 KB in ordinary memory: a series writes a small record now and then, Logging reads every 100 ms, and a 2 MB huge page each used up the box's. A backtest
    // at full speed could lap that before Logging reads it (see Spec.md "Saved series")
    private static int RingLength => Clock.Mode == ClockMode.Realtime ? 64 * 1024 : Memory.HugePageLength;

    public T Value = default;
    public Series(FileSystemPath filePath, string loggingServerName) : base(filePath, loggingServerName, RingLength)
    {
    }
    public void Append(in T value)
    {
        Value = value;
        ClientSocket.Write(SocketChannel.Admin, in value);
    }
}

/// Says whether a future is one the caller wants; asked of every candidate before any is onboarded, so a rejected one never gets a row.
public delegate bool FutureSelector(in FutureDefinition future);

public class Strategy
{
    public void OpenWorkspace(string workspaceName)
    {
        string workspaceFilePath = Context.GetWorkspaceFilePath(DirectoryPath, workspaceName);

        FileSystemPath directoryPath = Path.GetDirectoryName(workspaceFilePath)!;
        if (!string.IsNullOrEmpty(directoryPath))
        {
            Directory.CreateDirectory(directoryPath);
        }


        WorkspaceRunner.RunOnBackgroundThread(Client.ServerName, Client.ClientName, Clock.Mode, workspaceFilePath);
    }

    /// A backtest's limits on this strategy's own row for the instrument, so TryTarget clips to them: without it the row is
    /// GetMaxLimits and nothing is clipped. maxFillsPerSession counts lots, buys and sells together. Live it does nothing, the
    /// row being read from <strategy>/RiskLimits at allocation. Call it after the instrument's position is got, whose allocation seeds the row. Startup.
    public void SetRiskLimit(Instrument instrument, int maxOrderQuantity, int maxPositionQuantity, int maxFillsPerSession = int.MaxValue)
    {
        // Step 1: live limits are the operator's, never the strategy's (see Spec.md "A backtest strategy sets its own limits")
        if (Clock.Mode == ClockMode.Realtime)
            return;

        // Step 2: the strategy's row, written in place before the clock starts, as the server's allocation wrote it
        ref SharedArrayEntry<RiskLimit> riskLimitEntry = ref Scenario.ServerSimulator!.ServerContext.GetRiskLimit(Client.Context.NewOrderId(instrument.InstrumentId));
        RiskLimit riskLimit = riskLimitEntry.GetReadonlyRef();
        riskLimit.MaxOrderQuantity = maxOrderQuantity;
        riskLimit.MaxPositionQuantity = maxPositionQuantity;
        riskLimit.MaxFillsPerSession = maxFillsPerSession;
        riskLimit.Timestamp = Clock.Now;
        riskLimitEntry.Write(in riskLimit);
    }

    public static FileSystemPath GetFactorFilePath<T>(FileSystemPath factorsDirectoryPath, string factorName)
    {
        return Path.Combine(factorsDirectoryPath, factorName + "." + typeof(T).Name.ToLower());
    }


    public LoggableManager LoggableManager { get; } = new LoggableManager();

    public HashMap<string, Position> Positions = new HashMap<string, Position>(32);
    public HashMap<Position, Markouts> MarkoutsByPosition = new HashMap<Position, Markouts>(32);   // one recorder per position, made when the position is first got

    /// The markout durations of this strategy's positions, strictly ascending; set it before the first GetPosition to change them.
    /// A negative one is before the fill: 20 microseconds is the tick-to-execution time at CME, so that book could still be acted on.
    public Duration[] MarkoutDurations { get; set; } =
    [
        Duration.FromMicroseconds(-20), Duration.Zero, Duration.FromMilliseconds(100), Duration.FromSeconds(1), Duration.FromSeconds(10),
        Duration.FromMinutes(1), Duration.FromMinutes(5), Duration.FromMinutes(10), Duration.FromMinutes(15),
    ];
    public FileSystemPath DirectoryPath => Client.Context.DirectoryPath;
    public FileSystemPath SeriesDirectoryPath => Client.Context.SeriesDirectoryPath;
    public FileSystemPath FactorsDirectoryPath => Path.Combine(Client.Context.DirectoryPath, "Factors");

    public string WorkspaceName { get; set; } = "default";
    public Client Client { get; }
    public Scenario Scenario { get; }

    public ClockMode Mode => Clock.Mode;

    /// A strategy on a client of its own, built in the directory given: its positions, fills, statistics and workspace are that client's.
    public Strategy(Scenario scenario, FileSystemPath clientDirectoryPath)
    {
        Scenario = scenario;
        Client = scenario.NewClient(clientDirectoryPath);
        InitDirectories();

    }

    private string[] _subDirectories = new string[] { "Factors", "Series", "Fills", "Positions", "Markouts" };
    private void InitDirectories()
    {
        foreach (string subDirectory in _subDirectories)
        {
            string subDirectoryPath = Path.Combine(DirectoryPath, subDirectory);
            Directory.CreateDirectory(subDirectoryPath);
            if (Mode == ClockMode.Realtime)
                continue;

            // Why AllDirectories: markout files sit one folder down, in Markouts/<symbol>
            foreach (string filePath in Directory.EnumerateFiles(subDirectoryPath, "*", SearchOption.AllDirectories))
            {
                try { File.Delete(filePath); }
                catch { }
            }
        }
    }

    public virtual void Build()
    {

    }

    public virtual Series<T> NewSeries<T>(string name) where T : unmanaged
    {
        FileSystemPath filePath = Client.Context.GetSeriesFilePath<T>(name);
        Series<T> series = new Series<T>(filePath, Client.Context.LoggingServerName);
        if (File.Exists(filePath) && Mode == ClockMode.Realtime)
        {
            string? json = Tools.Tools.ReadLastLine(filePath);
            if (json != null)
            {
                series.Value = Json.Deserialize<T>(json);
            }
        }
        LoggableManager.OnLogging(series);
        return series;
    }

    /// Makes the recorder of the markouts of every algo fill on this position, at this strategy's MarkoutDurations,
    /// writing Markouts/<symbol>/<today, UTC>.markout.
    protected virtual Markouts NewMarkouts(Position position)
    {
        FileSystemPath filePath = Client.Context.GetMarkoutsFilePath(position.Instrument.Symbol, Clock.Now.ToDateTime);
        Series<Markout> markoutSeries = new Series<Markout>(filePath, Client.Context.LoggingServerName);
        LoggableManager.OnLogging(markoutSeries);
        return new Markouts(Client, position, markoutSeries, MarkoutDurations);
    }

    /// The nearest future of root whose contract is contract or later, on this strategy's client: of contract's period and, given
    /// months, of one of those contract months, and given isWanted, one it accepts. Null when there is none. In simulation it first
    /// loads the product into the simulator.
    public Future GetFuture(string exchange, string root, ContractPeriod contract, int[]? months = null, FutureSelector? isWanted = null)
    {
        foreach (int instrumentHeaderId in GetFutureHeaderIds(exchange, root, contract, months, isWanted))
            return (Client.GetInstrument(instrumentHeaderId) as Future)!;
        return default!;
    }

    /// The future of the same root and period listed next after this one, on this strategy's client: corn's May after its March.
    /// Null when there is none.
    public Future GetNextMonth(Future future)
    {
        // Why skip its own row: a root lists one future per contract, so the first other row from its contract on is the next one
        foreach (int instrumentHeaderId in GetFutureHeaderIds(future.Exchange, future.Root, future.Contract, months: null))
            if (instrumentHeaderId != future.Header.State.InstrumentHeaderId)
                return (Client.GetInstrument(instrumentHeaderId) as Future)!;
        return default!;
    }

    /// Every future of root whose contract is contract or later, on this strategy's client, chosen as GetFuture chooses, nearest
    /// first. In simulation it first loads the product into the simulator.
    public FutureChain GetFutureChain(string exchange, string root, ContractPeriod contract, int[]? months = null, FutureSelector? isWanted = null)
    {
        List<Future> futures = new List<Future>();
        foreach (int instrumentHeaderId in GetFutureHeaderIds(exchange, root, contract, months, isWanted))
            futures.Add((Client.GetInstrument(instrumentHeaderId) as Future)!);
        return new FutureChain(futures);
    }

    /// The nearest calendar spread of root, both legs on root, on this strategy's client, whose bought leg still trades at longMaturity and
    /// whose sold leg at shortMaturity; null when there is none. In simulation it first loads the product into the simulator.
    public Spread GetSpread(string exchange, string root, Timestamp longMaturity, Timestamp shortMaturity)
    {
        // Step 1: the product, spreads and futures, loaded into the simulator first
        Scenario.AddProductSearch(exchange, root);
        String8 exchangeString8 = new String8(exchange);
        String8 rootString8 = new String8(root);

        // Step 2: the first that fits. Why the first: the server refuses a product's spreads in any order but nearest first (see Spec.md "The order of spreads")
        foreach (InstrumentHeader instrumentHeader in ContextManager.ServerContext.EnumerateInstrumentHeaders())
        {
            ref readonly InstrumentDefinition definition = ref instrumentHeader.Definition;
            if (definition.InstrumentType != InstrumentType.Spread || definition.Exchange != exchangeString8 || definition.Root != rootString8)
                continue;
            ReadOnlySpan<LegHeader> legHeaders = instrumentHeader.AsLegged().Legs;
            bool _isFitting = legHeaders.Length == 2 && legHeaders[0].Weight == -legHeaders[1].Weight;
            foreach (ref readonly LegHeader legHeader in legHeaders)
                _isFitting = _isFitting && IsLegFitting(legHeader.InstrumentHeaderId, exchangeString8, rootString8, legHeader.Weight > 0 ? longMaturity : shortMaturity);
            if (_isFitting)
                return (Client.GetInstrument(instrumentHeader.State.InstrumentHeaderId) as Spread)!;
        }
        return default!;
    }

    // Whether a spread's leg is a future of root that still trades at maturity. Why the root: a product lists spreads with a leg on another
    // (live cattle against lean hogs, under live cattle).
    private static bool IsLegFitting(int instrumentHeaderId, String8 exchange, String8 root, Timestamp maturity)
    {
        ref readonly InstrumentHeader legInstrumentHeader = ref ContextManager.ServerContext.GetInstrumentHeader(instrumentHeaderId).GetReadonlyRef();
        bool isFutureOfRoot = legInstrumentHeader.Definition.InstrumentType == InstrumentType.Future && legInstrumentHeader.Definition.Exchange == exchange && legInstrumentHeader.Definition.Root == root;
        return isFutureOfRoot && legInstrumentHeader.AsFuture().Future.LastTradeTimestamp >= maturity;
    }

    // The root's futures of contract's period whose contract is contract or later, whose contract month is one of months (any when
    // null) and that isWanted accepts (any when null), nearest first. Why the period: a root may list weeklies or dailies beside its
    // monthlies, and a chain must not mix them
    private IEnumerable<int> GetFutureHeaderIds(string exchange, string root, ContractPeriod contract, int[]? months, FutureSelector? isWanted = null)
    {
        // Step 1: the product's futures, loaded into the simulator first. Why not its spreads: a root's are hundreds (see Spec.md "Loading a product")
        Scenario.AddProductSearch(exchange, root, InstrumentType.Future);

        // Step 2: every wanted row, keyed by its contract so they come out nearest first, not in row order
        String8 exchangeString8 = new String8(exchange);
        String8 rootString8 = new String8(root);
        SortedDictionary<ContractPeriod, int> futureHeaderIdsByContract = new SortedDictionary<ContractPeriod, int>();
        foreach (InstrumentHeader instrumentHeader in ContextManager.ServerContext.EnumerateInstrumentHeaders())
        {
            ref readonly InstrumentDefinition definition = ref instrumentHeader.Definition;
            if (definition.InstrumentType != InstrumentType.Future || definition.Exchange != exchangeString8 || definition.Root != rootString8)
                continue;
            ref readonly FutureDefinition future = ref instrumentHeader.AsFuture().Future;
            bool isWantedContract = future.Contract.PeriodType == contract.PeriodType && future.Contract.CompareTo(contract) >= 0;
            bool isWantedMonth = months == null || months.Contains(future.Contract.Month);
            bool isSelected = isWanted == null || isWanted(in future);
            if (isWantedContract && isWantedMonth && isSelected)
                futureHeaderIdsByContract.Add(future.Contract, instrumentHeader.State.InstrumentHeaderId);
        }
        return futureHeaderIdsByContract.Values;
    }

    /// The strategy's position in this instrument, able to have orderRowCount orders working at once (1 to 64, fixed for the week the
    /// first time it is asked for; see Client.GetPosition); the first time it is got, its markouts and its profit series start recording.
    public Position GetPosition(Instrument instrument, int orderRowCount = OrderIdAllocator.DefaultOrdersPerPosition)
    {
        Position position = Client.GetPosition(instrument.InstrumentId, orderRowCount);
        if (Positions.TryAdd(position.Instrument.Symbol, position))
        {
            MarkoutsByPosition.TryAdd(position, NewMarkouts(position));
            Scenario.GetProfitSeries(this).Add(position);
        }
        return position;
    }

    /// The recorder of this position's markouts, to subscribe to its events and to set its FairValuePrice.
    public Markouts GetMarkouts(Position position) => MarkoutsByPosition[position];

    public Series<Point> NewSeries(string name, ref Action<Timestamp> @event, Func<double> getValue)
    {
        Series<Point> series = NewSeries<Point>(name);
        @event += timestamp =>
        {
            double lastValue = series.Value.Value;
            double value = getValue();
            if (double.IsFinite(value) && value != lastValue)
                series.Append(new Point(timestamp, value));
        };
        return series;
    }

    public virtual Factor NewFactor(string name, int meanHalfLife, int stdDevHalfLife)
        => AttachSeries<Factor, FactorPoint>(new Factor(name, meanHalfLife, stdDevHalfLife));

    /// A mean saved in Factors/<name>.mean. A seed other than 0 starts it there, counted as one half-life of
    /// observations, so it is IsInitialized at once; with no seed it is the plain average of its first values.
    public virtual Mean NewMean(string name, int halfLife, double seed = 0)
    {
        Mean mean = AttachSeries<Mean, MeanPoint>(new Mean(name, halfLife));
        if (mean.Point.Count == 0 && seed != 0)
            mean.Point = new MeanPoint(double.NaN, mean.HalfLife, seed);
        return mean;
    }

    /// A standard deviation saved in Factors/<name>.stddev, seeded as NewMean is.
    public virtual StdDev NewStdDev(string name, int halfLife, double seed = 0)
    {
        StdDev stdDev = AttachSeries<StdDev, StdDevPoint>(new StdDev(name, halfLife));
        if (stdDev.Point.Count == 0 && seed != 0)
            stdDev.Point = new StdDevPoint(double.NaN, stdDev.HalfLife, seed * seed, seed);
        return stdDev;
    }

    /// A correlation saved in Factors/<name>.correl; in Realtime it carries on from the file's last point.
    public virtual Correl NewCorrel(string name, int halfLife)
        => AttachSeries<Correl, CorrelPoint>(new Correl(name, halfLife));

    /// A regression saved as one Factors/<name> <input>-<input>.correl per pair of its series; in Realtime each
    /// pair carries on from its file's last point, and the betas are solved from them at once.
    public virtual Regression NewRegression(string name, string[] inputNames, int halfLife, double ridge)
        => new Regression(name, inputNames, halfLife, ridge, NewCorrel);

    private TFactor AttachSeries<TFactor, TPoint>(TFactor factor)
        where TFactor : Statistic<TPoint>
        where TPoint : unmanaged
    {
        FileSystemPath filePath = GetFactorFilePath<TFactor>(FactorsDirectoryPath, factor.Name);
        Series<TPoint> series = new Series<TPoint>(filePath, Client.Context.LoggingServerName);
        if (File.Exists(filePath) && Mode == ClockMode.Realtime)
        {
            string? json = Tools.Tools.ReadLastLine(filePath);
            if (json != null)
            {
                factor.Point = Json.Deserialize<TPoint>(json);
            }
        }
        factor.Value += () => series.Append(factor.Point);
        LoggableManager.OnLogging(series);
        return factor;
    }
}
