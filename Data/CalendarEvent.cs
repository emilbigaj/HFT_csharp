using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Socket;
using Tools;

namespace Data;

// What kind of dated thing a calendar row is, and the folder its records are filed under. A shared-memory value: never renumber.
[RegisterJson]
public enum CalendarEventType : byte
{
    None = 0,        // an unused row: the window ends at the first
    Economic = 1,
    Holiday = 2,
    Corporate = 3,
    Index = 4,
    Contract = 5,
}

[RegisterJson]
public enum EconomicEventType : byte
{
    Release = 0,     // a data release: CPI, payrolls, GDP
    Speech = 1,
    Testimony = 2,
    Decision = 3,    // a rate decision
    Meeting = 4,     // a meeting's statement, minutes, projections or press conference
    Auction = 5,
}

// How much the economic feed says a release moves markets.
[RegisterJson]
public enum ImpactType : byte
{
    Low = 0,
    Medium = 1,
    High = 2,
}

[RegisterJson]
public enum HolidayType : byte
{
    Closed = 0,
    EarlyClose = 1,
    LateOpen = 2,
}

[RegisterJson]
public enum CorporateEventType : byte
{
    Earnings = 0,
    ExDividend = 1,
    Split = 2,
    Guidance = 3,
    InvestorDay = 4,
    ProductEvent = 5,
}

// When in the trading day a company reports.
[RegisterJson]
public enum TimeOfDay : byte
{
    Unknown = 0,
    BeforeOpen = 1,
    DuringMarket = 2,
    AfterClose = 3,
}

[RegisterJson]
public enum IndexEventType : byte
{
    Rebalance = 0,
    Reconstitution = 1,
    Addition = 2,
    Deletion = 3,
}

[RegisterJson]
public enum ContractEventType : byte
{
    FirstPosition = 0,     // the first position (intention) day's open: a long can be assigned delivery from then
    LastTrade = 1,
    FlatBy = 2,            // the last moment a market maker who never takes delivery may hold it (see Spec.md "Flat by")
    FrontMonthRoll = 3,    // the contract becomes its root's front month
    TickSizeChange = 4,    // its price grid or tick bands change
}

/// The part every calendar event has: when, what kind, and its name. 80 bytes; each type's own fields start @80. Cold path.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct CalendarEvent()
{
    public Timestamp Timestamp;                  // @0: when it happens (UTC); a holiday's start
    public CalendarEventType CalendarEventType;  // @8
    private byte _reserved0;                     // @9
    private byte _reserved1;
    private byte _reserved2;
    private byte _reserved3;
    private byte _reserved4;
    private byte _reserved5;
    private byte _reserved6;                     // @15
    public String64 Name;                        // @16: "CPI m/m", "Powell Speaks", "Christmas", "NVDA Earnings", "CL 2027-01 FlatBy"
}

/// A release, speech or decision from the economic feed. 100 bytes.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct EconomicEvent()
{
    public CalendarEvent CalendarEvent;          // @0
    public EconomicEventType EconomicEventType;  // @80
    public ImpactType ImpactType;                // @81
    public Currency Currency;                    // @82: the currency it moves; All for one that moves every currency (OPEC)
    private byte _reserved0;                     // @83
    public String16 Institution;                 // @84: the central bank behind a speech, testimony, decision or meeting ("Fed"); empty for a release
}

/// A day an exchange is closed, or opens late or closes early. 104 bytes.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct HolidayEvent()
{
    public CalendarEvent CalendarEvent;          // @0: Timestamp is when trading stops
    public HolidayType HolidayType;              // @80
    private byte _reserved0;                     // @81
    private byte _reserved1;
    private byte _reserved2;
    private byte _reserved3;
    private byte _reserved4;
    private byte _reserved5;
    private byte _reserved6;                     // @87
    public String8 Exchange;                     // @88: the MIC ("XCME")
    public Timestamp EndTimestamp;               // @96: when trading resumes
}

/// A company's earnings, dividend or other scheduled news. 104 bytes.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct CorporateEvent()
{
    public CalendarEvent CalendarEvent;          // @0
    public CorporateEventType CorporateEventType;   // @80
    public TimeOfDay TimeOfDay;                  // @81
    private byte _reserved0;                     // @82
    private byte _reserved1;
    private byte _reserved2;
    private byte _reserved3;
    private byte _reserved4;
    private byte _reserved5;                     // @87
    public String8 Root;                         // @88: the stock's ticker ("NVDA")
    public String8 Exchange;                     // @96: its primary exchange's MIC ("XNAS")
}

