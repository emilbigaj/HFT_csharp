using Calendar;
using Data;
using Execution;
using Provider;
using System;
using System.Threading;
using Tools;

namespace Strategy;

/// The template of a strategy that prices a market off related ones: per soybean contract month, the crush (a bushel's meal and oil
/// less the bushel) gives the soybeans' fair value from the soybean meal and oil of the same maturity, a regression's error and the
/// soybeans' volatility give the half spread, and a TemplateLadderAlgo quotes the soybeans around them; from a minute before a soy
/// report or a weather-model run to a minute after, it pulls, and from three days before a month's flat-by it only reduces, its fair
/// value creeping a tick an hour toward flat. The scenario gives it the soybean months. It shows the statistics and charts sampled each
/// second of exchange time, the markout durations, the trading-status event, and the report, weather and contract calendars setting
/// reminders; TemplateStrategy1 shows the rest. Its client is its own, named by the scenario. Copy it to start such a strategy.
/// Cold path: startup.
internal sealed class TemplateStrategy0 : Strategy
{
    private const string s_exchange = "XCBT";

    /// Markouts from a second before each fill to a minute after, set before the first GetPosition.
    public TemplateStrategy0(Scenario scenario, FileSystemPath clientDirectoryPath) : base(scenario, clientDirectoryPath) =>
        MarkoutDurations = [Duration.FromSeconds(-1), Duration.Zero, Duration.FromSeconds(1), Duration.FromSeconds(10), Duration.FromMinutes(1)];

    /// Quotes soybean off the soybean meal and oil of its contract month (or the next they list), up to maximumPosition lots either way.
    public void AddSoybeanCrush(Future soybean, int maximumPosition)
    {
        // Step 1: the month's model and algo, and its limits in a backtest, so TryTarget clips to them
        Future soybeanMeal = GetFuture(s_exchange, "ZM", soybean.Contract);
        Future soybeanOil = GetFuture(s_exchange, "ZL", soybean.Contract);
        SoybeanCrush soybeanCrush = new SoybeanCrush(this, soybean, soybeanMeal, soybeanOil, maximumPosition);
        SetRiskLimit(soybean, maxOrderQuantity: 1, maxPositionQuantity: maximumPosition);

        // Step 2: the events that run it: the books and the trading status on the strategy thread, the soybeans' flat-by, the soy
        // reports and the weather runs of the two models grain trades on, on the Clock thread
        soybean.MarketByPriceChanged += soybeanCrush.OnBookChanged;
        soybeanMeal.MarketByPriceChanged += soybeanCrush.OnBookChanged;
        soybeanOil.MarketByPriceChanged += soybeanCrush.OnBookChanged;
        soybean.TradingStatusUpdateEvent += soybeanCrush.OnTradingStatusUpdate;
        ContractEventFilter soybeanFlatByFilter = new() { ContractEventTypes = new Bitset64<ContractEventType>().With(ContractEventType.FlatBy) };
        soybeanFlatByFilter.InstrumentIds.Set(soybean.InstrumentId);
        Scenario.CalendarFeed.ContractEvents.Subscribe(soybeanFlatByFilter, soybeanCrush.OnSoybeanFlatBy);
        ReportEventFilter soyReportFilter = new() { Commodities = new Bitset64<Commodity>().With(Commodity.Soybeans).With(Commodity.SoybeanMeal).With(Commodity.SoybeanOil) };
        Scenario.CalendarFeed.ReportEvents.Subscribe(soyReportFilter, soybeanCrush.OnSoyReport);
        WeatherEventFilter weatherRunFilter = new() { WeatherModels = new Bitset64<WeatherModel>().With(WeatherModel.Gfs).With(WeatherModel.EcmwfHres) };
        Scenario.CalendarFeed.WeatherEvents.Subscribe(weatherRunFilter, soybeanCrush.OnWeatherRun);
    }

