using Tools;
using Calendar;
using Data;
using Provider;
using System.Threading;
using Strategy;
using System;
using System.Linq;
using System.Runtime.Versioning;
using Execution;
using Simulator;
using System.Collections.Generic;
using System.Runtime;

namespace Strategy;

[RegisterJson]


public class Scenario
{
    public AlertManager AlertManager { get; private set; } = null!;
    public CalendarFeed CalendarFeed { get; private set; } = null!;   // the server's calendar; strategies subscribe in their constructors (see Spec.md "Calendar")
    public string Name { get; }
    public virtual FileSystemPath ServerName { get; }
    // The server names its CoreGroups (ServerContext.EnumerateCoreGroups); this picks the one the strategy thread runs on.
    public string CoreGroupName { get; set; } = "";
    public readonly List<Client> Clients = new();   // every algo client of the process, in the order the strategies' constructors built them (NewClient)
    private readonly Dictionary<Client, ProfitSeries> _profitSeriesByClient = new();   // one per client: several strategies can share a client's book
    public Timestamp SimulationBegin { get; set; } = Timestamp.MinValue;
    public Timestamp SimulationEnd { get; set; } = Timestamp.MaxValue;
    public ServerSimulator? ServerSimulator { get; private set; }
    private volatile bool _isServerAlive = true;   // cleared once by the clock thread when the server goes; the strategy thread's loop ends on it

    public virtual FileSystemPath DefaultTickHistoryDirectoryPath { get; } = $"Z:\\TickHistory\\Databento\\";
    public virtual FileSystemPath DefaultInstrumentDetailsDirectoryPath { get; } = $"Z:\\InstrumentDetails\\Databento\\";


    public Scenario(string name)
    {
        Name = name;
        ServerName = ServerContext.GetDirectoryPath(Name);
    }

    // Simulation-only: provision an instrument's quantity limits so a backtest can actually exercise
    // them. The default is GetMaxLimits (int.MaxValue), under which no order is ever refused.
    // No RiskLayer refresh needed — ValidateOrder reads both limits live from shared memory on every
    // order, so there is no cached copy to invalidate.
    public void SetRiskLimit(Instrument instrument, int maxOrderQuantity, int maxPositionQuantity)
    {
        RiskLimit riskLimit = ServerSimulator!.ServerContext.GetRiskLimit(instrument.InstrumentId).GetReadonlyRef();
        riskLimit.MaxOrderQuantity = maxOrderQuantity;
        riskLimit.MaxPositionQuantity = maxPositionQuantity;
        riskLimit.Timestamp = Clock.Now;
        ServerSimulator!.ServerContext.GetRiskLimit(instrument.InstrumentId).Write(in riskLimit);
    }

    public void Start()
    {
        if (Clock.Mode == ClockMode.Realtime)
        {
            Thread.CurrentThread.Name = Name;
            BuildRealtime();

            // The server assigned the cores in the CoreGroup's file; pin to the strategy core of the one chosen. Unknown name or unset core throws.
            int coreGroupId = ContextManager.ServerContext.GetCoreGroupId(CoreGroupName);
            LowLatency.PinCurrentThreadToCore(ContextManager.ServerContext.GetCoreGroup(coreGroupId).GetReadonlyRef().StrategyCoreId);
        }
        else if (Clock.Mode == ClockMode.Simulation)
        {
            Clock.Begin = SimulationBegin;
            Clock.End = SimulationEnd;
            ServerSimulator = BuildSimulation();
        }
        // Why before the strategies: at each second this check runs ahead of their timers, which would read a server that is gone
        if (Clock.Mode == ClockMode.Realtime)
            new TickTocker("Server", (int)Frequency.Second, PollServerProcessId);

        // Before the strategies, which subscribe to it; in a backtest after the simulator, which empties the rings
        CalendarFeed = new CalendarFeed(ContextManager.ServerContext);
        BuildStrategies();

        // Why after the strategies: their constructors build the clients, and the first one's workspace shows its folder's alerts
        AlertManager = new AlertManager(Clients[0].Context);
        Clock.Exception += AlertManager.OnException;


        if (Clock.Mode == ClockMode.Realtime)
        {
            LowLatency.StartBackgroundThread("Clock", Clock.Start);

            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GCMonitor.Start();

            if (!GC.TryStartNoGCRegion(64L * 1024 * 1024, disallowFullBlockingGC: true))
                throw new InvalidOperationException("NoGC region not entered");
            


            Thread.CurrentThread.Name = Clients[0].ClientName;
            while (!Application.IsExiting && _isServerAlive)
            {
                try
                {
                    ReadSockets();
                }
                catch(Exception exception)
                {
                    AlertManager.OnException(exception);
                }
                X86BaseWrapper.Pause();
            }

            // Why dispose first: it sends the queued alert (the server's end) before the exit actions tear the process down
            AlertManager.Dispose();
            // IsExiting means the exit chain has STARTED on another thread (Ctrl+C handler); join it
            // so Main doesn't return and let CLR shutdown kill that thread mid-action.
            Application.OnExit(null, null);
        }
        else
        {
            Thread.CurrentThread.Name = "Clock";
            Clock.Start();
        }
    }

