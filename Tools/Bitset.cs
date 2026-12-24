//BEGIN_FILE HFT/Tools/Bitset.cs
using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics.X86;
using System.Text;
using System.Threading;

namespace Tools;

/// A fixed-width bitset over one unsigned integer: Bitset64, Bitset32, Bitset16 and Bitset8 are its four widths, named once as
/// global aliases in HFT.targets. Hot path: every member is a few instructions, no allocation (ToString and ToBitString excepted,
/// which are cold). Generic over T so the JIT and NativeAOT compile each width on its own, with the same code a hand-written
/// width would get (measured against the old Bitset64, see Spec.md "Bitset"). A mutable value type: share one across threads only
/// through the Atomic members. Valid indexes are 0 to Length - 1; an index outside that is out of contract.
[DebuggerDisplay("{ToString()}")]
public struct Bitset<T> where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
{
    private T _bits;

    private static int s_length => Unsafe.SizeOf<T>() * 8;   // Why a property: a JIT-time constant per width, no static field and so no class-init check

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Bitset() => _bits = T.Zero;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Bitset(T initial) => _bits = initial;

    /// The underlying mask.
    public T Raw
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _bits;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set => _bits = value;
    }

    /// The number of bits: 64, 32, 16 or 8.
    public readonly int Length
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => s_length;
    }

    /// The bit at index.
    public bool this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        readonly get => typeof(T) == typeof(ulong)
            ? (_bits & (T.One << index)) != T.Zero
            : ((uint.CreateTruncating(_bits) >> (index & (s_length - 1))) & 1U) != 0;   // Why: a narrow T's generic shift adds zero-extensions, about 0.5 ns a test (see Spec.md "Bitset")
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set
        {
            T mask = T.One << index;
            _bits = value ? (_bits | mask) : (_bits & ~mask);
        }
    }

    /// The mask, read with acquire semantics, for a set another thread changes through AtomicSet and AtomicClear.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T AtomicLoad()
    {
        // Why typeof: Volatile has no generic read for integers; the JIT keeps only this width's branch
        if (typeof(T) == typeof(ulong))
            return T.CreateTruncating(Volatile.Read(ref Unsafe.As<T, ulong>(ref _bits)));
        if (typeof(T) == typeof(uint))
            return T.CreateTruncating(Volatile.Read(ref Unsafe.As<T, uint>(ref _bits)));
        if (typeof(T) == typeof(ushort))
            return T.CreateTruncating(Volatile.Read(ref Unsafe.As<T, ushort>(ref _bits)));
        return T.CreateTruncating(Volatile.Read(ref Unsafe.As<T, byte>(ref _bits)));
    }

    /// Sets the bit at index with one atomic read-modify-write.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AtomicSet(int index)
    {
        // Why typeof: Interlocked has no generic Or; 64 and 32 bits have a native one, 16 and 8 a compare-exchange loop
        if (typeof(T) == typeof(ulong))
            Interlocked.Or(ref Unsafe.As<T, ulong>(ref _bits), 1UL << index);
        else if (typeof(T) == typeof(uint))
            Interlocked.Or(ref Unsafe.As<T, uint>(ref _bits), 1U << index);
        else
            AtomicUpdateNarrow(T.One << index, isSet: true);
    }

    /// Clears the bit at index with one atomic read-modify-write.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AtomicClear(int index)
    {
        if (typeof(T) == typeof(ulong))
            Interlocked.And(ref Unsafe.As<T, ulong>(ref _bits), ~(1UL << index));
        else if (typeof(T) == typeof(uint))
            Interlocked.And(ref Unsafe.As<T, uint>(ref _bits), ~(1U << index));
        else
            AtomicUpdateNarrow(T.One << index, isSet: false);
    }

    /// Sets or clears mask's bits in a 16- or 8-bit set by compare-exchange, retrying while another thread changed it in between.
    private void AtomicUpdateNarrow(T mask, bool isSet)
    {
        while (true)
        {
            T bits = AtomicLoad();
            T updatedBits = isSet ? (bits | mask) : (bits & ~mask);
            bool isExchanged = typeof(T) == typeof(ushort)
                ? Interlocked.CompareExchange(ref Unsafe.As<T, ushort>(ref _bits), ushort.CreateTruncating(updatedBits), ushort.CreateTruncating(bits)) == ushort.CreateTruncating(bits)
                : Interlocked.CompareExchange(ref Unsafe.As<T, byte>(ref _bits), byte.CreateTruncating(updatedBits), byte.CreateTruncating(bits)) == byte.CreateTruncating(bits);
            if (isExchanged)
                return;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Set(int index) => _bits |= T.One << index;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Clear(int index) => _bits &= ~(T.One << index);

    /// Moves a set bit: when fromIndex is set it is cleared and toIndex set; otherwise nothing changes.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Replace(int fromIndex, int toIndex)
    {
        T fromBit = T.One << fromIndex;
        if ((_bits & fromBit) == T.Zero)
            return;
        _bits = (_bits & ~fromBit) | (T.One << toIndex);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Toggle(int index) => _bits ^= T.One << index;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetAll() => _bits = T.AllBitsSet;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ClearAll() => _bits = T.Zero;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Fill(bool value) => _bits = value ? T.AllBitsSet : T.Zero;

    /// The number of set bits.
    public readonly int Count
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => int.CreateTruncating(T.PopCount(_bits));
    }

    public readonly bool IsEmpty
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _bits == T.Zero;
    }

    public readonly bool IsFull
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _bits == T.AllBitsSet;
    }

    /// The lowest set bit's index, or -1 when empty.
    public readonly int LowestSet
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _bits == T.Zero ? -1 : int.CreateTruncating(T.TrailingZeroCount(_bits));
    }

    /// The highest set bit's index, or -1 when empty.
    public readonly int HighestSet
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _bits == T.Zero ? -1 : s_length - 1 - int.CreateTruncating(T.LeadingZeroCount(_bits));
    }

    /// The highest clear bit's index, or -1 when full.
    public readonly int HighestClear
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            T invertedBits = ~_bits;
            return invertedBits == T.Zero ? -1 : s_length - 1 - int.CreateTruncating(T.LeadingZeroCount(invertedBits));
        }
    }

    /// The lowest clear bit's index, or -1 when full.
    public readonly int LowestClear
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            T invertedBits = ~_bits;
            return invertedBits == T.Zero ? -1 : int.CreateTruncating(T.TrailingZeroCount(invertedBits));
        }
    }

    /// Clears every bit above maxIndexInclusive.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ClearAbove(int maxIndexInclusive)
    {
        if (maxIndexInclusive >= s_length - 1) return;
        if (maxIndexInclusive < 0) { _bits = T.Zero; return; }
        _bits &= (T.One << (maxIndexInclusive + 1)) - T.One;
    }

    /// The bits from..to inclusive; when from > to, the mask wraps past the top bit to the bottom.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T MaskBetween(int from, int to)
    {
        T upToTo = to == s_length - 1 ? T.AllBitsSet : (T.One << (to + 1)) - T.One;
        T fromOn = from == 0 ? T.AllBitsSet : ~((T.One << from) - T.One);
        return from <= to ? (upToTo & fromOn) : (fromOn | upToTo);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ClearOutside(int from, int to) => _bits &= MaskBetween(from, to);

    /// Clears every bit below minIndexInclusive.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ClearBelow(int minIndexInclusive)
    {
        if (minIndexInclusive <= 0) return;
        if (minIndexInclusive >= s_length) { _bits = T.Zero; return; }
        _bits &= ~((T.One << minIndexInclusive) - T.One);
    }

    /// The lowest set bit at or above from, or -1 when there is none.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly int FirstSet(int from)
    {
        if ((uint)from >= (uint)s_length) return -1;
        T shiftedBits = _bits >> from;
        return shiftedBits == T.Zero ? -1 : from + int.CreateTruncating(T.TrailingZeroCount(shiftedBits));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly Bitset<T> RotateRight(int count) => new(T.RotateRight(_bits, count));

    /// Clears the lowest set bit and gives its index; false when empty.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryPopLowest(out int index)
    {
        T bits = _bits;
        if (bits == T.Zero) { index = -1; return false; }
        index = int.CreateTruncating(T.TrailingZeroCount(bits));
        _bits = bits & (bits - T.One);
        return true;
    }

    /// Clears the highest set bit and gives its index; false when empty.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryPopHighest(out int index)
    {
        T bits = _bits;
        if (bits == T.Zero) { index = -1; return false; }
        index = s_length - 1 - int.CreateTruncating(T.LeadingZeroCount(bits));
        _bits &= ~(T.One << index);
        return true;
    }

    /// The index of the n-th set bit, counting from 0 at the lowest, by one pdep instruction.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly int GetNthSetBit(int n)
    {
        // Why typeof: pdep has a 64-bit and a 32-bit form; the narrower widths zero-extend into the 32-bit one
        if (typeof(T) == typeof(ulong))
            return BitOperations.TrailingZeroCount(Bmi2.X64.ParallelBitDeposit(1UL << n, ulong.CreateTruncating(_bits)));
        return BitOperations.TrailingZeroCount(Bmi2.ParallelBitDeposit(1U << n, uint.CreateTruncating(_bits)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool Overlaps(Bitset<T> other) => (_bits & other._bits) != T.Zero;

    /// A copy with the bit at index set, for a set of enum values: new Bitset64().With((int)Commodity.Corn).With((int)Commodity.Wheat).
    public readonly Bitset<T> With(int index) => new(_bits | (T.One << index));

    /// True when the set is empty (a filter's "any") or holds the bit at index.
    public readonly bool IsEmptyOrContains(int index) => _bits == T.Zero || (_bits & (T.One << index)) != T.Zero;

    /// True when the set is empty (a filter's "any") or shares a bit with other.
    public readonly bool IsEmptyOrOverlaps(Bitset<T> other) => _bits == T.Zero || (_bits & other._bits) != T.Zero;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool IsSubsetOf(Bitset<T> other) => (_bits & ~other._bits) == T.Zero;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool IsSupersetOf(Bitset<T> other) => other.IsSubsetOf(this);

    public static Bitset<T> operator &(Bitset<T> left, Bitset<T> right) => new(left._bits & right._bits);
    public static Bitset<T> operator |(Bitset<T> left, Bitset<T> right) => new(left._bits | right._bits);
    public static Bitset<T> operator ^(Bitset<T> left, Bitset<T> right) => new(left._bits ^ right._bits);
    public static Bitset<T> operator ~(Bitset<T> bitset) => new(~bitset._bits);
    public static bool operator ==(Bitset<T> left, Bitset<T> right) => left._bits == right._bits;
    public static bool operator !=(Bitset<T> left, Bitset<T> right) => left._bits != right._bits;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly Enumerator GetEnumerator() => new Enumerator(_bits);

    /// Walks the set bits' indexes from the lowest up.
    public struct Enumerator
    {
        private T _remainingBits;
        private int _current;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Enumerator(T bits)
        {
            _remainingBits = bits;
            _current = -1;
        }

        public readonly int Current => _current;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            if (_remainingBits == T.Zero) return false;
            _current = int.CreateTruncating(T.TrailingZeroCount(_remainingBits));
            _remainingBits &= _remainingBits - T.One;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly Enumerator GetEnumerator() => this;
    }

    /// "[ 3, 17, 40 ]", or "[]" when empty. Cold.
    public override readonly string ToString()
    {
        if (_bits == T.Zero) return "[]";
        StringBuilder stringBuilder = new StringBuilder(2 + Count * 4);
        stringBuilder.Append("[ ");
        bool isFirst = true;
        foreach (int bitIndex in this)
        {
            if (!isFirst) stringBuilder.Append(", ");
            stringBuilder.Append(bitIndex);
            isFirst = false;
        }
        stringBuilder.Append(" ]");
        return stringBuilder.ToString();
    }

    /// "| 1 | 0 | ... |", one cell per bit from index 0 up. Cold.
    public readonly string ToBitString()
    {
        StringBuilder stringBuilder = new StringBuilder(s_length * 4 + 1);
        stringBuilder.Append('|');
        for (int bitIndex = 0; bitIndex < s_length; bitIndex++)
        {
            stringBuilder.Append(' ');
            stringBuilder.Append(this[bitIndex] ? '1' : '0');
            stringBuilder.Append(" |");
        }
        return stringBuilder.ToString();
    }
}