/// An index rebalance, reconstitution, or a stock joining or leaving one. 112 bytes.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct IndexEvent()
{
    public CalendarEvent CalendarEvent;          // @0
    public IndexEventType IndexEventType;        // @80
    private byte _reserved0;                     // @81
    private byte _reserved1;
    private byte _reserved2;
    private byte _reserved3;
    private byte _reserved4;
    private byte _reserved5;
    private byte _reserved6;                     // @87
    public String16 IndexName;                   // @88: "SPX", "NDX"
    public String8 Root;                         // @104: the stock joining or leaving; empty otherwise
}

/// One of an allocated future's own dates, derived from its header and the catalog's schedule and filed like any other event.
/// Named by exchange, root and contract, never by an instrument id, which only lasts one server run. 112 bytes.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct ContractEvent()
{
    public CalendarEvent CalendarEvent;          // @0
    public ContractEventType ContractEventType;  // @80
    private byte _reserved0;                     // @81
    private byte _reserved1;
    private byte _reserved2;
    private byte _reserved3;
    private byte _reserved4;
    private byte _reserved5;
    private byte _reserved6;                     // @87
    public String8 Exchange;                     // @88: "XNYM"
    public String8 Root;                         // @96: "CL"
    public ContractPeriod Contract;              // @104: "2027-01"

    /// Adds a future's dates to calendarEvent128s: its first position day, last trade and flat-by from the header, and, when the
    /// catalog's schedule is given, each day it becomes the front month and each change to its grid. Cold path.
    public static void AddContractEvents(in FutureHeader futureHeader, List<InstrumentDetail>? schedule, List<CalendarEvent128> calendarEvent128s)
    {
        // Step 1: the header's dates; a cash-settled future has no first position day
        ref readonly FutureDefinition futureDefinition = ref futureHeader.Future;
        if (futureDefinition.FirstPositionTimestamp != Timestamp.MinValue)
            calendarEvent128s.Add(NewContractEvent(in futureHeader, ContractEventType.FirstPosition, futureDefinition.FirstPositionTimestamp));
        calendarEvent128s.Add(NewContractEvent(in futureHeader, ContractEventType.LastTrade, futureDefinition.LastTradeTimestamp));
        calendarEvent128s.Add(NewContractEvent(in futureHeader, ContractEventType.FlatBy, futureDefinition.FlatByTimestamp));
        if (schedule == null)
            return;

        // Step 2: the schedule's front-month and grid changes
        foreach (InstrumentDetail instrumentDetail in schedule)
        {
            bool isFrontMonthStart = instrumentDetail is InstrumentDetail<bool> { Field: nameof(FutureHeader.IsFrontMonth), Value: true };
            bool isGridChange = instrumentDetail.Field is nameof(InstrumentHeader.TickSize) or nameof(InstrumentHeader256.TickBands);
            if (isFrontMonthStart)
                calendarEvent128s.Add(NewContractEvent(in futureHeader, ContractEventType.FrontMonthRoll, instrumentDetail.Timestamp));
            else if (isGridChange)
                calendarEvent128s.Add(NewContractEvent(in futureHeader, ContractEventType.TickSizeChange, instrumentDetail.Timestamp));
        }
    }

    // One of the future's dates as a row, named "<root> <contract> <type>"
    private static CalendarEvent128 NewContractEvent(in FutureHeader futureHeader, ContractEventType contractEventType, Timestamp timestamp)
    {
        ref readonly InstrumentDefinition instrumentDefinition = ref futureHeader.InstrumentHeader.Definition;
        ContractEvent contractEvent = new()
        {
            CalendarEvent = new() { Timestamp = timestamp, CalendarEventType = CalendarEventType.Contract, Name = $"{instrumentDefinition.Root} {futureHeader.Future.Contract} {contractEventType}" },
            ContractEventType = contractEventType,
            Exchange = instrumentDefinition.Exchange,
            Root = instrumentDefinition.Root,
            Contract = futureHeader.Future.Contract,
        };
        return CalendarEvent128.FromEvent(in contractEvent);
    }
}

/// One row of the calendar window: the common part at the front, a type's own fields after it, as InstrumentHeader256 holds an
/// instrument. AsEconomic() and its siblings throw on a row of another type. 128 bytes. Cold path.
// Why every member is readonly: rows are read through ref readonly, where a non-readonly call copies the row and its As* ref points into the dead copy
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 128)]
public struct CalendarEvent128
{
    public CalendarEvent CalendarEvent;          // @0

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly ref EconomicEvent AsEconomic() => ref As<EconomicEvent>(CalendarEventType.Economic);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly ref HolidayEvent AsHoliday() => ref As<HolidayEvent>(CalendarEventType.Holiday);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly ref CorporateEvent AsCorporate() => ref As<CorporateEvent>(CalendarEventType.Corporate);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly ref IndexEvent AsIndex() => ref As<IndexEvent>(CalendarEventType.Index);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly ref ContractEvent AsContract() => ref As<ContractEvent>(CalendarEventType.Contract);

