using System;
using Data;

namespace Simulator;

/// What a contract's MatchRule means to the simulator: which of CME's matching steps it has and with which settings
/// (see Spec.md "Pro rata matching"). The one place the catalog's rule is read.
public static class MatchRules
{
    /// The rule the simulator fills by: the catalog's, with the standard settings put in where HasStandardSettings.
    public static MatchRule GetEffective(MatchRule matchRule)
    {
        if (HasStandardSettings(in matchRule))
        {
            matchRule.TopPercent = matchRule.MatchType == MatchType.Allocation ? (byte)100 : (byte)0;
            matchRule.ProRataPercent = 100;
            matchRule.ProRataMinimumLots = 2;
        }
        return matchRule;
    }

    /// Why the simulator cannot fill by the catalog's rule; null when it can. Why Unknown with no settings is fine: that is a record written without a
    /// match rule, and it fills FIFO, as every contract did. Why only an option lacks the lead market maker's step: CME says no future has one.
    public static string? GetNotImplemented(in MatchRule matchRule, InstrumentType instrumentType, bool hasMarketByOrder) => matchRule.MatchType switch
    {
        MatchType.FifoLmm or MatchType.ThresholdProRataLmm or MatchType.FifoTopLmm when instrumentType == InstrumentType.Option => "the lead market maker's share is not implemented (CME does not publish it)",
        MatchType.Configurable when matchRule.FifoPercent == 0 && matchRule.ProRataPercent == 0 => "its settings are missing: FifoPercent and ProRataPercent are both 0",
        MatchType.ThresholdProRata or MatchType.ThresholdProRataLmm or MatchType.FifoTopLmm when !HasSettings(in matchRule) => "its settings are missing: all are 0",
        MatchType.Unknown when HasSettings(in matchRule) => "its settings are there and its MatchType is missing",
        >= MatchType.InstitutionalPrioritization => "this algorithm is not implemented",
        _ when !hasMarketByOrder && !IsFifo(in matchRule) => "its tick history has no market-by-order file, and sharing a trade by order size from price totals is not implemented",
        _ => null,
    };

    /// True when the catalog has no settings and the simulator puts in the standard ones: Allocation (A) is top order 100% then pro rata of 2 lots or
    /// more, ProRata (C) pro rata of 2 lots or more. The 2 lots are in CME's own text on both; the 100% is SR3's row on CME's sheet, taken for the rest.
    public static bool HasStandardSettings(in MatchRule matchRule) => matchRule.MatchType is MatchType.Allocation or MatchType.ProRata && !HasSettings(in matchRule);

    /// True when the catalog gives the rule any setting. Why not IsOnSheet: a record that has the settings and not the flag is to be filled by them.
    private static bool HasSettings(in MatchRule matchRule) => matchRule.TopPercent != 0 || matchRule.TopMinimumLots != 0 || matchRule.TopMaximumLots != 0
        || matchRule.FifoPercent != 0 || matchRule.ProRataPercent != 0 || matchRule.ProRataMinimumLots != 0 || matchRule.IsLevelingEnabled;

    /// True when every lot goes in time order, so the simulator's FIFO queue is exact: FIFO itself, a split rule that is all FIFO and
    /// has no top order (LE, GF, HE), and a future's FifoLmm (CME says no future has a lead market maker).
    public static bool IsFifo(in MatchRule matchRule) => !HasTop(in matchRule) && !HasProRata(in matchRule);

    /// True when the order that made the price is served first.
    public static bool HasTop(in MatchRule matchRule) => matchRule.TopPercent > 0
        && matchRule.MatchType is MatchType.Allocation or MatchType.Configurable or MatchType.ThresholdProRata or MatchType.ThresholdProRataLmm or MatchType.FifoTopLmm;

    /// True when some lots are shared by size.
    public static bool HasProRata(in MatchRule matchRule) => matchRule.MatchType switch
    {
        MatchType.Allocation or MatchType.ProRata or MatchType.ThresholdProRata or MatchType.ThresholdProRataLmm => true,
        MatchType.Configurable => matchRule.FifoPercent < 100,   // Why not ProRataPercent: a product may publish one of the two and leave the other blank (6E-6E: FIFO 20)
        _ => false,
    };

    /// The lots of an aggressor's quantity the top order step gives at most, rounded down.
    public static int GetTopQuantity(in MatchRule matchRule, int quantity) => (int)((long)quantity * matchRule.TopPercent / 100);

    /// The rule in words, for the run's log.
    public static string Describe(in MatchRule matchRule)
    {
        if (IsFifo(in matchRule))
            return "FIFO";
        string top = HasTop(in matchRule) ? $"top order {matchRule.TopPercent}% (from {matchRule.TopMinimumLots} lots, at most {(matchRule.TopMaximumLots > 0 ? matchRule.TopMaximumLots : "any")}), " : "";
        string split = matchRule.MatchType == MatchType.Configurable ? $"FIFO {matchRule.FifoPercent}%, " : "";
        string proRata = HasProRata(in matchRule) ? $"pro rata from {Math.Max(matchRule.ProRataMinimumLots, 1)} lots, {(matchRule.IsLevelingEnabled ? "leveling, " : "")}" : "";
        return $"{matchRule.MatchType}: {top}{split}{proRata}then FIFO";
    }
}