    /// One soybean contract month priced off the meal and oil of its maturity through the crush: a 60-lb bushel yields 44 lb of meal
    /// and 11 lb of oil, and the crush is their value less the bushel's. The fair value is the meal's and oil's value less the crush's
    /// mean; the half spread is the error of a regression of the soybean mid on the meal and oil mids times the soybeans' volatility,
    /// both in ticks. The statistics are sampled at the first book change of each second of exchange time. From a minute before a soy
    /// report or a weather run to a minute after it pulls. From three days before its flat-by it is reduce only and creeps: each hour
    /// its fair value moves another tick toward flat, down for a long and up for a short. Runs on the strategy thread, once per change
    /// of any of the three books. Hot path: no allocation after construction.
    private sealed class SoybeanCrush
    {
        private const int s_halfLifeSeconds = 600;               // the statistics' half-life, in one-second samples
        private const double s_mealShortTonsPerBushel = 0.022;   // 44 lb of meal a bushel, in the 2,000-lb short tons meal is priced by
        private const double s_oilPoundsPerBushel = 11;          // 11 lb of oil a bushel
        private static readonly Duration s_eventLead = Duration.FromMinutes(1);   // pull from this long before a soy report or a weather run...
        private static readonly Duration s_eventLag = Duration.FromMinutes(1);    // ...until this long after it
        private static readonly Duration s_flatByLead = Duration.FromDays(3);     // reduce only and creep from this long before the soybeans' flat-by

        private readonly Position _position;              // the soybeans'
        private readonly Future _soybeanMeal;
        private readonly Future _soybeanOil;
        private readonly double _mealPriceFactor;         // a bushel's meal in the soybeans' price, per point of the meal's: 2.2 (cents a bushel per dollar a ton)
        private readonly double _oilPriceFactor;          // a bushel's oil in the soybeans' price, per point of the oil's: 11 (cents a bushel per cent a pound)
        private readonly TemplateLadderAlgo _templateLadderAlgo;
        private readonly Markouts _markouts;              // the soybeans' position's, which carry the fair value
        private readonly Mean _crushMean;                 // a bushel's meal and oil less the soybean mid, in price
        private readonly Regression _soybeanRegression;   // the soybean mid on the meal's and the oil's, in price
        private readonly StdDev _errorStdDev;             // the soybean mid less the regression's price, in ticks
        private readonly StdDev _volatilityStdDev;        // the soybean mid's change from one sample to the next, in ticks
        private Action<Timestamp> _sampled = delegate { };   // raised at each sample: the charts' clock
        private Timestamp _nextSampleTimestamp = Timestamp.MinValue;   // the next whole second of exchange time; MinValue = sample at the next change
        private double _lastSampleMidPrice = double.NaN;  // the soybean mid at the last sample; NaN after a trading-status change
        private int _creepTicks;                          // ticks the fair value has crept toward flat, written by the Clock thread's timer (Volatile)

        /// Makes the month's algo, statistics and charts through its strategy, which saves them in its client's folder; live, each
        /// statistic carries on from its file's last point.
        public SoybeanCrush(TemplateStrategy0 templateStrategy0, Future soybean, Future soybeanMeal, Future soybeanOil, int maximumPosition)
        {
            // Step 1: a bushel's meal and oil in the soybeans' price; a price point is worth the point value over the contract size a unit
            double soybeanUnitPointValue = soybean.PointValue / soybean.Multiplier;   // 0.01 dollars a bushel: soybeans are priced in cents
            _mealPriceFactor = s_mealShortTonsPerBushel * (soybeanMeal.PointValue / soybeanMeal.Multiplier) / soybeanUnitPointValue;
            _oilPriceFactor = s_oilPoundsPerBushel * (soybeanOil.PointValue / soybeanOil.Multiplier) / soybeanUnitPointValue;

            // Step 2: the algo on the soybeans' position, and the statistics
            _position = templateStrategy0.GetPosition(soybean);
            _soybeanMeal = soybeanMeal;
            _soybeanOil = soybeanOil;
            _templateLadderAlgo = new TemplateLadderAlgo(templateStrategy0, _position, maximumPosition);
            _markouts = templateStrategy0.GetMarkouts(_position);
            _crushMean = templateStrategy0.NewMean($"{soybean.ShortSymbol} Crush", s_halfLifeSeconds);
            _soybeanRegression = templateStrategy0.NewRegression($"{soybean.ShortSymbol} On Meal And Oil", ["Meal", "Oil"], s_halfLifeSeconds, ridge: 0);
            _errorStdDev = templateStrategy0.NewStdDev($"{soybean.ShortSymbol} Error Ticks", s_halfLifeSeconds);
            _volatilityStdDev = templateStrategy0.NewStdDev($"{soybean.ShortSymbol} Volatility 1s Ticks", s_halfLifeSeconds);

            // Step 3: the charts, drawn at each sample, and the timer that creeps each hour
            templateStrategy0.NewSeries($"{soybean.ShortSymbol} Fair Value", ref _sampled, () => _templateLadderAlgo.FairValuePrice);
            templateStrategy0.NewSeries($"{soybean.ShortSymbol} Half Spread", ref _sampled, () => _templateLadderAlgo.HalfSpreadPrice);
            new TickTocker($"{soybean.ShortSymbol} Creep", Milliseconds.Hour, OnHour);
        }