    // The row as its type's struct; throws when the row is another type
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly ref TEvent As<TEvent>(CalendarEventType calendarEventType) where TEvent : unmanaged
    {
        if (CalendarEvent.CalendarEventType != calendarEventType)
            ThrowIsNotType(calendarEventType);
        return ref Unsafe.As<CalendarEvent128, TEvent>(ref Unsafe.AsRef(in this));
    }

    [DoesNotReturn, MethodImpl(MethodImplOptions.NoInlining)]
    private readonly void ThrowIsNotType(CalendarEventType calendarEventType) =>
        throw new NotSupportedException($"CalendarEvent128.As: the row is a {CalendarEvent.CalendarEventType}, must be a {calendarEventType}");

    /// The row holding this event: its bytes, the rest zero.
    public static CalendarEvent128 FromEvent<TEvent>(in TEvent calendarEvent) where TEvent : unmanaged
    {
        if (Unsafe.SizeOf<TEvent>() > Unsafe.SizeOf<CalendarEvent128>())
            throw new NotSupportedException($"CalendarEvent128.FromEvent: {typeof(TEvent).Name} is {Unsafe.SizeOf<TEvent>()} bytes, must be 128 or fewer; widen the row");
        CalendarEvent128 _calendarEvent128 = default;
        Unsafe.As<CalendarEvent128, TEvent>(ref _calendarEvent128) = calendarEvent;
        return _calendarEvent128;
    }

    /// The row as one line of its type's day file.
    public readonly string ToLine() => CalendarEvent.CalendarEventType switch
    {
        CalendarEventType.Economic => Json.SerializeToLine(AsEconomic()),
        CalendarEventType.Holiday => Json.SerializeToLine(AsHoliday()),
        CalendarEventType.Corporate => Json.SerializeToLine(AsCorporate()),
        CalendarEventType.Index => Json.SerializeToLine(AsIndex()),
        CalendarEventType.Contract => Json.SerializeToLine(AsContract()),
        _ => throw new NotSupportedException($"CalendarEvent128.ToLine: type {CalendarEvent.CalendarEventType}, must be Economic, Holiday, Corporate, Index or Contract"),
    };

    /// One line of a type's day file as a row. Why the type is stamped: the folder names it, so a hand-written line need not.
    public static CalendarEvent128 FromLine(CalendarEventType calendarEventType, string line)
    {
        CalendarEvent128 _calendarEvent128 = calendarEventType switch
        {
            CalendarEventType.Economic => FromEvent(Json.Deserialize<EconomicEvent>(line)),
            CalendarEventType.Holiday => FromEvent(Json.Deserialize<HolidayEvent>(line)),
            CalendarEventType.Corporate => FromEvent(Json.Deserialize<CorporateEvent>(line)),
            CalendarEventType.Index => FromEvent(Json.Deserialize<IndexEvent>(line)),
            CalendarEventType.Contract => FromEvent(Json.Deserialize<ContractEvent>(line)),
            _ => throw new NotSupportedException($"CalendarEvent128.FromLine: type {calendarEventType}, must be Economic, Holiday, Corporate, Index or Contract"),
        };
        _calendarEvent128.CalendarEvent.CalendarEventType = calendarEventType;
        return _calendarEvent128;
    }

    /// True when both rows are one event, perhaps amended: the same type, time and name, touching the same thing (see Spec.md "Calendar").
    public readonly bool IsSameEvent(in CalendarEvent128 other)
    {
        // Step 1: the common part
        bool isSameCalendarEvent = CalendarEvent.CalendarEventType == other.CalendarEvent.CalendarEventType
            && CalendarEvent.Timestamp == other.CalendarEvent.Timestamp
            && CalendarEvent.Name == other.CalendarEvent.Name;
        if (!isSameCalendarEvent)
            return false;

        // Step 2: what it touches
        return CalendarEvent.CalendarEventType switch
        {
            CalendarEventType.Economic => AsEconomic().Currency == other.AsEconomic().Currency,
            CalendarEventType.Holiday => AsHoliday().Exchange == other.AsHoliday().Exchange,
            CalendarEventType.Corporate => AsCorporate().Root == other.AsCorporate().Root && AsCorporate().Exchange == other.AsCorporate().Exchange,
            CalendarEventType.Index => AsIndex().IndexName == other.AsIndex().IndexName && AsIndex().Root == other.AsIndex().Root,
            CalendarEventType.Contract => AsContract().Exchange == other.AsContract().Exchange && AsContract().Root == other.AsContract().Root && AsContract().Contract == other.AsContract().Contract,
            _ => true,
        };
    }

