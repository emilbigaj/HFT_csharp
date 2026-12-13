using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Data;
using Tools;

namespace Calendar;

// What kind of event a ring and a folder hold. A shared-memory and file value: never renumber (3 and 4 were Corporate and Index).
[RegisterJson]
public enum CalendarEventType : byte
{
    None = 0,
    Economic = 1,
    Holiday = 2,
    Contract = 5,
    Report = 6,
    Weather = 7,
}

/// The part every calendar event starts with: what kind, whether cancelled, when it happens, when this version was first seen,
/// and its name. 88 bytes; each type's own fields start @88. Cold path.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
[method: MethodImpl(MethodImplOptions.AggressiveInlining)]
public struct CalendarEventHeader(CalendarEventType calendarEventType)
{
    public Header<CalendarEventType> Header = new(calendarEventType);   // @0
    public bool IsCancelled;                     // @4: the source no longer lists it; a later version without it restores it
    private byte _reserved0;                     // @5
    private byte _reserved1;
    private byte _reserved2;                     // @7
    public Timestamp Timestamp;                  // @8: when it happens (UTC); a holiday's stop, a weather run's first data
    public Timestamp NicTimestamp;               // @16: when this version was first seen (UTC); 0 = always known
    public String64 Name;                        // @24

    /// When this version is published: a week before it happens, or when it was first seen if that is later (see Spec.md "Calendar").
    public readonly Timestamp PublishTimestamp => (Timestamp - CalendarPublisher.PublishLead).Max(NicTimestamp);
}

/// One kind of calendar event: an unmanaged struct that starts with its CalendarEventHeader, the type its ring and folder hold, and
/// what makes two versions one event.
public interface ICalendarEvent<TEvent> where TEvent : unmanaged, ICalendarEvent<TEvent>
{
    static abstract CalendarEventType CalendarEventType { get; }

    /// True when both are versions of one event, perhaps amended or cancelled (see Spec.md "Calendar").
    bool IsSameEvent(in TEvent other);
}

/// The helpers every event type shares through its header at @0. Cold path.
public static class CalendarEvents
{
    /// The event's header, in place.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ref CalendarEventHeader GetHeader<TEvent>(ref TEvent calendarEvent) where TEvent : unmanaged, ICalendarEvent<TEvent> =>
        ref Unsafe.As<TEvent, CalendarEventHeader>(ref calendarEvent);

    /// The event's header, read only.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ref readonly CalendarEventHeader GetReadonlyHeader<TEvent>(in TEvent calendarEvent) where TEvent : unmanaged, ICalendarEvent<TEvent> =>
        ref Unsafe.As<TEvent, CalendarEventHeader>(ref Unsafe.AsRef(in calendarEvent));

    /// True when both hold the same bytes apart from when each was first seen: the same version, filed or published twice.
    public static bool IsSameVersion<TEvent>(in TEvent calendarEvent, in TEvent other) where TEvent : unmanaged, ICalendarEvent<TEvent>
    {
        // Step 1: copies without their first-seen time
        TEvent calendarEventCopy = calendarEvent;
        TEvent otherCopy = other;
        GetHeader(ref calendarEventCopy).NicTimestamp = default;
        GetHeader(ref otherCopy).NicTimestamp = default;

        // Step 2: byte for byte
        return MemoryMarshal.AsBytes(new ReadOnlySpan<TEvent>(in calendarEventCopy)).SequenceEqual(MemoryMarshal.AsBytes(new ReadOnlySpan<TEvent>(in otherCopy)));
    }
}

/// A set of values of one byte enum, one bit each (bit n = the value n): a report's commodities, or a filter's wanted values, where
/// empty means any. Values must be below 64: With throws on one that is not. 8 bytes. Cold path.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[method: MethodImpl(MethodImplOptions.AggressiveInlining)]
public struct Bitset64<TEnum>() where TEnum : unmanaged, Enum
{
    public Bitset64 Bitset = new();   // @0: bit n = the value n

    /// A copy with value added: Currencies = new Bitset64<Currency>().With(Currency.USD).With(Currency.JPY).
    public readonly Bitset64<TEnum> With(TEnum value)
    {
        int index = ToIndex(value);
        if (Unsafe.SizeOf<TEnum>() != sizeof(byte) || index >= 64)
            ThrowIsNotBelow64(value, index);
        Bitset64<TEnum> withValue = this;
        withValue.Bitset.Set(index);
        return withValue;
    }

    /// True when the set holds value.
    public readonly bool Contains(TEnum value)
    {
        int index = ToIndex(value);
        return index < 64 && Bitset[index];
    }

    /// True when the set is empty (any value) or holds value: a filter's test of one field.
    public readonly bool IsAnyOrContains(TEnum value) => Bitset.IsEmpty || Contains(value);

    /// True when the set is empty (any value) or shares a value with other: a filter's test of a set field, as a report's commodities.
    public readonly bool IsAnyOrOverlaps(Bitset64<TEnum> other) => Bitset.IsEmpty || (Bitset.Raw & other.Bitset.Raw) != 0;

    /// The values in the set, joined by ", ": "Corn, Soybeans". Allocates: for display.
    public readonly override string ToString()
    {
        System.Text.StringBuilder _text = new();
        for (int index = 0; index < 64; index++)
        {
            if (!Bitset[index])
                continue;
            byte valueByte = (byte)index;
            _text.Append(_text.Length == 0 ? "" : ", ").Append(Unsafe.As<byte, TEnum>(ref valueByte).ToString());
        }
        return _text.ToString();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ToIndex(TEnum value) => Unsafe.As<TEnum, byte>(ref value);

    [DoesNotReturn, MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowIsNotBelow64(TEnum value, int index) =>
        throw new ArgumentOutOfRangeException(nameof(value), $"Bitset64<{typeof(TEnum).Name}>.With: {value} is {index}, must be a byte enum value below 64; test it in the handler instead");
}

/// Whether a subscription's handler wants an event. A struct, so the feed's generic loop is compiled for it.
public interface ICalendarEventFilter<TEvent> where TEvent : unmanaged
{
    bool IsMatch(in TEvent calendarEvent);
}

/// What a subscription's handler is called with: one new version of a calendar event, on the clock thread.
public delegate void CalendarEventHandler<TEvent>(in TEvent calendarEvent) where TEvent : unmanaged;
