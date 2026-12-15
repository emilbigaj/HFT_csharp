using Data;
using Tools;

namespace Strategy;

/// TemplateStrategy1 in the Grains core group: alone, its own process over the library's default window, or a part of
/// TemplateCMECoreGroupScenario, which runs it beside the group's other strategies. Copy it to give a strategy its scenario.
/// Cold path: startup.
internal sealed class TemplateStrategy1Scenario() : CMECoreGroupScenario(CMECoreGroup.Grains)
{
    private const int s_maximumPosition = 3;   // lots either way in the quoted month: a full three-level ladder a side when flat

    /// Builds TemplateStrategy1 into scenario's process on its own client, with its GUI workspace in simulation, quoting the corn
    /// second month off its own mid and the front month's lead.
    public override void BuildStrategies(CMECoreGroupScenario scenario)
    {
        TemplateStrategy1 templateStrategy1 = new TemplateStrategy1(scenario, scenario.GetStrategyClientDirectoryPath(nameof(TemplateStrategy1)));
        OpenWorkspaceInSimulation(templateStrategy1);
        templateStrategy1.AddSecondMonth(templateStrategy1.GetFuture("XCBT", "ZC", ContractPeriod.FromTimestamp(Clock.Now)), s_maximumPosition);
    }
}
