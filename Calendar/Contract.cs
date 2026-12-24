using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Data;
using Provider;
using Tools;

namespace Calendar;

// Which of a future's own dates. A shared-memory value: never renumber (3 and 4 were FrontMonthRoll and TickSizeChange).
[RegisterJson]
public enum ContractEventType : byte
{
    FirstPosition = 0,     // the first position (intention) day's open: a long can be assigned delivery from then
    LastTrade = 1,
    FlatBy = 2,            // the last moment a market maker who never takes delivery may hold it (see Spec.md "Flat by")
}

/// One of an allocated future's own dates, from its header. Never filed: a backtest derives them from its own headers. 64 bytes.
/// Cold path.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
[RegisterJson]
[method: MethodImpl(MethodImplOptions.AggressiveInlining)]
public struct ContractEvent() : ICalendarEvent<ContractEvent>
{
    public CalendarEventHeader CalendarEventHeader = new(CalendarEventType.Contract);   // @0
    public ContractEventType ContractEventType;  // @24
    private byte _reserved0;                     // @25
    private byte _reserved1;
    private byte _reserved2;                     // @27
    public int InstrumentId;                     // @28: the server's id, which lasts its run: safe because contract events are never filed
    public String8 Root;                         // @32: the future's root, "CL", for display
    public ContractPeriod Contract;              // @40: its period, "2027-01", for display; @48-63 spare

    public static CalendarEventType CalendarEventType => CalendarEventType.Contract;

    public readonly string GetSubdirectory() => "";

    /// The instrument and which date: a moved date is an amendment.
    public readonly bool IsSameEvent(in ContractEvent other) => InstrumentId == other.InstrumentId && ContractEventType == other.ContractEventType;
}

/// Which contract dates a handler gets: each set left empty matches any value. Cold path.
public struct ContractEventFilter() : ICalendarEventFilter<ContractEvent>
{
    public Bitset64 ContractEventTypes = new();   // bit n = ContractEventType n
    public IdSet InstrumentIds = new(ServerHeader.s_defaultInstrumentIdsCapacity);   // e.g. those of the strategy's own positions; empty = any

    public readonly bool IsMatch(in ContractEvent contractEvent) =>
        ContractEventTypes.IsEmptyOrContains((int)contractEvent.ContractEventType) && InstrumentIds.IsEmptyOrContains(contractEvent.InstrumentId);
}

/// The allocated futures' dates, derived from their headers the same way live and in a backtest: their first position day (a
/// physically settled one), last trade and flat-by. Cold path: the publisher's hourly pass on the clock thread; after the first
/// pass nothing allocates but a new date's name.
public sealed class ContractEventSource
{
    private static readonly ContractEventType[] s_contractEventTypes = [ContractEventType.FirstPosition, ContractEventType.LastTrade, ContractEventType.FlatBy];

    private readonly ServerContext _serverContext;
    private readonly Timestamp[] _timestampsByInstrumentIdAndType;   // [instrumentId * 3 + type]: each date as last derived; MinValue = none yet
    private readonly List<ContractEvent> _changedContractEvents = new();

    public ContractEventSource(ServerContext serverContext)
    {
        _serverContext = serverContext;
        _timestampsByInstrumentIdAndType = new Timestamp[serverContext.ServerHeader.GetReadonlyRef().InstrumentIdsCapacity * s_contractEventTypes.Length];
    }

    /// Each allocated future's date that is new or has moved since the last call: a new one always known (0), a moved one first seen
    /// now. The list is reused by the next call.
    public List<ContractEvent> DeriveChanges(Timestamp now)
    {
        _changedContractEvents.Clear();
        foreach (int instrumentId in _serverContext.InstrumentIds)
        {
            // Step 1: the instrument's header, if a future; one being written now is taken at the next pass
            bool isFuture = _serverContext.GetInstrumentHeaderByInstrumentId(instrumentId).TryCopy(out InstrumentHeader instrumentHeader) && instrumentHeader.Definition.InstrumentType == InstrumentType.Future;
            if (!isFuture)
                continue;

            // Step 2: its dates; a cash-settled future has no first position day
            ref readonly FutureHeader futureHeader = ref instrumentHeader.AsFuture();
            foreach (ContractEventType contractEventType in s_contractEventTypes)
            {
                Timestamp timestamp = contractEventType switch
                {
                    ContractEventType.FirstPosition => futureHeader.Future.FirstPositionTimestamp,
                    ContractEventType.LastTrade => futureHeader.Future.LastTradeTimestamp,
                    _ => futureHeader.Future.FlatByTimestamp,
                };
                ref Timestamp derivedTimestamp = ref _timestampsByInstrumentIdAndType[instrumentId * s_contractEventTypes.Length + (int)contractEventType];
                if (timestamp == Timestamp.MinValue || timestamp == derivedTimestamp)
                    continue;

                // Step 3: the new or moved date
                ContractEvent contractEvent = new() { ContractEventType = contractEventType, InstrumentId = instrumentId, Root = futureHeader.Definition.Root, Contract = futureHeader.Future.Contract };
                contractEvent.CalendarEventHeader.Timestamp = timestamp;
                contractEvent.CalendarEventHeader.NicTimestamp = derivedTimestamp == Timestamp.MinValue ? Timestamp.MinValue : now;
                _changedContractEvents.Add(contractEvent);
                derivedTimestamp = timestamp;
            }
        }
        return _changedContractEvents;
    }
}
