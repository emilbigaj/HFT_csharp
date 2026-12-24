using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Data;
using Execution;
using Tools;

namespace Simulator;

/// Reads our own live orders' exchange events for one instrument from the audit trails the live strategies and their GUIs wrote:
/// each order's acks, cancels and fills with the exchange's own time (see Spec.md "Own orders"). One order can be in more than one
/// trail (a GUI's view of its principal's orders): its events are taken once. Cold path: a backtest's start.
public static class OwnOrderAudit
{
    /// The exchange events of symbol's own orders with exchange time in [begin, end), in exchange time order, from every audit
    /// trail at or below auditDirectoryPaths. Throws if those folders hold no trail of the window at all.
    public static List<OwnOrderEvent> ReadOwnOrderEvents(IReadOnlyList<string> auditDirectoryPaths, string symbol, double tickSize, Timestamp begin, Timestamp end)
    {
        // Step 1: the days of audit to read. Why from the day before begin: a replace is told from a new order by the order's earlier ack, which may be in that day's file
        DateTime firstDate = begin.ToDateTime.Date.AddDays(-1);
        DateTime lastDate = end.ToDateTime.Date;

        // Step 2: every trail's events of the symbol; a trail repeats what another holds, so each is taken as often as the trail holding it most does
        List<OwnOrderEvent> ownOrderEvents = new();
        Dictionary<OwnOrderEvent, int> countByEvent = new();
        Dictionary<OwnOrderEvent, int> trailCountByEvent = new();
        string symbolText = $"\"Symbol\":\"{symbol}\"";
        int _trailCount = 0;
        foreach (string auditDirectoryPath in auditDirectoryPaths)
        {
            foreach (List<string> auditFilePaths in GetTrails(auditDirectoryPath, firstDate, lastDate))
            {
                // Why oldest file first: an order's last acked state carries from one day's file into the next
                Dictionary<ulong, OrderState> lastStateByClientOrderId = new();
                trailCountByEvent.Clear();
                _trailCount++;
                foreach (string auditFilePath in auditFilePaths)
                {
                    foreach (string line in ReadLines(auditFilePath))
                    {
                        if (!line.Contains(symbolText, StringComparison.Ordinal) || !TryNewOwnOrderEvent(line, tickSize, lastStateByClientOrderId, out OwnOrderEvent ownOrderEvent))
                            continue;
                        int trailCount = trailCountByEvent.GetValueOrDefault(ownOrderEvent) + 1;
                        trailCountByEvent[ownOrderEvent] = trailCount;
                        if (trailCount <= countByEvent.GetValueOrDefault(ownOrderEvent))
                            continue;
                        countByEvent[ownOrderEvent] = trailCount;
                        ownOrderEvents.Add(ownOrderEvent);
                    }
                }
            }
        }

        // Step 3: no trail at all is a wrong folder or a wrong window, not a quiet day
        if (_trailCount == 0)
            throw new DirectoryNotFoundException($"OwnOrderAudit.ReadOwnOrderEvents: {string.Join(", ", auditDirectoryPaths)} hold no audit file dated {firstDate:yyyy-MM-dd} to {lastDate:yyyy-MM-dd}; give a live strategy's folder or one above several, and check the backtest's window");

        // Step 4: the window's events in exchange time order; the sort is stable, so one order's events at one time keep their audit order
        return ownOrderEvents
            .Where(ownOrderEvent => ownOrderEvent.ExchangeNanoseconds >= begin.NanosSinceEpoch && ownOrderEvent.ExchangeNanoseconds < end.NanosSinceEpoch)
            .OrderBy(ownOrderEvent => ownOrderEvent.ExchangeNanoseconds)
            .ToList();
    }

