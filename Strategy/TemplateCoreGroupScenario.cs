using Data;
using Tools;

namespace Strategy;

/// The template of a core group's process, the one run live: every strategy that trades in one CME core group runs in it at once,
/// because CME publishes the group's markets on one channel and takes their orders on one iLink session, and the process's strategy
/// thread is pinned to the group's strategy core (see CMECoreGroupScenario). Here the Grains group runs both template strategies, each
/// on a client of its own named after the group and the strategy. Live on the CME box, a simulation of the group anywhere else. Copy it
/// to start a group's process. Cold path: startup.
internal sealed class TemplateCMECoreGroupScenario : CMECoreGroupScenario
{
    private const int s_maximumPosition = 3;   // lots either way in each quoted month: a full three-level ladder a side when flat

    /// The Grains group and the window a simulation runs.
    public TemplateCMECoreGroupScenario() : base(CMECoreGroup.Grains)
    {
        SimulationBegin = new Timestamp(2026, 11, 2);
        SimulationEnd = new Timestamp(2026, 11, 7);
    }

    /// Builds both strategies of the group, each on its own client and with its GUI workspace in simulation: TemplateStrategy0 on the
    /// January soybeans, TemplateStrategy1 on the corn second month.
    public override void BuildStrategies()
    {
        // Step 1: TemplateStrategy0 quotes the January soybeans off the meal and oil of their contract month
        TemplateStrategy0 templateStrategy0 = new TemplateStrategy0(this, GetStrategyClientDirectoryPath(nameof(TemplateStrategy0)));
        OpenWorkspaceInSimulation(templateStrategy0);
        templateStrategy0.AddSoybeanCrush(templateStrategy0.GetFuture("XCBT", "ZS", ContractPeriod.FromTimestamp(Clock.Now), months: [1]), s_maximumPosition);

        // Step 2: TemplateStrategy1 quotes the corn second month off its own mid and the front month's lead
        TemplateStrategy1 templateStrategy1 = new TemplateStrategy1(this, GetStrategyClientDirectoryPath(nameof(TemplateStrategy1)));
        OpenWorkspaceInSimulation(templateStrategy1);
        Future front = templateStrategy1.GetFuture("XCBT", "ZC", ContractPeriod.FromTimestamp(Clock.Now));
        templateStrategy1.AddSecondMonth(front, s_maximumPosition);
    }

}
