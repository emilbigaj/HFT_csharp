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
/// simulator. A group's scenario derives from this and builds each of its strategies in BuildStrategies through that strategy
/// library's builder. Cold path: startup.
public abstract class CMECoreGroupScenario : Scenario
{
    // Sim tick-to-trade: MD hits NIC → parse/publish → strategy → order → server → exchange
    public static int NicToStrategyToExchangeLatency { get; set; } = 20;

    // in simulation, open each strategy's GUI workspace; false for headless backtests
    public static bool ShowWorkspace { get; set; } = true;
    public override FileSystemPath ServerName { get; }
    public override FileSystemPath DefaultTickHistoryDirectoryPath { get; } = "Z:\\TickHistory\\Databento";
    public override FileSystemPath DefaultInstrumentDetailsDirectoryPath { get; } = "Z:\\InstrumentDetails\\Databento";

    /// Picks the clock mode, names the server and the client, and sets the simulation window: the defaults given, or from args
    /// "<begin yyyy-MM-dd> <end yyyy-MM-dd>" for a headless backtest (no workspace). Throws on any other argument count.
    protected CMECoreGroupScenario(CMECoreGroup cmeCoreGroup) : base(cmeCoreGroup.ToString())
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
        SimulationEnd = new Timestamp(2026, 12, 24);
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


    public override ServerSimulator BuildSimulation()
    {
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


