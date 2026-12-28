using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tools;

namespace Execution
{
    // This class is not thread-safe. Only one thread should ever use it.
    public static class OrderIdAllocator
    {
        // --- Configuration ---
        // 64-bit id layout (low -> high): localArrayIndex 6 | positionId 18 | clientId 6 | isManual 1 | isServerPosition 1 | generation 32
        public const int LocalArrayIndexBits = 6;
        public const int PositionBits = 18;
        public const int ClientBits = 6;
        public const int GenerationBits = 32;
        public const int MaxOrdersPerPosition = 1 << LocalArrayIndexBits;   // 64: an algo position's largest order block, and every manual client's
        public const int DefaultOrdersPerPosition = 8;                      // the order block of a position whose strategy asked for no number
        public const int MaxPositionsCapacity = 1 << PositionBits;          // 262,144: what an order id can name, per pool
        public const int MaxClientId = (1 << ClientBits) - 1;               // 63
        public const int ManualOrderRowsCapacity = (MaxClientId + 1) * MaxOrdersPerPosition;   // 4,096: every client id's block of manual orders

        // The ServerStrategy: the StrategyId of every order a server workspace sends. It is a RESERVED clientId:
        // ServerContext.Connect pre-sets bit 0 in ClientIds, so AllocateClientId never hands it to a connecting client. It
        // holds no strategy position: its book is the server's own, less every strategy's (see Spec.md "Two pools of positions").
        public const int ServerStrategyId = 0;

        // Milliseconds since Sunday 00:00 UTC, times 4, plus 1 (0 marks a template): a process started later in the week starts above
        // every generation an earlier one used, unless it created over 4,000 orders a second since its start (see Spec.md "Order ids").
        private static ulong s_generation = GetFirstGeneration(DateTime.UtcNow);

        /// The Sunday 00:00 UTC before this time: order ids and position ids start over from it.
        public static DateTime GetWeekBegin(DateTime utcNow) => utcNow.Date.AddDays(-(int)utcNow.DayOfWeek);

        /// The generation a process started at this UTC time counts from.
        public static ulong GetFirstGeneration(DateTime utcNow) => (ulong)(utcNow - GetWeekBegin(utcNow)).TotalMilliseconds * 4UL + 1UL;

        /// Lifts this process's generations to a process's started now, so every id made from here on is above the first of a server already
        /// running (see Spec.md "A fill the last server missed"); returns the first of them. Called as a client connects, before it sends.
        public static uint RaiseGeneration()
        {
            s_generation = Math.Max(s_generation, GetFirstGeneration(DateTime.UtcNow));
            return (uint)s_generation;
        }

        // Pure slot/generation allocation: the position, the client and IsManual are already inside orderId (stamped by
        // Client.Create / packed by the caller). This method only assigns LocalArrayIndex + Generation, from the first
        // orderRowCount slots; identity validation is the caller's job.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryAllocate(ref Bitset64 isOrderActive, int orderRowCount, ref OrderId orderId)
        {
            int localArrayIndex = isOrderActive.LowestClear;
            if ((uint)localArrayIndex >= (uint)orderRowCount)   // Why unsigned: LowestClear is -1 when all 64 are taken
                return false;

            isOrderActive.Set(localArrayIndex);
            orderId.LocalArrayIndex = localArrayIndex;
            orderId.Generation = (uint)s_generation++;
            return true;
        }
    }

