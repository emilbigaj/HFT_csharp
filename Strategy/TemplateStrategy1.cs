using Calendar;
using Data;
using Execution;
using Provider;
using System;
using System.Threading;
using Tools;

namespace Strategy;

/// The template of a strategy that quotes a future's second month off its own mid and the front month's lead: when the front month
/// has moved more than the second, the second tends to follow, so a regression of the second month's next move on the smoothed
/// difference of the two months' moves predicts where its mid is going, and a TemplateLadderAlgo quotes around the mid plus that
/// prediction; from three days before the front month's flat-by, when the second is about to become the front, it only reduces, and
/// so it does around corn reports. The scenario gives it the front month and it finds the second. It shows statistics sampled once a
/// second by a timer and previewed between samples (GetPoint), algo behaviours, the trading-status event, and the contract calendar's
/// flat-by and the report calendar setting reminders; TemplateStrategy0 shows the rest. Its client is its own, named by the scenario.
/// Copy it to start such a strategy. Cold path: startup.
internal sealed class TemplateStrategy1(Scenario scenario, FileSystemPath clientDirectoryPath) : Strategy(scenario, clientDirectoryPath)
{
    /// Quotes the month after front off its own mid and front's lead, up to maximumPosition lots either way; returns that month.
    public Future AddSecondMonth(Future front, int maximumPosition)
    {
        // Step 1: the month's model and algo, and its limits in a backtest, so TryTarget clips to them
        Future second = GetNextMonth(front);
        SecondMonth secondMonth = new SecondMonth(this, front, second, maximumPosition);
        SetRiskLimit(second, maxOrderQuantity: 1, maxPositionQuantity: maximumPosition);

        // Step 2: the events that run it: the books and the trading status on the strategy thread, the front month's flat-by and the
        // corn reports on the Clock thread
        front.MarketByPriceChanged += secondMonth.OnBookChanged;
        second.MarketByPriceChanged += secondMonth.OnBookChanged;
        second.TradingStatusUpdateEvent += secondMonth.OnTradingStatusUpdate;
        ContractEventFilter frontFlatByFilter = new() { ContractEventTypes = new Bitset64<ContractEventType>().With(ContractEventType.FlatBy) };
        frontFlatByFilter.InstrumentIds.Set(front.InstrumentId);
        Scenario.CalendarFeed.ContractEvents.Subscribe(frontFlatByFilter, secondMonth.OnFrontFlatBy);
        ReportEventFilter cornReportFilter = new() { Commodities = new Bitset64<Commodity>().With(Commodity.Corn) };
        Scenario.CalendarFeed.ReportEvents.Subscribe(cornReportFilter, secondMonth.OnCornReport);
        return second;
    }

    /// A second month quoted off its own mid and the front month's lead, sampled once a second. Each second it takes the front
    /// month's mid move less the second month's and smooths it into a mean; a regression takes the second month's move over each
    /// second on that mean at its start, and a standard deviation its error before each sample moves it. Between samples the mean is
    /// previewed with the moves so far (GetPoint): the fair value is the second month's mid plus the regression's point for the mean
    /// now, and the half spread is the regression's error. While the second month's one-second volatility is above six ticks its
    /// ladder's levels are two ticks apart. From three days before the front month's flat-by, and from a minute before a corn report
    /// to five minutes after, it is reduce only. A timer asks for each sample and the next book change takes it, so the statistics stay
    /// on the strategy thread (see Spec.md "A strategy's own book"). Runs on the strategy thread, once per change of either book. Hot
    /// path: no allocation after construction.
    private sealed class SecondMonth
    {
        private const int s_halfLifeSeconds = 300;   // the model's statistics' half-life: five minutes of one-second samples
        private const int s_volatilityHalfLifeSeconds = 60;   // the volatility's half-life: a minute of one-second samples
        private const double s_volatilitySpikeTicks = 6;      // a one-second volatility above this widens the ladder
        private static readonly Duration s_flatByLead = Duration.FromDays(3);   // reduce only from this long before the front month's flat-by
        private static readonly Duration s_reportLead = Duration.FromMinutes(1);   // reduce only from this long before a corn report...
        private static readonly Duration s_reportLag = Duration.FromMinutes(5);    // ...until this long after it

