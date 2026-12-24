
using Data;
using Provider;
using Tools;
using Strategy;
using Execution;
using System.Diagnostics;
using System;
using System.Collections.Generic;

namespace Testing;



// Why no profit series of its own: the library's ProfitSeries records every position's profit by contract, by root and in total
public class TestingStrategy : Strategy.Strategy
{
    public TestingStrategy(Scenario scenario, FileSystemPath clientDirectoryPath) : base(scenario, clientDirectoryPath)
    {
        _latency = NewSeries<Point>("Latency");
    }

    private readonly Series<Point> _latency;

    public void OnFuture(Future future, Future lead, Future? friend = null)
    {
        if (friend == null)
            friend = lead;
        if (future == null || lead == null || friend == null)
            return;
        Position position = GetPosition(future, OrderIdAllocator.MaxOrdersPerPosition);   // Make rests up to 20 orders

        Make makeQuote = new Make(position, Client, lead, friend);


        // Hook up the flush handler. This fires automatically when ReadSocket() hits its Dispose().
        Latency.OnFlush += (ReadOnlySpan<LatencyRecord> records) =>
        {
            long anchorTicks = Stopwatch.GetTimestamp();
            Timestamp now = Clock.Now;
            foreach (ref readonly LatencyRecord record in records)
            {
                long ticksAgo = anchorTicks - record.StartTicks;
                long nanosAgo = (long)(ticksAgo * Latency.NanosPerTick);
                Timestamp startTimestamp = now.AddNanoseconds(-nanosAgo);

                if (record.CallId == (int)CallId.InstrumentOnMarketByPrice)
                {
                    _latency.Append(new Point(startTimestamp, record.TotalDuration.TotalMicroseconds));
                    return;
                }
            }
        };


        lead.GenericTickChanged += (in Tick tick) =>
        {
            if (tick.TickHeader.GenericTickType == GenericTickType.Settlement)
                Console.WriteLine(tick.As<SettlementUpdate>());
        };

        position.PositionChanged += (in PositionHeader header) =>
        {
            using Latency latency = new Latency((int)CallId.InstrumentOnMarketByPrice);
            makeQuote.Execute();
        };

        lead.QuoteChanged += () =>
        {
            using Latency latency = new Latency((int)CallId.InstrumentOnMarketByPrice);
            makeQuote.Execute();
        };
    }


    public void OnSpread(Spread spread)
    {
        Future @long = (Future)spread.Long;
        Future @short = (Future)spread.Short;

        Position spreadPosition = GetPosition(spread);
        Position longPosition = GetPosition(@long);
        Position shortPosition = GetPosition(@short);

        MakeSpread make = new MakeSpread(spreadPosition, Client, @long, @short);
        Exit exitLong = new Exit(Client, longPosition);
        Exit exitShort = new Exit(Client, shortPosition);

        spread.MarketByPriceChanged += () =>
        {
            make.Execute();
        };
        @long.QuoteChanged += () =>
        {
            //exitLong.Execute();
        };
        @short.QuoteChanged += () =>
        {
            //exitShort.Execute();
        };
        
    }
}