    // Typed view over the packed 64-bit order id. ClientOrderId is the raw value; the rest is decoded from it: the order's slot, the
    // position it trades (a strategy's, or the server's own when IsServerPosition), who sent it and whether by hand. Which
    // instrument and strategy that position is, the position's row says: Context.GetInstrumentId and GetStrategyId (see Spec.md "Order ids").
    // Generation 0 marks a template: a position and a sender, not yet an order. Client.Create stamps the slot and the generation.
    // Serializes as a nested object: ClientOrderId is the source of truth on read; the decoded fields are emitted for
    // readability and are effectively ignored (their setters just re-derive the same bits).
    [RegisterJson]
    [StructLayout(LayoutKind.Sequential, Pack = 1)] // 8 bytes
    public struct OrderId : IEquatable<OrderId>
    {
        // Masks/shifts derived from the OrderIdAllocator bit layout:
        // localArrayIndex 6 | positionId 18 | clientId 6 | isManual 1 | isServerPosition 1 | generation 32
        private const ulong s_localArrayIndexMask = (1UL << OrderIdAllocator.LocalArrayIndexBits) - 1;
        private const int s_positionShift = OrderIdAllocator.LocalArrayIndexBits;
        private const ulong s_positionMask = ((1UL << OrderIdAllocator.PositionBits) - 1) << s_positionShift;
        private const int s_clientShift = s_positionShift + OrderIdAllocator.PositionBits;
        private const ulong s_clientMask = ((1UL << OrderIdAllocator.ClientBits) - 1) << s_clientShift;
        private const int s_isManualShift = s_clientShift + OrderIdAllocator.ClientBits;
        private const int s_isServerPositionShift = s_isManualShift + 1;
        private const int s_generationShift = s_isServerPositionShift + 1;
        private const ulong s_generationMask = ((1UL << OrderIdAllocator.GenerationBits) - 1) << s_generationShift;

        public int LocalArrayIndex   // the order's slot in its block of rows: its position's, or its client's for a manual order
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            readonly get { return (int)(ClientOrderId & s_localArrayIndexMask); }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set { ClientOrderId = (ClientOrderId & ~s_localArrayIndexMask) | ((uint)value & s_localArrayIndexMask); }
        }

        public int PositionId   // a StrategyPositionId, or a ServerPositionId when IsServerPosition
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            readonly get { return (int)((ClientOrderId & s_positionMask) >> s_positionShift); }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set { ClientOrderId = (ClientOrderId & ~s_positionMask) | (((ulong)(uint)value << s_positionShift) & s_positionMask); }
        }

        public int ClientId   // who sent it: an algo's own strategy, or the GUI's client for a manual order
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            readonly get { return (int)((ClientOrderId & s_clientMask) >> s_clientShift); }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set { ClientOrderId = (ClientOrderId & ~s_clientMask) | (((ulong)(uint)value << s_clientShift) & s_clientMask); }
        }

        public bool IsManual
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            readonly get { return ((ClientOrderId >> s_isManualShift) & 1UL) != 0; }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set { ClientOrderId = (ClientOrderId & ~(1UL << s_isManualShift)) | ((value ? 1UL : 0UL) << s_isManualShift); }
        }

        public bool IsServerPosition   // the server's own position: a server workspace's orders
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            readonly get { return ((ClientOrderId >> s_isServerPositionShift) & 1UL) != 0; }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set { ClientOrderId = (ClientOrderId & ~(1UL << s_isServerPositionShift)) | ((value ? 1UL : 0UL) << s_isServerPositionShift); }
        }

        public uint Generation
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            readonly get { return (uint)(ClientOrderId >> s_generationShift); }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set { ClientOrderId = (ClientOrderId & ~s_generationMask) | ((ulong)value << s_generationShift); }
        }

        public ulong ClientOrderId;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly bool IsAlgoOrder() => !IsManual;

        /// True when both ids name one position.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly bool IsSamePosition(OrderId other) => ((ClientOrderId ^ other.ClientOrderId) & (s_positionMask | 1UL << s_isServerPositionShift)) == 0;

        /// True when both ids name one order, whichever position each books to: a spread's leg fill carries its order's id with the leg's position in it.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly bool IsSameOrder(OrderId other) => ((ClientOrderId ^ other.ClientOrderId) & ~s_positionMask) == 0;

        /// This order's id booked to one leg's position: what a spread's leg fill carries.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly OrderId NewLegOrderId(int legPositionId) => this with { PositionId = legPositionId };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static implicit operator ulong(OrderId orderId) => orderId.ClientOrderId;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static implicit operator OrderId(ulong value) => new OrderId { ClientOrderId = value };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(OrderId left, OrderId right) => left.ClientOrderId == right.ClientOrderId;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(OrderId left, OrderId right) => left.ClientOrderId != right.ClientOrderId;

        public bool Equals(OrderId other) => ClientOrderId == other.ClientOrderId;
        public override bool Equals(object? obj) => obj is OrderId other && ClientOrderId == other.ClientOrderId;
        public override int GetHashCode() => ClientOrderId.GetHashCode();

        public override string ToString() => Json.Serialize(this);
    }
}
