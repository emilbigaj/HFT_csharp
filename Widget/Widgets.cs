using System;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;
using Avalonia.Media;
using Data;
using Provider;
using Socket;
using Tools;

namespace Widget;

/// One widget a GUI head offers: the name its menu or picker shows, its type key (its class name, as a saved layout names it), and
/// whether the phone offers it (a widget fed by rows alone; one that reads the box's files has none there).
public readonly record struct WidgetKind(string Name, string TypeKey, bool IsOnPhone)
{
    public override string ToString() => Name;   // Why: a picker shows its items by ToString
}

/// What every head of the GUI (a desk Workspace window, the phone's view) builds or shows the same way: a widget from its type key,
/// a profit figure on a text block, and the latency text beside the clock. UI thread; cold path.
public static class Widgets
{
    /// Every widget, in the desk's Widgets menu order; the phone offers those IsOnPhone.
    public static readonly WidgetKind[] s_widgetKinds =
    [
        new("Instruments", nameof(InstrumentHeadersWidget), IsOnPhone: true),
        new("Chart", nameof(ChartWidget), IsOnPhone: false),
        new("Fills", nameof(FillsWidget), IsOnPhone: false),
        new("Markouts", nameof(MarkoutsWidget), IsOnPhone: false),
        new("Positions", nameof(PositionsWidget), IsOnPhone: true),
        new("Orders", nameof(OrdersWidget), IsOnPhone: true),
        new("Algos", nameof(AlgoWidget), IsOnPhone: true),
        new("Ladder", nameof(LadderWidget), IsOnPhone: true),
        new("Send Order", nameof(SendOrderWidget), IsOnPhone: true),
        new("Audit Trail", nameof(AuditTrailWidget), IsOnPhone: false),
        new("Risk Limits", nameof(RiskLimitsWidget), IsOnPhone: true),
        new("Message Efficiency", nameof(MessageEfficiencyWidget), IsOnPhone: true),
        new("Rate Limits", nameof(RateLimitWidget), IsOnPhone: true),
        new("Calendar", nameof(CalendarWidget), IsOnPhone: true),
        new("Alerts", nameof(AlertsWidget), IsOnPhone: false),
    ];

    /// Writes this profit on a widget's text block: the figure to two decimals, green above zero and red below.
    public static void ShowProfit(TextBlock textBlock, double profit)
    {
        textBlock.Text = $"{profit:N2}";
        textBlock.Foreground = Palette.GetProfitBrush(profit);
    }

    /// A new widget of this type key (its class name, as a saved layout and the Widgets menu name it), on this context; null for a
    /// key no widget has.
    public static IWidget? NewWidget(string typeKey, WorkspaceContext workspaceContext) => typeKey switch
    {
        nameof(ChartWidget) => new ChartWidget(workspaceContext.Primary),
        nameof(FillsWidget) => new FillsWidget(workspaceContext.Primary),
        nameof(PositionsWidget) => new PositionsWidget(workspaceContext),
        nameof(OrdersWidget) => new OrdersWidget(workspaceContext),
        nameof(LadderWidget) => new LadderWidget(workspaceContext),
        nameof(AuditTrailWidget) => new AuditTrailWidget(workspaceContext),
        nameof(SendOrderWidget) => new SendOrderWidget(workspaceContext),
        nameof(InstrumentHeadersWidget) => new InstrumentHeadersWidget(workspaceContext),
        nameof(RiskLimitsWidget) => new RiskLimitsWidget(workspaceContext),
        nameof(MessageEfficiencyWidget) => new MessageEfficiencyWidget(workspaceContext),
        nameof(RateLimitWidget) => new RateLimitWidget(workspaceContext),
        nameof(CalendarWidget) => new CalendarWidget(workspaceContext),
        nameof(MarkoutsWidget) => new MarkoutsWidget(workspaceContext.Primary),
        nameof(AlertsWidget) => new AlertsWidget(workspaceContext),
        nameof(AlgoWidget) => new AlgoWidget(workspaceContext),
        _ => null
    };

}

/// Finds the instrument a file record names by its symbol, among those the context reads. Why by symbol: an instrument or position id
/// in a file is the server run's that wrote it, and a restart hands the ids out again (see Spec.md "Records name their symbol and
/// strategy"). One per widget; any thread; cold path.
public sealed class InstrumentsBySymbol(Context context)
{
    private readonly ConcurrentDictionary<string, Instrument> _instrumentsBySymbol = new(StringComparer.OrdinalIgnoreCase);

    /// False when the context reads no instrument of that symbol (an expired contract, one allocated later).
    public bool TryGetInstrument(string symbol, [NotNullWhen(true)] out Instrument? instrument)
    {
        if (_instrumentsBySymbol.TryGetValue(symbol, out instrument))
            return true;
        foreach (Instrument candidate in context.EnumerateInstruments())
        {
            if (candidate.Symbol != symbol)
                continue;
            instrument = _instrumentsBySymbol[symbol] = candidate;
            return true;
        }
        return false;
    }
}

/// The latency a remote GUI shows beside its clock: Latency[0] exactly as the Remote Mirror writes it. The number is always the
/// link's own round trip, whether the first snapshot is still coming down (shown as initializing) or the copy is current; offline
/// once that Mirror's process has exited, not responding once it has stopped rewriting the row for the silence timeout (a hung
/// Remote Mirror). One per window or view, since it remembers when the row last changed. UI thread; cold path.
public sealed class LatencyText
{
    private ulong _latencySeq;                                      // the Latency[0] row's seq when last seen to change
    private Timestamp _latencyTimestamp = Timestamp.StopwatchNow;   // when it last changed; unchanged for the silence timeout is a hung Remote Mirror

    public string GetText(Context context, RemoteClient? remoteClient)
    {
        // Step 1: the Remote Mirror itself: alive, and still rewriting the row every pass. Why nullable: a GUI still taking its
        // first snapshot has no client yet, and on the phone the Mirror is a thread of this process
        if (remoteClient is { IsRemoteMirrorAlive: false })
            return "Remote Mirror offline";
        ref SharedArrayEntry<Duration> latencyEntry = ref context.GetLatency(0);
        if (latencyEntry.GetSeq() != _latencySeq)
            (_latencySeq, _latencyTimestamp) = (latencyEntry.GetSeq(), Timestamp.StopwatchNow);
        if (Timestamp.StopwatchNow - _latencyTimestamp >= RemoteClient.s_silenceTimeout)
            return "Remote Mirror not responding";

        // Step 2: the two faults the Remote Mirror names: no link at all, and a link whose Local end has stopped publishing
        // Why a plain read: one aligned 8-byte Duration cannot tear, and Read would spin forever on a row a killed Remote Mirror left mid-write
        Duration latency = latencyEntry.GetReadonlyRef();
        if (latency == RemoteClient.s_noLinkLatency)
            return "Connecting…";
        if (latency == RemoteClient.s_brokenLinkLatency)
            return "Connection broken – reconnecting…";

        // Step 3: its number, to the microsecond so a steady link visibly ticks; negative while this link's first snapshot is
        // still coming down, and the number is the same round trip either way
        // Why the number first either way: it then sits in the same place on the bar whichever phase the link is in
        return latency < Duration.Zero
            ? $"{-latency.TotalMilliseconds:0.000} ms Initializing…"
            : $"{latency.TotalMilliseconds:0.000} ms";
    }
}