    /// True when both rows hold the same bytes: the same event with nothing amended.
    public readonly bool IsIdentical(in CalendarEvent128 other) =>
        MemoryMarshal.AsBytes(new ReadOnlySpan<CalendarEvent128>(in this)).SequenceEqual(MemoryMarshal.AsBytes(new ReadOnlySpan<CalendarEvent128>(in other)));
}

/// Which calendar events a strategy waits for: a struct, so TryGetNext's generic copy is compiled for it and nothing allocates.
public interface ICalendarEventFilter
{
    bool IsMatch(in CalendarEvent128 calendarEvent128);
}

/// The calendar window, <server>/CalendarEvents: every filed event from the start of yesterday (UTC) to the end of the 14th day
/// ahead, in time order, the rows after them None. One writer: the LoggingServer live, the simulator in a backtest; strategies and
/// widgets read (see Spec.md "Calendar"). Cold path: a strategy looks up at its clock's start and after its reminders, never per
/// market event; nothing here allocates.
public sealed class CalendarEvents
{
    public const int s_capacity = 1024;      // rows; a week of the economic feed is about 100
    private const int s_daysBefore = 1;      // the window starts at the start of yesterday
    private const int s_daysAfter = 14;      // and ends at the end of the 14th day ahead

    private readonly SharedArray<CalendarEvent128> _calendarEvent128s;

    public CalendarEvents(SharedArray<CalendarEvent128> calendarEvent128s)
    {
        _calendarEvent128s = calendarEvent128s;
    }

    /// Where the window at now starts: the start of yesterday (UTC).
    public static Timestamp GetWindowStart(Timestamp now) => now.Date.AddDays(-s_daysBefore);

    /// Where the window at now ends, exclusive: the end of the 14th day ahead.
    public static Timestamp GetWindowEnd(Timestamp now) => now.Date.AddDays(s_daysAfter + 1);

    /// The row at this index, copied; false while it is unwritten or being written. Never waits.
    public bool TryCopy(int index, out CalendarEvent128 calendarEvent128) => _calendarEvent128s.GetEntry(index).TryCopy(out calendarEvent128);

    /// The first event at or after from that the filter accepts, copied; false when no event in the window does. Why a copy, not an
    /// index: the writer rewrites every row at each day, so a row read again later could be another event.
    public bool TryGetNext<TFilter>(Timestamp from, ref TFilter filter, out CalendarEvent128 calendarEvent128) where TFilter : struct, ICalendarEventFilter
    {
        for (int index = 0; index < _calendarEvent128s.Capacity; index++)
        {
            // Why skipped, not waited for: a writer killed mid-write leaves its row so forever (see Spec.md "Calendar")
            if (!TryCopy(index, out calendarEvent128))
                continue;
            if (calendarEvent128.CalendarEvent.CalendarEventType == CalendarEventType.None)
                break;
            if (calendarEvent128.CalendarEvent.Timestamp >= from && filter.IsMatch(in calendarEvent128))
                return true;
        }
        calendarEvent128 = default;
        return false;
    }

    /// Writes the window at now from every loaded event, in time order: those from the start of yesterday to the end of the 14th
    /// day ahead, then None to the last row. Returns how many did not fit (the latest ones). No allocation.
    public int WriteWindow(ReadOnlySpan<CalendarEvent128> sortedCalendarEvent128s, Timestamp now)
    {
        // Step 1: the window's events, in order, while they fit
        Timestamp windowStart = GetWindowStart(now);
        Timestamp windowEnd = GetWindowEnd(now);
        int _rowIndex = 0;
        int _overflowCount = 0;
        foreach (ref readonly CalendarEvent128 calendarEvent128 in sortedCalendarEvent128s)
        {
            bool isInWindow = calendarEvent128.CalendarEvent.Timestamp >= windowStart && calendarEvent128.CalendarEvent.Timestamp < windowEnd;
            if (!isInWindow)
                continue;
            if (_rowIndex == _calendarEvent128s.Capacity)
            {
                _overflowCount++;
                continue;
            }
            _calendarEvent128s.GetEntry(_rowIndex++).Write(in calendarEvent128);
        }

        // Step 2: the rest of the rows unused
        CalendarEvent128 unusedCalendarEvent128 = default;
        for (; _rowIndex < _calendarEvent128s.Capacity; _rowIndex++)
            _calendarEvent128s.GetEntry(_rowIndex).Write(in unusedCalendarEvent128);
        return _overflowCount;
    }
}
