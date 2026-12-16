using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Data;
using Tools;

namespace Calendar;

// What kind of event a ring and a folder hold. A shared-memory and file value: never renumber (2 was Holiday until 2026-12-15,
// now an economic event's impact; 3 and 4 were Corporate and Index).
[RegisterJson]
public enum CalendarEventType : byte
{
    None = 0,
    Economic = 1,
    Contract = 5,
    Report = 6,
    Weather = 7,
    Session = 8,
}

/// The part every calendar event starts with: what kind, whether cancelled, when it happens and when this version was first seen.
/// 24 bytes; each type's own fields start @24, and each type is 64 or 128 bytes (see Spec.md "Calendar"). Cold path.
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
    public Timestamp Timestamp;                  // @8: when it happens (UTC); a weather run's first data, a session state's start
    public Timestamp NicTimestamp;               // @16: when this version was first seen (UTC); 0 = always known

    /// When this version is published: a week before it happens, or when it was first seen if that is later (see Spec.md "Calendar").
    public readonly Timestamp PublishTimestamp => (Timestamp - CalendarPublisher.PublishLead).Max(NicTimestamp);
}

/// One kind of calendar event: an unmanaged struct of 64 or 128 bytes that starts with its CalendarEventHeader, the type its ring and
/// folder hold, the folder under its type's it is filed in, and what makes two versions one event.
public interface ICalendarEvent<TEvent> where TEvent : unmanaged, ICalendarEvent<TEvent>
{
    static abstract CalendarEventType CalendarEventType { get; }

    /// The folder under its type's that its day files are in: empty for most, a product group's or segment's for a session.
    string GetSubdirectory();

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

/// Whether a subscription's handler wants an event. A struct, so the feed's generic loop is compiled for it.
public interface ICalendarEventFilter<TEvent> where TEvent : unmanaged
{
    bool IsMatch(in TEvent calendarEvent);
}

/// What a subscription's handler is called with: one new version of a calendar event, on the clock thread.
public delegate void CalendarEventHandler<TEvent>(in TEvent calendarEvent) where TEvent : unmanaged;
