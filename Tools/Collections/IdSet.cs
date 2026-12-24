using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Tools;

/// A set of small ids (instrument ids) of any capacity, walked in id order: a Bitset64 for more than 64 ids. Three levels of 64-bit
/// words, each bit of a level saying whether the word below it has any, so a walk of a few ids among thousands reads a few words.
/// One thread only. Hot path: the feed's changed books and the simulator's busy channels, every pass; allocates in its constructor only.
public sealed class IdSet
{
    public const int s_maximumCapacity = 64 * 64 * 64;   // 262,144: one top word

    private readonly ulong[] _idWords;        // bit id % 64 of word id / 64: the id is in the set
    private readonly ulong[] _summaryWords;   // bit w % 64 of word w / 64: _idWords[w] is not 0
    private ulong _topWord;                   // bit s: _summaryWords[s] is not 0

    public IdSet(int capacity)
    {
        if ((uint)(capacity - 1) >= s_maximumCapacity)
            throw new ArgumentOutOfRangeException(nameof(capacity), $"IdSet.IdSet: {capacity}, must be 1 to {s_maximumCapacity}");
        _idWords = new ulong[(capacity + 63) >> 6];
        _summaryWords = new ulong[(_idWords.Length + 63) >> 6];
    }

    public bool IsEmpty => _topWord == 0;

    /// True when the id is in the set; false for an id past its capacity.
    public bool this[int id]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            int wordIndex = id >> 6;
            return (uint)wordIndex < (uint)_idWords.Length && ((_idWords[wordIndex] >> (id & 63)) & 1UL) != 0;
        }
    }

    /// True when the set is empty, which a filter reads as "any", or holds the id.
    public bool IsEmptyOrContains(int id) => IsEmpty || this[id];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Set(int id)
    {
        int wordIndex = id >> 6;
        int summaryIndex = wordIndex >> 6;
        _idWords[wordIndex] |= 1UL << (id & 63);
        _summaryWords[summaryIndex] |= 1UL << (wordIndex & 63);
        _topWord |= 1UL << summaryIndex;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Clear(int id)
    {
        int wordIndex = id >> 6;
        int summaryIndex = wordIndex >> 6;
        if ((_idWords[wordIndex] &= ~(1UL << (id & 63))) != 0)
            return;
        if ((_summaryWords[summaryIndex] &= ~(1UL << (wordIndex & 63))) != 0)
            return;
        _topWord &= ~(1UL << summaryIndex);
    }

    /// Empties the set, touching only the words in use.
    public void ClearAll()
    {
        while (_topWord != 0)
        {
            int summaryIndex = BitOperations.TrailingZeroCount(_topWord);
            for (ulong _summaryWord = _summaryWords[summaryIndex]; _summaryWord != 0; _summaryWord &= _summaryWord - 1)
                _idWords[(summaryIndex << 6) + BitOperations.TrailingZeroCount(_summaryWord)] = 0;
            _summaryWords[summaryIndex] = 0;
            _topWord &= _topWord - 1;
        }
    }

    public IdSetEnumerator GetEnumerator() => new(this);

    /// Walks the ids in order. The id just returned may be cleared during the walk; an id set during it may or may not be seen.
    public struct IdSetEnumerator
    {
        private readonly IdSet _idSet;
        private ulong _topWord;       // what is left to walk of each level
        private ulong _summaryWord;
        private ulong _idWord;
        private int _summaryIndex;
        private int _wordIndex;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal IdSetEnumerator(IdSet idSet)
        {
            _idSet = idSet;
            _topWord = idSet._topWord;
        }

        public int Current { get; private set; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            while (_idWord == 0)
            {
                while (_summaryWord == 0)
                {
                    if (_topWord == 0)
                        return false;
                    _summaryIndex = BitOperations.TrailingZeroCount(_topWord);
                    _topWord &= _topWord - 1;
                    _summaryWord = _idSet._summaryWords[_summaryIndex];
                }
                _wordIndex = (_summaryIndex << 6) + BitOperations.TrailingZeroCount(_summaryWord);
                _summaryWord &= _summaryWord - 1;
                _idWord = _idSet._idWords[_wordIndex];
            }
            Current = (_wordIndex << 6) + BitOperations.TrailingZeroCount(_idWord);
            _idWord &= _idWord - 1;
            return true;
        }
    }
}
