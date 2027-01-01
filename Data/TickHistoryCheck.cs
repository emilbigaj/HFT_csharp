using System;
using System.Runtime.InteropServices;
using Tools;

namespace Data;

/// Reads an order file back, its contract's trading status beside it, through the market the simulator plays it through, and throws at the
/// first rule it breaks (see Spec.md "Broken tick data"). A converter runs it on each day it has written, before that day counts as done; a
/// new data source's files go through it once. Cold path.
public static class TickHistoryCheck
{
    /// Checks this order file over [begin, end), begin at a midnight, and returns how many messages it read. genericTickHistory gives the
    /// trading status; null for a source that has none, and then crossings are not judged. Throws InvalidDataException naming the contract
    /// or the file, the time and the rule.
    public static long ThrowIfBroken(TickHistory marketByOrderHistory, TickHistory? genericTickHistory, Timestamp begin, Timestamp end)
    {
        // Step 1: the files over the window, and the market they are played through
        using TickHistoryReader marketByOrderReader = new TickHistoryReader(marketByOrderHistory, begin, end);
        using TickHistoryReader? genericTickReader = genericTickHistory == null ? null : new TickHistoryReader(genericTickHistory, begin, end);
        RecordedMarket recordedMarket = new RecordedMarket(marketByOrderHistory.Symbology.Symbol);
        NoPriceLevelChanged noPriceLevelChanged = default;
        bool _hasTradingStatus = TryReadTradingStatus(genericTickReader, out TradingStatusUpdate _tradingStatusUpdate);

        // Step 2: every message in time order, a status before the order messages of its time
        byte[] _buffer = new byte[1 << 16];
        long _messageCount = 0;
        while (marketByOrderReader.MoveNext(_buffer, out TickType _) is int size and > 0)
        {
            if (size > _buffer.Length)   // a midnight's full book: megabytes in a busy contract
                Array.Resize(ref _buffer, Tools.Tools.NextPowerOfTwo(size));
            Span<byte> message = _buffer.AsSpan(0, size);
            ref readonly MarketByOrder marketByOrder = ref marketByOrderReader.ReadMarketByOrder(message);
            while (_hasTradingStatus && _tradingStatusUpdate.TickHeader.ExchangeTimestamp <= marketByOrder.TickHeader.ExchangeTimestamp)
            {
                recordedMarket.OnTradingStatus(in _tradingStatusUpdate);
                _hasTradingStatus = TryReadTradingStatus(genericTickReader, out _tradingStatusUpdate);
            }
            recordedMarket.Apply(message, ref noPriceLevelChanged);
            _messageCount++;
        }

        // Step 3: what the last event left stands to the end
        recordedMarket.ThrowIfCrossedWhileOpen(end);
        return _messageCount;
    }

    // The next trading status in the file; false at its end or without a file.
    private static bool TryReadTradingStatus(TickHistoryReader? genericTickReader, out TradingStatusUpdate tradingStatusUpdate)
    {
        Span<byte> dst = stackalloc byte[64];
        while (genericTickReader != null && genericTickReader.MoveNext(dst, out TickType _) > 0)
        {
            ref readonly Tick tick = ref genericTickReader.ReadTick(dst);
            if (tick.TickHeader.GenericTickType == GenericTickType.TradingStatus)
            {
                tradingStatusUpdate = tick.As<TradingStatusUpdate>();
                return true;
            }
        }
        tradingStatusUpdate = default;
        return false;
    }
}