    /// Builds a strategy's algo client on this scenario's server, holding that strategy's positions, fills, statistics and
    /// workspace; its rejected orders alert through the scenario's alert manager. The strategy's constructor calls it. Startup.
    public Client NewClient(FileSystemPath clientName)
    {
        AlgoClient client = new AlgoClient(clientName, ServerName);
        client.OrderRejected += (in orderRejected) => AlertManager.OnOrderRejected(orderRejected, "");
        Clients.Add(client);
        return client;
    }

    /// The profit series of this strategy's client, made by the first strategy that gets a position on it. Startup.
    public ProfitSeries GetProfitSeries(Strategy strategy)
    {
        if (!_profitSeriesByClient.TryGetValue(strategy.Client, out ProfitSeries? profitSeries))
        {
            profitSeries = new ProfitSeries(strategy);
            _profitSeriesByClient.Add(strategy.Client, profitSeries);
        }
        return profitSeries;
    }

    /// One pass over every client of the process: each client's orders and fills, the process's market data once, then one
    /// callback per changed book and position (see Spec.md "One feed per process"). Hot path: no allocation.
    protected void ReadSockets()
    {
        foreach (Client client in Clients)
            client.ReadExecution();
        ContextManager.InstrumentFeed.ReadInstrumentData();
        ContextManager.InstrumentFeed.RaiseChanged();
        foreach (Client client in Clients)
            client.RaisePositionsChanged();
    }

    // Once a second on the clock thread: when the server this strategy connected to has stopped or been replaced, one alert and the strategy ends (see Spec.md "A strategy ends when its server goes").
    private void PollServerProcessId(Timestamp timestamp)
    {
        if (!_isServerAlive || Clients[0].IsServerAlive)
            return;
        AlertManager.OnException(new InvalidOperationException($"Scenario.PollServerProcessId: server {ServerName} has stopped or restarted; {Clients[0].ClientName} ends: start it again once the server is up"));
        _isServerAlive = false;
    }

    public virtual void BuildStrategies()
    {

    }

    public virtual ServerSimulator BuildSimulation()
    {
        return null!;

    }
    
    public void AddProductSearch(string exchange, string root)
    {
        // Why: live, the server already holds the catalog; only the simulator loads products
        if (Clock.Mode == ClockMode.Realtime)
            return;

        string product = $"{exchange} {root}";
        ServerSimulator!.ExchangeSimulator.DataSimulator.AddSearch(new TickHistorySearch()
        {
            DirectoryPath = $"{DefaultTickHistoryDirectoryPath}\\{product}",
        });

        InstrumentDetailsSearch search = new InstrumentDetailsSearch
        {
            DirectoryPath = $"{DefaultInstrumentDetailsDirectoryPath}\\{product}",
        };

        List<InstrumentDetails> found = InstrumentDetailsSearch.Search(search);
        foreach (InstrumentDetails details in found)
        {
            ServerSimulator!.OnInstrumentDetails(details);
        }
    }

    public virtual void BuildRealtime()
    {

    }

}