        /// Prices the soybeans off this change and requotes.
        public void OnBookChanged()
        {
            PriceSoybeans(out double fairValuePrice, out double halfSpreadPrice);
            _markouts.FairValuePrice = fairValuePrice;
            _templateLadderAlgo.Requote(fairValuePrice, halfSpreadPrice);
        }

        /// Sets a reminder three days before the soybeans' flat-by that turns reduce only and creep on; at once if that time has passed.
        /// Clock thread.
        public void OnSoybeanFlatBy(in ContractEvent soybeanFlatBy)
        {
            Clock.AddReminder(new Reminder(soybeanFlatBy.CalendarEventHeader.Timestamp - s_flatByLead, timestamp =>
            {
                _templateLadderAlgo.SetBehaviour(AlgoBehaviour.ReduceOnly, AlgoBehaviourReason.FlatBy, isActive: true);
                _templateLadderAlgo.SetBehaviour(AlgoBehaviour.Creep, AlgoBehaviourReason.FlatBy, isActive: true);
            }));
        }

        /// Sets reminders that pull a minute before a soy report and stop a minute after; at once if those times have passed. Clock thread.
        public void OnSoyReport(in ReportEvent soyReport) => AddPullReminders(soyReport.CalendarEventHeader.Timestamp, AlgoBehaviourReason.ReportEvent);

        /// Sets reminders that pull a minute before a weather run and stop a minute after; at once if those times have passed. Clock thread.
        public void OnWeatherRun(in WeatherEvent weatherRun) => AddPullReminders(weatherRun.CalendarEventHeader.Timestamp, AlgoBehaviourReason.WeatherEvent);

        /// Starts the volatility afresh: a mid across a close or a halt is no one-second move.
        public void OnTradingStatusUpdate(in TradingStatusUpdate tradingStatusUpdate) => _lastSampleMidPrice = double.NaN;

        /// Once an hour while Creep is on: the fair value creeps another tick toward flat. Clock thread.
        private void OnHour(Timestamp timestamp)
        {
            if (_templateLadderAlgo.IsBehaviourActive(AlgoBehaviour.Creep))
                Volatile.Write(ref _creepTicks, _creepTicks + 1);
        }

