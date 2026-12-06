using System;
using System.Threading;
using Data;
using Provider;
using Tools;

namespace Strategy;

/// The profit and position series of one client's book. For each contract it holds a position in, its profit ("Profit ES Dec26") and
/// its quantity ("Position ES Dec26"); for each root, the same two ("Profit ES", "Position ES"); for the whole book, its profit
/// ("Profit"). A point each time, at its Frequency, a value changed. A root's and the book's profit are running totals fed by changes,
/// never a sum of the positions held now, so a contract that has rolled out of the strategy keeps what it made in them; a root's
/// position is the sum of its contracts' quantities now, a quantity being a state, not a history (see Spec.md "Profit series"). One
/// per client: every strategy on the client adds its positions here. Positions are added on a strategy's thread and the pass runs on
/// the Clock thread; cold path, and it allocates only when a position is added.
public sealed class ProfitSeries
{
    private const string s_profitSeriesName = "Profit";       // the book's profit series; a root's and a contract's put their own name after it
    private const string s_positionSeriesName = "Position";   // a root's and a contract's quantity series, followed by its name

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

    private readonly Strategy _strategy;               // makes the series: the first strategy to get a position on this client
    private readonly Series<Point> _profitSeries;      // the whole book's
    private ContractSeries[] _contractSeries = [];     // replaced whole when a position is added: the Clock thread reads it while a strategy adds
    private RootSeries[] _rootSeries = [];             // replaced whole, as _contractSeries is

    public ProfitSeries(Strategy strategy)
    {
        _strategy = strategy;
        _profitSeries = strategy.NewSeries<Point>(s_profitSeriesName);
        new TickTocker(nameof(ProfitSeries), (int)Frequency.TotalMilliseconds, OnTickTock);
    }

    /// Starts recording this position's profit and quantity, the first time a strategy gets it; a spread's is left alone.
    public void Add(Position position)
    {
        // Step 1: a spread's fills land on its legs, so its own profit and quantity are always zero
        Instrument instrument = position.Instrument;
        if (instrument.IsLegged)
            return;

        // Step 2: its root's series, made the first time a contract of that root is added
        RootSeries? rootSeries = Array.Find(_rootSeries, existingRootSeries => existingRootSeries.Root == instrument.Root);
        if (rootSeries == null)
        {
            rootSeries = new RootSeries(instrument.Root, NewSeries(s_profitSeriesName, instrument.Root), NewSeries(s_positionSeriesName, instrument.Root));
            Volatile.Write(ref _rootSeries, [.. _rootSeries, rootSeries]);
        }

        // Step 3: its own series. Why the root first: the pass must never meet a contract whose root it does not write
        ContractSeries contractSeries = new ContractSeries(position, NewSeries(s_profitSeriesName, instrument.ShortSymbol), NewSeries(s_positionSeriesName, instrument.ShortSymbol), rootSeries);
        Volatile.Write(ref _contractSeries, [.. _contractSeries, contractSeries]);
    }

    private Series<Point> NewSeries(string seriesName, string name) => _strategy.NewSeries<Point>($"{seriesName} {name}");

    /// Once every Frequency: each position's profit and quantity go to its contract's series, its change in profit and its quantity
    /// to its root's, and its change in profit to the book's.
    private void OnTickTock(Timestamp timestamp)
    {
        // Step 1: each position against its contract series' last values
        double bookProfitChange = 0;
        foreach (ContractSeries contractSeries in Volatile.Read(ref _contractSeries))
        {
            Profit profit = contractSeries.Position.Profit;
            double profitChange = AppendIfChanged(contractSeries.ProfitSeries, timestamp, profit.Total);
            contractSeries.RootSeries.ProfitChange += profitChange;
            bookProfitChange += profitChange;
            AppendIfChanged(contractSeries.PositionSeries, timestamp, profit.Quantity);
            contractSeries.RootSeries.Quantity += profit.Quantity;
        }

        // Step 2: each root's change in profit, and its contracts' quantities summed
        foreach (RootSeries rootSeries in Volatile.Read(ref _rootSeries))
        {
            AppendChange(rootSeries.ProfitSeries, timestamp, ref rootSeries.ProfitChange);
            AppendIfChanged(rootSeries.PositionSeries, timestamp, rootSeries.Quantity);
            rootSeries.Quantity = 0;
        }

        // Step 3: and the book's change in profit
        AppendChange(_profitSeries, timestamp, ref bookProfitChange);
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