    /// The audit trails at or below auditDirectoryPath: each client folder there (a live strategy's or a GUI's, the given folder
    /// included) with audit files dated firstDate to lastDate, as those files, oldest first.
    private static List<List<string>> GetTrails(string auditDirectoryPath, DateTime firstDate, DateTime lastDate)
    {
        List<List<string>> trails = new();
        foreach (string clientDirectoryPath in Directory.EnumerateDirectories(auditDirectoryPath, "*", SearchOption.AllDirectories).Prepend(auditDirectoryPath))
        {
            List<string> auditFilePaths = new();
            for (DateTime date = firstDate; date <= lastDate; date = date.AddDays(1))
            {
                string auditFilePath = Provider.Context.GetAuditFilePath(clientDirectoryPath, date);
                if (File.Exists(auditFilePath))
                    auditFilePaths.Add(auditFilePath);
            }
            if (auditFilePaths.Count > 0)
                trails.Add(auditFilePaths);
        }
        return trails;
    }

    /// The lines of one audit file, which its writer may still hold open.
    private static IEnumerable<string> ReadLines(string auditFilePath)
    {
        using StreamReader streamReader = new(new FileStream(auditFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        while (streamReader.ReadLine() is string line)
            yield return line;
    }

    /// The exchange event one audit line records, if it records one: an ack (a new order, or a replace of one acked before), a
    /// cancel, or a fill. An InFlight, a rejection or an elimination is no exchange event of a resting order; a fill's order state
    /// only moves the order's working quantity. Returns false for any other line.
    private static bool TryNewOwnOrderEvent(string line, double tickSize, Dictionary<ulong, OrderState> lastStateByClientOrderId, out OwnOrderEvent ownOrderEvent)
    {
        // Step 1: a fill carries its own price, quantity and whether it made or took
        ownOrderEvent = default;
        if (line.Contains("\"Header\":{\"Type\":\"Fill\"", StringComparison.Ordinal))
        {
            Fill fill = Json.Deserialize<Fill>(line);
            int fillTicks = (int)Math.Round(fill.Price / tickSize);
            OwnOrderEventKind fillKind = fill.FillType == FillType.Maker ? OwnOrderEventKind.MakerFill : OwnOrderEventKind.TakerFill;
            ownOrderEvent = new OwnOrderEvent(fill.OrderHeader.ExchangeTimestamp.NanosSinceEpoch, fillKind, fill.OrderHeader.OrderId.ClientOrderId, fill.Side, fillTicks, Math.Abs(fill.Quantity), 0, 0);
            return true;
        }
        if (!line.Contains("\"Header\":{\"Type\":\"OrderState\"", StringComparison.Ordinal))
            return false;

        // Step 2: an order state: Acked is a new order the first time and a replace after, Canceled ends it, a Fill moves its working quantity
        OrderState orderState = Json.Deserialize<OrderState>(line);
        ulong clientOrderId = orderState.OrderHeader.OrderId.ClientOrderId;
        bool hasPreviousState = lastStateByClientOrderId.TryGetValue(clientOrderId, out OrderState previousState);
        bool isExchangeEvent = orderState.OrderStateReason is OrderStateReason.Acked or OrderStateReason.Canceled;
        if (orderState.OrderStateStatus == OrderStateStatus.Done)
            lastStateByClientOrderId.Remove(clientOrderId);   // Why: an id can come back in a later week, as a new order
        else if (isExchangeEvent || orderState.OrderStateReason == OrderStateReason.Fill)
            lastStateByClientOrderId[clientOrderId] = orderState;
        if (!isExchangeEvent)
            return false;
        OwnOrderEventKind kind = orderState.OrderStateReason == OrderStateReason.Canceled ? OwnOrderEventKind.Cancel : hasPreviousState ? OwnOrderEventKind.Replace : OwnOrderEventKind.New;
        ownOrderEvent = new OwnOrderEvent(orderState.OrderHeader.ExchangeTimestamp.NanosSinceEpoch, kind, clientOrderId, orderState.OrderProfile.Side, orderState.OrderProfile.Ticks,
            Math.Abs(orderState.WorkingQuantity), hasPreviousState ? previousState.OrderProfile.Ticks : 0, hasPreviousState ? Math.Abs(previousState.WorkingQuantity) : 0);
        return true;
    }
}