        // The fair value and the half spread, after a sample at a new second; NaN while a book is unquoted (the algo labelled Pull) or a
        // statistic is not yet initialized (Wait)
        private void PriceSoybeans(out double fairValuePrice, out double halfSpreadPrice)
        {
            // Step 1: the three mids, the soybeans' without our orders, and a bushel's meal and oil in the soybeans' price; without all
            // three the month pulls
            fairValuePrice = halfSpreadPrice = double.NaN;
            bool isSoybeanQuoted = _position.TryGetQuote(out Quote soybeanQuote);
            bool isSoybeanMealQuoted = _soybeanMeal.TryGetQuote(out Quote soybeanMealQuote);
            bool isSoybeanOilQuoted = _soybeanOil.TryGetQuote(out Quote soybeanOilQuote);

            if (_templateLadderAlgo.SetBehaviour(AlgoBehaviour.Pull, AlgoBehaviourReason.InvalidQuote, !isSoybeanQuoted || !isSoybeanMealQuoted || !isSoybeanOilQuoted))
                return;
            Span<double> regressionInputs = stackalloc double[] { soybeanMealQuote.MidPrice, soybeanOilQuote.MidPrice };
            double mealAndOilPrice = _mealPriceFactor * soybeanMealQuote.MidPrice + _oilPriceFactor * soybeanOilQuote.MidPrice;

            // Step 2: a sample at the first change of each second of exchange time, the newest of the three books'
            // Why exchange time: a backtest samples where the live run did, and no timer touches this thread's state
            Timestamp exchangeTimestamp = _position.Instrument.MarketByPrice.ExchangeTimestamp.Max(_soybeanMeal.MarketByPrice.ExchangeTimestamp).Max(_soybeanOil.MarketByPrice.ExchangeTimestamp);
            if (exchangeTimestamp >= _nextSampleTimestamp)
                Sample(exchangeTimestamp, soybeanQuote.MidPrice, mealAndOilPrice, regressionInputs);

            // Step 3: until the statistics are initialized the month waits; then the meal and oil less the crush's mean plus the creep,
            // and the error times the volatility
            bool isModelReady = _crushMean.IsInitialized && _soybeanRegression.IsInitialized && _errorStdDev.IsInitialized && _volatilityStdDev.IsInitialized;
            if (_templateLadderAlgo.SetBehaviour(AlgoBehaviour.Wait, AlgoBehaviourReason.Initializing, !isModelReady))
                return;

            fairValuePrice = mealAndOilPrice - _crushMean + GetCreepPrice();
            halfSpreadPrice = _errorStdDev * _volatilityStdDev * _position.Instrument.TickSize;   // ticks × ticks, read as ticks (see the class)
        }

        // One sample of each statistic, then the charts
        private void Sample(Timestamp exchangeTimestamp, double soybeanMidPrice, double mealAndOilPrice, ReadOnlySpan<double> regressionInputs)
        {
            // Step 1: the next sample at the next whole second
            _nextSampleTimestamp = (exchangeTimestamp + Duration.FromNanoseconds(1)).RoundUpSeconds(1);

            // Step 2: the crush, the regression's error before this sample moves it, the regression, and the mid's move since the last sample
            double tickSize = _position.Instrument.TickSize;
            double regressionPrice = _soybeanRegression.GetPoint(regressionInputs);   // NaN until the betas solve
            _crushMean.OnValue(exchangeTimestamp, mealAndOilPrice - soybeanMidPrice);
            _errorStdDev.OnValue(exchangeTimestamp, (soybeanMidPrice - regressionPrice) / tickSize);
            _soybeanRegression.OnValues(exchangeTimestamp, regressionInputs, soybeanMidPrice);
            _volatilityStdDev.OnValue(exchangeTimestamp, (soybeanMidPrice - _lastSampleMidPrice) / tickSize);
            _lastSampleMidPrice = soybeanMidPrice;

            // Step 3: the charts
            _sampled(exchangeTimestamp);
        }

        // The creep toward flat, a tick for each hour of creeping: down for a long, up for a short, none when flat
        // Why no sequence check: the quantity is one int, read whole, and only its sign is used
        private double GetCreepPrice() => -Math.Sign(_position.PositionHeader.GetReadonlyRef().Quantity) * Volatile.Read(ref _creepTicks) * _position.Instrument.TickSize;

        // Pull, for this reason, from s_eventLead before the event to s_eventLag after it; at once if those times have passed
        private void AddPullReminders(Timestamp eventTimestamp, AlgoBehaviourReason algoBehaviourReason)
        {
            Clock.AddReminder(new Reminder(eventTimestamp - s_eventLead, timestamp =>
            {
                _templateLadderAlgo.SetBehaviour(AlgoBehaviour.Pull, algoBehaviourReason, isActive: true);
            }));
            Clock.AddReminder(new Reminder(eventTimestamp + s_eventLag, timestamp =>
            {
                _templateLadderAlgo.SetBehaviour(AlgoBehaviour.Pull, algoBehaviourReason, isActive: false);
            }));
        }
    }
}
