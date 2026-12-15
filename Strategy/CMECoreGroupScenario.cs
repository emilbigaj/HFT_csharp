using Data;
using Execution;
using Provider;
using Simulator;
using Socket;
using System;
using System.Globalization;
using System.IO;
using Tools;

namespace Strategy;


public enum CMECoreGroup
{
    OS = 0,
    Reserved = 1,
    SandP500 = 2,
    Equity = 3,
    Forex = 4,
    Livestock = 5,
    Metals = 6,
    Grains = 7,
}

/// The process of one CME core group. CME publishes a group's price feeds on one channel and takes its orders on one iLink session,
/// so every strategy that trades in the group runs in this one process, on one client whose strategy thread Scenario.Start pins to the
/// group's core. Realtime on the CME box against the environment the operator names; simulation anywhere else on the group's own
/// simulator. A group's scenario derives from this and builds its strategies in BuildStrategies(scenario), into the process it is
/// given, so it runs alone or as a part of a scenario composed of others (see Spec.md "A scenario composed of scenarios").
/// Cold path: startup.
public abstract class CMECoreGroupScenario : Scenario
{
    // Sim tick-to-trade: MD hits NIC → parse/publish → strategy → order → server → exchange
    public static int NicToStrategyToExchangeLatency { get; set; } = 20;

    // in simulation, open each strategy's GUI workspace; false for headless backtests
    public static bool ShowWorkspace { get; set; } = true;
    public override FileSystemPath ServerName { get; }
    private readonly CMECoreGroupScenario[] _scenarios;   // the parts whose strategies this process runs; empty for a scenario that builds its own

    /// Picks the clock mode, names the server and the client, sets the default simulation window, and keeps the scenarios this one
    /// is composed of, if any: their strategies run in this process, in the order given.
    protected CMECoreGroupScenario(CMECoreGroup cmeCoreGroup, params CMECoreGroupScenario[] scenarios) : base(cmeCoreGroup.ToString())
    {
        // Step 1: realtime on the CME box against the environment the operator names; simulation anywhere else on the group's own simulator
        Clock.Mode = Platform.IsCME ? ClockMode.Realtime : ClockMode.Simulation;
        CoreGroupName = Name;
        if (Clock.Mode == ClockMode.Realtime)
        {
            ServerName = ServerContext.GetDirectoryPath($"CME_Production");
        }
        else
        {
            ServerName = ServerContext.GetDirectoryPath($"{CoreGroupName}");
        }
        SimulationBegin = new Timestamp(2025, 11, 25);
        SimulationEnd = new Timestamp(2026, 12, 12);   // the staging books end here (see Scenario.DefaultTickHistoryDirectoryPath)
        _scenarios = scenarios;
    }

    /// Builds this process's strategies: this scenario's own, or each part's.
    public override void BuildStrategies() => BuildStrategies(this);

    /// Builds this scenario's strategies into scenario's process, each on its own client: a part builds into the scenario composed
    /// of it, never into itself. A composed scenario builds each part's; a scenario of its own strategies overrides it.
    public virtual void BuildStrategies(CMECoreGroupScenario scenario)
    {
        foreach (CMECoreGroupScenario part in _scenarios)
            part.BuildStrategies(scenario);
    }

    /// Readies the simulation server's folder before the server starts, for what its strategies need there (a rate file); a
    /// composed scenario readies each part's. Backtest only.
    public virtual void PrepareSimulation(FileSystemPath serverName)
    {
        foreach (CMECoreGroupScenario part in _scenarios)
            part.PrepareSimulation(serverName);
    }

    /// The directory of a strategy's own client beside the group's: <group>_<strategy>_Production live, <group>_<strategy>_CoreGroup in
    /// simulation. Hand it to the strategy's constructor, which builds the client.
    public FileSystemPath GetStrategyClientDirectoryPath(string strategyName) =>
        ClientContext.GetDirectoryPath($"{CoreGroupName}_{strategyName}");

    

    
    /// Opens a strategy's GUI workspace when the operator can watch: in simulation with IsWorkspaceOpen (the live GUI attaches on its own).
    public static void OpenWorkspaceInSimulation(Strategy strategy)
    {
        if (Clock.Mode == ClockMode.Simulation && ShowWorkspace)
            strategy.OpenWorkspace("default");
    }


    /// The group's simulated server, its folder readied first for every strategy of the process, then started.
    public override ServerSimulator BuildSimulation()
    {
        // Why first: the server reads its folder (rate files) as its context starts, before any strategy is built
        PrepareSimulation(ServerName);
        ServerSimulator server = new ServerSimulator(ServerName, true);
        ContextManager.Initialize(ServerName);
        server.OverrideNicTimestamp = false;
        server.FromExchangeToNicLatency = NicToStrategyToExchangeLatency;
        server.FromNicToClientLatency = 0;
        server.Connect();
        Clock.TickTock += timestamp => ReadSockets();
        return server;
    }

    public override void BuildRealtime()
    {
        GCMonitor.Start();
        ContextManager.Initialize(ServerName);
    }
}


