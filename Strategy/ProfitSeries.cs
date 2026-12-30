using System;
using System.Threading;
using Data;
using Provider;
using Tools;

namespace Strategy;

/// The profit and position series of one client's book. For each contract it holds a position in, its profit ("Profit ES Dec26") and
/// its quantity ("Position ES Dec26"); for each root, the same two ("Profit ES", "Position ES"); for the whole book, its profit
/// ("Profit"); and for each group a strategy adds, the profit of the roots and contracts it names ("Profit M6E+6E"). A point each time,
/// at its Frequency, a value changed. A root's, a group's and the book's profit are running totals fed by changes, never a sum of the
/// positions held now, so a contract that has rolled out of the strategy keeps what it made in them; a root's position is the sum of
/// its contracts' quantities now, a quantity being a state, not a history (see Spec.md "Profit series"). A spread has its own two series
/// and counts in no root, group or book: its legs, added with it, do. One per client: every
/// strategy on the client adds its positions and groups here. Positions and groups are added on a strategy's thread and the pass runs
/// on the Clock thread; cold path, and it allocates only when a position or a group is added.
public sealed class ProfitSeries
{
    /// How often every position's profit is looked at: a minute, unless the scenario sets another (a second, ten seconds) before
    /// its strategies get their positions. At least a millisecond.
    public static Duration Frequency { get; set; } = Duration.FromMinutes(1);

    /// One contract's position and its two series.
    private sealed class ContractSeries(Position position, Series<Point> profitSeries, Series<Point> positionSeries, RootSeries rootSeries)
    {
        public readonly Position Position = position;
        public readonly Series<Point> ProfitSeries = profitSeries;       // the position's profit, as the Positions widget shows it
        public readonly Series<Point> PositionSeries = positionSeries;   // the position's quantity
        public readonly RootSeries RootSeries = rootSeries;
    }

    /// One root's two series and what its contracts give them this pass.
    private sealed class RootSeries(string root, Series<Point> profitSeries, Series<Point> positionSeries)
    {
        public readonly string Root = root;
        public readonly Series<Point> ProfitSeries = profitSeries;
        public readonly Series<Point> PositionSeries = positionSeries;
        public double ProfitChange;   // its contracts' change in profit this pass (Clock thread only)
        public double Quantity;       // its contracts' quantities summed this pass (Clock thread only)
    }

    /// A group's profit series ("Profit M6E+6E") and what the roots and contracts it names give it this pass.
    private sealed class GroupSeries(string groupName, string[] memberNames, Series<Point> profitSeries)
    {
        public readonly string GroupName = groupName;
        public readonly string[] MemberNames = memberNames;   // profit series names without "Profit ": a root ("M6E") or a contract's short symbol ("M6E Dec26")
        public readonly Series<Point> ProfitSeries = profitSeries;
        public double ProfitChange;   // its members' change in profit this pass (Clock thread only)
    }

    private readonly Strategy _strategy;               // makes the series: the first strategy to get a position on this client
    private readonly Series<Point> _profitSeries;      // the whole book's
    private ContractSeries[] _contractSeries = [];     // replaced whole when a position is added: the Clock thread reads it while a strategy adds
    private RootSeries[] _rootSeries = [];             // replaced whole, as _contractSeries is
    private GroupSeries[] _groupSeries = [];           // replaced whole, as _contractSeries is

    public ProfitSeries(Strategy strategy)
    {
        _strategy = strategy;
        _profitSeries = strategy.NewSeries<Point>(Position.s_profitSeriesName);
        new TickTocker(nameof(ProfitSeries), (int)Frequency.TotalMilliseconds, OnTickTock);
    }

    /// Starts recording this position's profit and quantity, the first time it is added; a spread's legs are added with it.
    public void Add(Position position)
    {
        // Step 1: once each: a leg may be got by itself too, or belong to two spreads
        if (Array.Exists(_contractSeries, existingContractSeries => existingContractSeries.Position == position))
            return;

        // Step 2: a spread's legs first: its fills land on them too, so they carry its profit to their root and the book
        Instrument instrument = position.Instrument;
        if (instrument.IsLegged)
        {
            foreach (InstrumentLeg leg in instrument.Legs)
                Add(_strategy.Client.Context.GetPosition(leg.InstrumentId));
        }

        // Step 3: its root's series, made the first time a contract of that root is added
        RootSeries? rootSeries = Array.Find(_rootSeries, existingRootSeries => existingRootSeries.Root == instrument.Root);
        if (rootSeries == null)
        {
            rootSeries = new RootSeries(instrument.Root, NewSeries(Position.s_profitSeriesName, instrument.Root), NewSeries(Position.s_positionSeriesName, instrument.Root));
            Volatile.Write(ref _rootSeries, [.. _rootSeries, rootSeries]);
        }

        // Step 4: its own series. Why the root first: the pass must never meet a contract whose root it does not write
        ContractSeries contractSeries = new ContractSeries(position, _strategy.NewSeries<Point>(position.ProfitSeriesName), _strategy.NewSeries<Point>(position.PositionSeriesName), rootSeries);
        Volatile.Write(ref _contractSeries, [.. _contractSeries, contractSeries]);
    }