        private readonly Future _front;
        private readonly Position _position;               // the second month's
        private readonly TemplateLadderAlgo _templateLadderAlgo;
        private readonly Markouts _markouts;               // the second month's position's, which carry the fair value
        private readonly Mean _frontLessSecondMean;        // the front month's one-second mid move less the second month's, smoothed, in price
        private readonly Regression _secondRegression;     // the second month's one-second move on _frontLessSecondMean at its start, in price
        private readonly StdDev _errorStdDev;              // the second month's one-second move less the regression's prediction before it, in price
        private readonly StdDev _volatilityStdDev;         // the second month's one-second move, in ticks
        private Action<Timestamp> _sampled = delegate { };   // raised at each sample: the charts' clock
        private long _sampleDueNanoseconds;                // the timer's last second, written on the Clock thread (Volatile); 0 = none yet
        private long _lastSampleNanoseconds;               // the second the last sample took; 0 = none yet
        private double _lastFrontMidPrice = double.NaN;    // the two mids at the last sample; NaN after a trading-status change
        private double _lastSecondMidPrice = double.NaN;

        /// Makes the month's algo, statistics, charts and sampling timer through its strategy, which saves the statistics in its
        /// client's folder; live, each carries on from its files' last points.
        public SecondMonth(TemplateStrategy1 templateStrategy1, Future front, Future second, int maximumPosition)
        {
            // Step 1: the algo on the second month's position, and the statistics
            _front = front;
            _position = templateStrategy1.GetPosition(second);
            _templateLadderAlgo = new TemplateLadderAlgo(templateStrategy1, _position, maximumPosition);
            _markouts = templateStrategy1.GetMarkouts(_position);
            _frontLessSecondMean = templateStrategy1.NewMean($"{second.ShortSymbol} Front Less Second", s_halfLifeSeconds);
            _secondRegression = templateStrategy1.NewRegression($"{second.ShortSymbol} On Front Less Second", ["Front Less Second"], s_halfLifeSeconds, ridge: 0);
            _errorStdDev = templateStrategy1.NewStdDev($"{second.ShortSymbol} Error", s_halfLifeSeconds);
            _volatilityStdDev = templateStrategy1.NewStdDev($"{second.ShortSymbol} Volatility 1s Ticks", s_volatilityHalfLifeSeconds);

            // Step 2: the charts, drawn at each sample, and the timer that asks for a sample each second
            templateStrategy1.NewSeries($"{second.ShortSymbol} Fair Value", ref _sampled, () => _templateLadderAlgo.FairValuePrice);
            templateStrategy1.NewSeries($"{second.ShortSymbol} Half Spread", ref _sampled, () => _templateLadderAlgo.HalfSpreadPrice);
            new TickTocker($"{second.ShortSymbol} Sample", (int)Frequency.Second, OnSecond);
        }

        /// Prices the second month off this change and requotes; the ladder's levels are two ticks apart while the month is volatile.
        public void OnBookChanged()
        {
            PriceSecondMonth(out double fairValuePrice, out double halfSpreadPrice);
            _markouts.FairValuePrice = fairValuePrice;
            bool isVolatilitySpike = _templateLadderAlgo.SetBehaviour(AlgoBehaviour.Widen, AlgoBehaviourReason.VolatilitySpike, _volatilityStdDev > s_volatilitySpikeTicks);
            _templateLadderAlgo.TicksBetweenLevels = isVolatilitySpike ? 2 : 1;
            _templateLadderAlgo.Requote(fairValuePrice, halfSpreadPrice);
        }

        /// Sets a reminder three days before the front month's flat-by that turns reduce only on; at once if that time has passed. Clock thread.
        public void OnFrontFlatBy(in ContractEvent frontFlatBy)
        {
            Clock.AddReminder(new Reminder(frontFlatBy.CalendarEventHeader.Timestamp - s_flatByLead, timestamp =>
            {
                _templateLadderAlgo.SetBehaviour(AlgoBehaviour.ReduceOnly, AlgoBehaviourReason.FlatBy, isActive: true);
            }));
        }

        /// Sets reminders that turn reduce only on a minute before a corn report and off five minutes after; at once if those times have
        /// passed. Clock thread.
        public void OnCornReport(in ReportEvent cornReport)
        {
            Clock.AddReminder(new Reminder(cornReport.CalendarEventHeader.Timestamp - s_reportLead, timestamp =>
            {
                _templateLadderAlgo.SetBehaviour(AlgoBehaviour.ReduceOnly, AlgoBehaviourReason.ReportEvent, isActive: true);
            }));
            Clock.AddReminder(new Reminder(cornReport.CalendarEventHeader.Timestamp + s_reportLag, timestamp =>
            {
                _templateLadderAlgo.SetBehaviour(AlgoBehaviour.ReduceOnly, AlgoBehaviourReason.ReportEvent, isActive: false);
            }));
        }

