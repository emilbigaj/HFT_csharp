using Tools;

namespace Strategy;

/// The template of a core group's process, the one run live: every strategy that trades in one CME core group runs in it at once,
/// because CME publishes the group's markets on one channel and takes their orders on one iLink session, and the process's strategy
/// thread is pinned to the group's strategy core (see CMECoreGroupScenario). Here the Grains group is composed of both template
/// strategies' scenarios, each building its strategy on a client of its own named after the group and the strategy. Live on the CME
/// box, a simulation of the group anywhere else. Copy it to start a group's process. Cold path: startup.
internal sealed class TemplateCMECoreGroupScenario : CMECoreGroupScenario
{
    /// The Grains group, composed of the two template strategies' scenarios, and the window a simulation runs.
    public TemplateCMECoreGroupScenario() : base(CMECoreGroup.Grains, new TemplateStrategy0Scenario(), new TemplateStrategy1Scenario())
    {
        SimulationBegin = new Timestamp(2026, 11, 2);
        SimulationEnd = new Timestamp(2026, 11, 7);
    }
}
