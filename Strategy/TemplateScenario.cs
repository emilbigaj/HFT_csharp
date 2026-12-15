using Data;
using Provider;
using Simulator;
using Tools;

namespace Strategy;

/// The template of a scenario that runs one strategy: backtests TemplateStrategy1 on the corn second month, on a simulated server of
/// its own and a client of its own, under the limits the strategy sets for itself. Simulation only, on any machine. Strategies
/// that share a CME core group run together in one process, which derives from CMECoreGroupScenario (see TemplateCoreGroupScenario).
/// Copy it to start one. Cold path: startup.
internal sealed class TemplateScenario : Scenario
{
    private const int s_maximumPosition = 3;   // lots either way: a full three-level ladder a side when flat

    public override FileSystemPath ServerName { get; }

    /// A backtest of the window below, on a server and clients named after the scenario.
    public TemplateScenario() : base("Template")
    {
        Clock.Mode = ClockMode.Simulation;
        ServerName = ServerContext.GetDirectoryPath($"{Name}_Simulation");
        SimulationBegin = new Timestamp(2026, 11, 2);
        SimulationEnd = new Timestamp(2026, 11, 7);
    }

    /// Builds the strategy on its own client, with its GUI workspace, quoting the corn second month off its own mid and the front
    /// month's lead.
    public override void BuildStrategies()
    {
        // Step 1: the strategy, with its GUI workspace
        TemplateStrategy1 templateStrategy1 = new TemplateStrategy1(this, ClientContext.GetDirectoryPath($"{Name}_{nameof(TemplateStrategy1)}"));
        templateStrategy1.OpenWorkspace("default");

        // Step 2: the second month off the front
        Future front = templateStrategy1.GetFuture("XCBT", "ZC", ContractPeriod.FromTimestamp(Clock.Now));
        templateStrategy1.AddSecondMonth(front, s_maximumPosition);
    }

    /// The scenario's simulated server, 20 us from a book update to the order at the exchange, with every client read once a tick.
    public override ServerSimulator BuildSimulation()
    {
        ServerSimulator serverSimulator = new ServerSimulator(ServerName, true);
        ContextManager.Initialize(ServerName);
        serverSimulator.OverrideNicTimestamp = false;
        serverSimulator.FromExchangeToNicLatency = 20;
        serverSimulator.FromNicToClientLatency = 0;
        serverSimulator.Connect();
        Clock.TickTock += timestamp => ReadSockets();
        return serverSimulator;
    }
}