        /// Skips the moves across a close or a halt: they are no moves to follow.
        public void OnTradingStatusUpdate(in TradingStatusUpdate tradingStatusUpdate) => _lastFrontMidPrice = _lastSecondMidPrice = double.NaN;

        /// Once a second: asks for a sample at the next book change. Clock thread.
        private void OnSecond(Timestamp timestamp) => Volatile.Write(ref _sampleDueNanoseconds, timestamp.NanosSinceEpoch);

        // The fair value and the half spread, after the sample the timer asked for, if any; NaN while a book is unquoted (the algo labelled
        // Pull) or a statistic is not yet initialized (Wait)
        private void PriceSecondMonth(out double fairValuePrice, out double halfSpreadPrice)
        {
            // Step 1: the two mids, the second month's without our orders; without both the month pulls
            fairValuePrice = halfSpreadPrice = double.NaN;
            bool isSecondQuoted = _position.TryGetQuote(out Quote secondQuote);
            bool isFrontQuoted = _front.TryGetQuote(out Quote frontQuote);

            if (_templateLadderAlgo.SetBehaviour(AlgoBehaviour.Pull, AlgoBehaviourReason.InvalidQuote, !isSecondQuoted || !isFrontQuoted))
                return;

            // Step 2: the sample the timer asked for since the last one
            long sampleDueNanoseconds = Volatile.Read(ref _sampleDueNanoseconds);
            if (sampleDueNanoseconds != _lastSampleNanoseconds)
                Sample(new Timestamp(sampleDueNanoseconds), frontQuote.MidPrice, secondQuote.MidPrice);

            // Step 3: until the statistics are initialized the month waits; then the second month's mid plus the regression's point for
            // the mean now, and the regression's error
            bool isModelReady = _frontLessSecondMean.IsInitialized && _secondRegression.IsInitialized && _errorStdDev.IsInitialized && _volatilityStdDev.IsInitialized;
            if (_templateLadderAlgo.SetBehaviour(AlgoBehaviour.Wait, AlgoBehaviourReason.Initializing, !isModelReady))
                return;

            double frontLessSecondPrice = _frontLessSecondMean.GetPoint(GetFrontLessSecondMovePrice(frontQuote.MidPrice, secondQuote.MidPrice)).Mean;   // as if the second ended now
            fairValuePrice = secondQuote.MidPrice + _secondRegression.GetPoint(new ReadOnlySpan<double>(in frontLessSecondPrice));
            halfSpreadPrice = _errorStdDev;
        }

        // One sample of each statistic over the second just ended, then the charts
        private void Sample(Timestamp sampleTimestamp, double frontMidPrice, double secondMidPrice)
        {
            // Step 1: the regression's error before this sample moves it, the second month's move over the second on the mean at its
            // start, then the second's difference into the mean, and the second month's move in ticks
            double frontLessSecondPrice = _frontLessSecondMean;
            ReadOnlySpan<double> regressionInputs = new ReadOnlySpan<double>(in frontLessSecondPrice);
            double secondMovePrice = secondMidPrice - _lastSecondMidPrice;
            _errorStdDev.OnValue(sampleTimestamp, secondMovePrice - _secondRegression.GetPoint(regressionInputs));
            _secondRegression.OnValues(sampleTimestamp, regressionInputs, secondMovePrice);
            _frontLessSecondMean.OnValue(sampleTimestamp, GetFrontLessSecondMovePrice(frontMidPrice, secondMidPrice));
            _volatilityStdDev.OnValue(sampleTimestamp, secondMovePrice / _position.Instrument.TickSize);
            _lastSampleNanoseconds = sampleTimestamp.NanosSinceEpoch;
            _lastFrontMidPrice = frontMidPrice;
            _lastSecondMidPrice = secondMidPrice;

            // Step 2: the charts
            _sampled(sampleTimestamp);
        }

        // The front month's mid move since the last sample less the second month's; NaN after a trading-status change
        private double GetFrontLessSecondMovePrice(double frontMidPrice, double secondMidPrice) => (frontMidPrice - _lastFrontMidPrice) - (secondMidPrice - _lastSecondMidPrice);
    }
}
