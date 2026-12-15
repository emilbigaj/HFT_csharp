using Data;
using Tools;

namespace Strategy;

/// TemplateStrategy0 in the Grains core group: alone, its own process over the library's default window, or a part of
/// TemplateCMECoreGroupScenario, which runs it beside the group's other strategies. Copy it to give a strategy its scenario.
/// Cold path: startup.
internal sealed class TemplateStrategy0Scenario() : CMECoreGroupScenario(CMECoreGroup.Grains)
{
    private const int s_maximumPosition = 3;   // lots either way in each quoted month: a full three-level ladder a side when flat

    /// Builds TemplateStrategy0 into scenario's process on its own client, with its GUI workspace in simulation, quoting the
    /// January soybeans off the meal and oil of their contract month.
    public override void BuildStrategies(CMECoreGroupScenario scenario)
    {
        TemplateStrategy0 templateStrategy0 = new TemplateStrategy0(scenario, scenario.GetStrategyClientDirectoryPath(nameof(TemplateStrategy0)));
        OpenWorkspaceInSimulation(templateStrategy0);
        templateStrategy0.AddSoybeanCrush(templateStrategy0.GetFuture("XCBT", "ZS", ContractPeriod.FromTimestamp(Clock.Now), months: [1]), s_maximumPosition);
    }
}