    /// Starts recording one profit series for the roots and contracts named, together ("Profit M6E+6E"): each member is a profit
    /// series' name without "Profit ", a root ("M6E", every expiry, so the group runs on across them) or a contract ("M6E Dec26", that
    /// expiry only). No position series: different contracts' quantities do not add. A member may be in several groups, and one that
    /// matches nothing stays at zero. The same group again with the same members does nothing (two strategies on one client may both
    /// add it); with other members, or naming a root and one of its own contracts (counted twice), it throws.
    public void AddGroup(string groupName, params string[] memberNames)
    {
        // Step 1: a root and its own contract would count the contract twice
        foreach (string memberName in memberNames)
        {
            if (Array.Exists(memberNames, otherMemberName => otherMemberName.StartsWith(memberName + " ", StringComparison.Ordinal)))
                throw new ArgumentException($"ProfitSeries.AddGroup: {groupName} names the root {memberName} and one of its own contracts, which would count that contract twice; name the root or its contracts, not both");
        }

        // Step 2: a new group, or the same one again
        GroupSeries? existingGroupSeries = Array.Find(_groupSeries, groupSeries => groupSeries.GroupName == groupName);
        if (existingGroupSeries == null)
            Volatile.Write(ref _groupSeries, [.. _groupSeries, new GroupSeries(groupName, memberNames, NewSeries(Position.s_profitSeriesName, groupName))]);
        else if (!existingGroupSeries.MemberNames.AsSpan().SequenceEqual(memberNames))
            throw new ArgumentException($"ProfitSeries.AddGroup: {groupName} already holds {string.Join(", ", existingGroupSeries.MemberNames)}, not {string.Join(", ", memberNames)}; give this group another name");
    }

    private Series<Point> NewSeries(string seriesName, string name) => _strategy.NewSeries<Point>($"{seriesName} {name}");

    /// Once every Frequency: each position's profit and quantity go to its contract's series, its change in profit and its quantity
    /// to its root's, its change in profit to the book's, and each contract's or root's change to every group that names it.
    private void OnTickTock(Timestamp timestamp)
    {
        // Step 1: each position against its contract series' last values; its change also to each group that names the contract
        double bookProfitChange = 0;
        GroupSeries[] groupSeriesArray = Volatile.Read(ref _groupSeries);
        foreach (ContractSeries contractSeries in Volatile.Read(ref _contractSeries))
        {
            Profit profit = contractSeries.Position.ImpliedProfit;   // Why implied: a month held through spreads can have an empty book
            double profitChange = AppendIfChanged(contractSeries.ProfitSeries, timestamp, profit.Total);
            AppendIfChanged(contractSeries.PositionSeries, timestamp, profit.Quantity);
            if (contractSeries.Position.Instrument.IsLegged)
                continue;   // Why: its legs count its profit
            contractSeries.RootSeries.ProfitChange += profitChange;
            bookProfitChange += profitChange;
            AddToGroups(groupSeriesArray, contractSeries.Position.Instrument.ShortSymbol, profitChange);
            contractSeries.RootSeries.Quantity += profit.Quantity;
        }

        // Step 2: each root's change in profit, also to each group that names the root, and its contracts' quantities summed
        foreach (RootSeries rootSeries in Volatile.Read(ref _rootSeries))
        {
            AddToGroups(groupSeriesArray, rootSeries.Root, rootSeries.ProfitChange);
            AppendChange(rootSeries.ProfitSeries, timestamp, ref rootSeries.ProfitChange);
            AppendIfChanged(rootSeries.PositionSeries, timestamp, rootSeries.Quantity);
            rootSeries.Quantity = 0;
        }

        // Step 3: each group's change in profit
        foreach (GroupSeries groupSeries in groupSeriesArray)
            AppendChange(groupSeries.ProfitSeries, timestamp, ref groupSeries.ProfitChange);

        // Step 4: and the book's change in profit
        AppendChange(_profitSeries, timestamp, ref bookProfitChange);
    }

    /// Adds a root's or a contract's change in profit to every group that names it.
    private static void AddToGroups(GroupSeries[] groupSeriesArray, string memberName, double profitChange)
    {
        foreach (GroupSeries groupSeries in groupSeriesArray)
        {
            if (Array.IndexOf(groupSeries.MemberNames, memberName) >= 0)
                groupSeries.ProfitChange += profitChange;
        }
    }

    /// Appends this value if it differs from the series' last; returns the change, 0 when there is none or it is not a number (an
    /// open position with no quote has no profit figure, and waits for a later pass).
    private static double AppendIfChanged(Series<Point> series, Timestamp timestamp, double value)
    {
        double change = value - series.Value.Value;
        if (!double.IsFinite(change) || change == 0)
            return 0;
        series.Append(new Point(timestamp, value));
        return change;
    }

    /// Appends the series' last value plus this change, if there is one, and clears the change.
    private static void AppendChange(Series<Point> series, Timestamp timestamp, ref double change)
    {
        if (change == 0)
            return;
        series.Append(new Point(timestamp, series.Value.Value + change));
        change = 0;
    }
}
