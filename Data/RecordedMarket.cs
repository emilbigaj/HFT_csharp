using System;
using System.IO;
using System.Runtime.InteropServices;
using Tools;

namespace Data;

/// One contract's market as its tick files tell it: the full-depth book built from its orders, the 64-tick book over it and the exchange's
/// trading status. It holds the rules good data never breaks: every order message fits the book, and the book is never crossed while the
/// market is open. It throws at the first one broken (see Spec.md "Broken tick data"). The simulator plays every recorded message through it
/// and TickHistoryCheck a written file, so what passes in one passes in the other. One thread: a backtest's clock thread or a converter's.
/// Cold path, never live; no allocation after construction.
public sealed class RecordedMarket
{
    private readonly string _symbol;   // names the contract in what it throws
    private readonly MarketByPriceFromOrders _marketByPriceFromOrders = new MarketByPriceFromOrders();   // the recorded orders' full depth
    private MarketByPrice64 _marketByPrice64 = new MarketByPrice64();   // the recorded market alone, without our orders: the window the converter keeps and refills
    private TradingStatus _tradingStatus;        // the exchange's recorded status; Unknown until the first
    private Timestamp _tradingStatusTimestamp;   // the exchange time it was last stated at

    public ref MarketByPrice64 MarketByPrice64 => ref _marketByPrice64;

    public RecordedMarket(string symbol) => _symbol = symbol;

    /// True while this side has any level in full depth.
    public bool HasLevels(Side side) => _marketByPriceFromOrders.HasLevels(side);

    /// The full-depth total at these ticks, beyond the book's window too; 0 where there is none.
    public int GetQuantity(Side side, int ticks) => _marketByPriceFromOrders.GetQuantity(side, ticks);

    /// The exchange states its trading status: a change, or a day's restatement. Throws if the book was left crossed while open until now.
    public void OnTradingStatus(in TradingStatusUpdate tradingStatusUpdate)
    {
        ThrowIfCrossedWhileOpen(tradingStatusUpdate.TickHeader.ExchangeTimestamp);
        _tradingStatus = tradingStatusUpdate.TradingStatus;
        _tradingStatusTimestamp = tradingStatusUpdate.TickHeader.ExchangeTimestamp;
    }

    /// Applies one recorded order message, telling the receiver every level an update writes. Throws if it does not fit the book, or if
    /// the exchange event before it left the book crossed while the market was open.
    public void Apply<TPriceLevelChanged>(ReadOnlySpan<byte> message, ref TPriceLevelChanged priceLevelChanged)
        where TPriceLevelChanged : struct, IPriceLevelChanged
    {
        Timestamp exchangeTimestamp = MemoryMarshal.AsRef<TickHeader>(message).ExchangeTimestamp;
        ThrowIfCrossedWhileOpen(exchangeTimestamp);
        _marketByPriceFromOrders.Apply(message, ref _marketByPrice64, ref priceLevelChanged);
        if (!_marketByPriceFromOrders.IsValid)
            throw new InvalidDataException($"RecordedMarket.Apply: {_symbol}: the order message at {exchangeTimestamp} does not fit the book (a level went negative, an unknown action or more far prices than the list holds); if the far prices are real, widen PriceLevelsByTicks.s_defaultWidth, otherwise the tick file is broken, build it again from the raw data");
    }

    /// Throws if the last exchange event left the book crossed while the market was open, judged at this later time: the exchange matches
    /// such orders at once, so some of them were not there.
    public void ThrowIfCrossedWhileOpen(Timestamp timestamp)
    {
        // Why past both times: an event is every message with its time, and an opening uncrosses the book in messages with the opening's own time
        bool isEventComplete = timestamp > _marketByPrice64.ExchangeTimestamp && timestamp > _tradingStatusTimestamp;
        if (_tradingStatus == TradingStatus.Open && isEventComplete && _marketByPrice64.IsCrossed)
            throw new InvalidDataException($"RecordedMarket.ThrowIfCrossedWhileOpen: {_symbol}: the best bid {_marketByPrice64.BestBid.Ticks} at {_marketByPrice64.ExchangeTimestamp} is not below the best offer {_marketByPrice64.BestAsk.Ticks} while the market is open, so the tick file holds orders that were not there; build it again from the raw data");
    }
}
