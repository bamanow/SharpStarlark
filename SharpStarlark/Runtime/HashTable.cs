using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using System.Threading;

namespace SharpStarlark.Runtime;

/// <summary>
/// Insertion-ordered hash table backing <see cref="StarlarkDict"/> and <see cref="StarlarkSet"/>
/// (ported from go.starlark.net/starlark/hashtable.go).
/// </summary>
internal sealed class StarlarkHashTable
{
    private const int InitialBucketCount = 8;
    private const int MaxBucketCount = 1 << 30;
    private const uint FnvOffset32 = 2166136261u;
    private const uint FnvPrime32 = 16777619u;

    internal sealed class Entry(uint hash, IStarlarkValue key, IStarlarkValue value)
    {
        public readonly uint Hash = hash;
        public readonly IStarlarkValue Key = key;
        public IStarlarkValue Value = value;
        public Entry? Next;       // insertion-order next
        public Entry? Prev;       // insertion-order prev
        public Entry? BucketNext; // bucket collision chain
    }

    private Entry?[]? _buckets;
    private Entry? _tail;
    private int _count;
    private uint _iterCount;
    private int _frozen;

    internal Entry? Head { get; private set; }

    public int Count => _count;

    /// <summary>
    /// Pre-sizes the bucket array to hold <paramref name="size"/> entries without resizing.
    /// </summary>
    public void Init(int size)
    {
        if (size <= 0 || _buckets is not null)
            return;

        // Size for 0.75 max load factor, rounded up to a power of two.
        var needed = ((long)size * 4 + 2) / 3;
        var cap = needed >= MaxBucketCount
            ? MaxBucketCount
            : (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(InitialBucketCount, needed));

        _buckets = new Entry?[cap];
    }

    internal bool IsFrozen => Volatile.Read(ref _frozen) != 0;

    internal bool TryBeginFreeze() =>
        Volatile.Read(ref _frozen) == 0 && Interlocked.CompareExchange(ref _frozen, 1, 0) == 0;

    internal void RollbackFreeze() => Volatile.Write(ref _frozen, 0);

    internal void PushChildren(Stack<IStarlarkValue> worklist)
    {
        for (var e = Head; e is not null; e = e.Next)
        {
            worklist.Push(e.Key);
            worklist.Push(e.Value);
        }
    }

    internal void PushKeys(Stack<IStarlarkValue> worklist)
    {
        for (var e = Head; e is not null; e = e.Next)
            worklist.Push(e.Key);
    }

    public void Freeze() => StarlarkValueOps.FreezeHashTable(this);

    internal void CheckMutable(string verb)
    {
        if (Volatile.Read(ref _frozen) != 0)
            throw new StarlarkEvalException($"cannot {verb} frozen hash table");
        if (_iterCount > 0)
            throw new StarlarkEvalException($"cannot {verb} hash table during iteration");
    }

    public void Insert(IStarlarkValue k, IStarlarkValue v) =>
        Insert(k, v, thread: null, context: "hash table");

    /// <summary>
    /// Inserts or updates <paramref name="k"/> with <paramref name="v"/>, charging
    /// <see cref="AllocCost.HashEntryBytes"/> against <paramref name="thread"/> only when
    /// a new entry is added. Returns <c>true</c> if a new entry was inserted, or <c>false</c>
    /// if an existing key was updated.
    /// </summary>
    internal bool Insert(IStarlarkValue k, IStarlarkValue v, StarlarkThread? thread, string context = "hash table")
    {
        CheckMutable("insert into");
        var h = StarlarkValueOps.Hash(k, thread);

        if (_buckets is not null)
        {
            var bucketIdx = (int)(h & (uint)(_buckets.Length - 1));
            for (var e = _buckets[bucketIdx]; e is not null; e = e.BucketNext)
            {
                thread?.Step();
                if (e.Hash == h && StarlarkValueOps.Equal(e.Key, k, thread))
                {
                    e.Value = v;
                    return false;
                }
            }
        }

        // Charge before allocating buckets or Entry so budget failures leave the table intact.
        StarlarkEval.ChargeAllocLimit(thread, AllocCost.HashEntryBytes, context);

        if (_buckets is null)
        {
            _buckets = new Entry?[InitialBucketCount];
        }
        else if ((long)(_count + 1) * 4 > (long)_buckets.Length * 3 && _buckets.Length < MaxBucketCount)
        {
            thread?.Step(StarlarkThread.BulkStepCost(_count));
            Grow();
        }

        var idx = (int)(h & (uint)(_buckets.Length - 1));
        var entry = new Entry(h, k, v)
        {
            BucketNext = _buckets[idx],
            Prev = _tail,
        };
        _buckets[idx] = entry;

        if (_tail is not null)
            _tail.Next = entry;
        else
            Head = entry;

        _tail = entry;
        _count++;
        return true;
    }

    private void Grow()
    {
        var newSize = _buckets is null
            ? InitialBucketCount
            : Math.Min(_buckets.Length << 1, MaxBucketCount);
        var newBuckets = new Entry?[newSize];
        var mask = (uint)(newSize - 1);

        // Relink existing Entry nodes directly using their cached hashes;
        // insertion order (Head -> Next) is preserved with zero allocations.
        for (var e = Head; e is not null; e = e.Next)
        {
            var idx = (int)(e.Hash & mask);
            e.BucketNext = newBuckets[idx];
            newBuckets[idx] = e;
        }

        _buckets = newBuckets;
    }

    public bool TryLookup(IStarlarkValue k, out IStarlarkValue v) =>
        TryLookup(k, out v, thread: null);

    internal bool TryLookup(IStarlarkValue k, out IStarlarkValue v, StarlarkThread? thread)
    {
        var entry = FindEntry(k, thread);
        if (entry is not null)
        {
            v = entry.Value;
            return true;
        }

        v = StarlarkNone.Instance;
        return false;
    }

    /// <summary>
    /// Looks up <paramref name="k"/> using a precomputed <paramref name="hash"/> while preserving
    /// the remaining structural comparison recursion budget <paramref name="compareDepth"/>.
    /// </summary>
    internal bool TryLookupByHash(
        uint hash, IStarlarkValue k, out IStarlarkValue v, int compareDepth, StarlarkThread? thread = null)
    {
        if (compareDepth < 1)
            throw new StarlarkEvalException("comparison exceeded maximum recursion depth", StarlarkErrorKind.TraversalLimitExceeded);

        if (_buckets is not null && _count > 0)
        {
            var idx = (int)(hash & (uint)(_buckets.Length - 1));
            for (var e = _buckets[idx]; e is not null; e = e.BucketNext)
            {
                thread?.Step();
                if (e.Hash == hash && StarlarkValueOps.EqualDepth(e.Key, k, compareDepth, thread))
                {
                    v = e.Value;
                    return true;
                }
            }
        }

        v = StarlarkNone.Instance;
        return false;
    }

    internal bool ContainsByHash(uint hash, IStarlarkValue k, int compareDepth, StarlarkThread? thread = null) =>
        TryLookupByHash(hash, k, out _, compareDepth, thread);

    private Entry? FindEntry(IStarlarkValue k, StarlarkThread? thread = null)
    {
        // Always compute hash first so unhashable keys raise even on an empty table.
        var h = StarlarkValueOps.Hash(k, thread);
        if (_buckets is null || _count == 0)
            return null;

        var idx = (int)(h & (uint)(_buckets.Length - 1));
        for (var e = _buckets[idx]; e is not null; e = e.BucketNext)
        {
            thread?.Step();
            if (e.Hash == h && StarlarkValueOps.Equal(e.Key, k, thread))
                return e;
        }

        return null;
    }

    public bool TryDelete(IStarlarkValue k, out IStarlarkValue v) =>
        TryDelete(k, out v, thread: null);

    internal bool TryDelete(IStarlarkValue k, out IStarlarkValue v, StarlarkThread? thread)
    {
        CheckMutable("delete from");
        var h = StarlarkValueOps.Hash(k, thread);

        if (_buckets is null || _count == 0)
        {
            v = StarlarkNone.Instance;
            return false;
        }

        var idx = (int)(h & (uint)(_buckets.Length - 1));
        Entry? prevInBucket = null;
        for (var e = _buckets[idx]; e is not null; prevInBucket = e, e = e.BucketNext)
        {
            thread?.Step();
            if (e.Hash == h && StarlarkValueOps.Equal(e.Key, k, thread))
            {
                // Unlink from bucket chain
                if (prevInBucket is null)
                    _buckets[idx] = e.BucketNext;
                else
                    prevInBucket.BucketNext = e.BucketNext;

                // Unlink from insertion-order doubly-linked list
                if (e.Prev is not null)
                    e.Prev.Next = e.Next;
                else
                    Head = e.Next;

                if (e.Next is not null)
                    e.Next.Prev = e.Prev;
                else
                    _tail = e.Prev;

                e.BucketNext = null;
                e.Prev = null;
                e.Next = null;
                _count--;

                v = e.Value;
                return true;
            }
        }

        v = StarlarkNone.Instance;
        return false;
    }

    public void Clear() => Clear(thread: null);

    internal void Clear(StarlarkThread? thread)
    {
        CheckMutable("clear");
        if (_count == 0)
            return;

        if (_buckets is not null)
        {
            thread?.Step(StarlarkThread.BulkStepCost(_buckets.Length));
            Array.Clear(_buckets);
        }

        Head = null;
        _tail = null;
        _count = 0;
    }

    public void AddAll(StarlarkHashTable other)
    {
        CheckMutable("insert into");
        if (ReferenceEquals(this, other) || other._count == 0)
            return;

        if (_buckets is null)
            Init(other._count);

        for (var e = other.Head; e is not null; e = e.Next)
            Insert(e.Key, e.Value);
    }

    public bool TryFirst(out IStarlarkValue key)
    {
        if (Head is null)
        {
            key = StarlarkNone.Instance;
            return false;
        }

        key = Head.Key;
        return true;
    }

    public List<IStarlarkValue> Keys()
    {
        var keys = new List<IStarlarkValue>(_count);
        for (var e = Head; e is not null; e = e.Next)
            keys.Add(e.Key);
        return keys;
    }

    public IReadOnlyList<StarlarkTuple> Items()
    {
        var items = new List<StarlarkTuple>(_count);
        for (var e = Head; e is not null; e = e.Next)
            items.Add(StarlarkTuple.Of(e.Key, e.Value));
        return items;
    }

    /// <summary>
    /// Counts the number of distinct keys yielded by <paramref name="iter"/> that exist in this table.
    /// </summary>
    public int CountDistinct(IStarlarkIterator iter) =>
        CountDistinct(iter, thread: null);

    internal int CountDistinct(IStarlarkIterator iter, StarlarkThread? thread)
    {
        HashSet<Entry>? seen = null;
        while (iter.Next(out var k))
        {
            var entry = FindEntry(k, thread);
            if (entry is not null)
            {
                seen ??= new HashSet<Entry>(ReferenceEqualityComparer.Instance);
                seen.Add(entry);
            }
        }

        return seen?.Count ?? 0;
    }

    public IStarlarkIterator Iterate()
    {
        var tracked = Volatile.Read(ref _frozen) == 0;
        if (tracked)
            _iterCount++;
        return new KeyIterator(this, tracked);
    }

    private sealed class KeyIterator(StarlarkHashTable ht, bool tracked) : IStarlarkIterator
    {
        private Entry? _cur = ht.Head;
        private bool _done;

        public bool Next(out IStarlarkValue value)
        {
            if (_cur is not null)
            {
                value = _cur.Key;
                _cur = _cur.Next;
                return true;
            }

            value = StarlarkNone.Instance;
            return false;
        }

        public void Done()
        {
            if (!_done)
            {
                _done = true;
                if (tracked)
                    ht._iterCount--;
            }
        }
    }

    // -----------------------------------------------------------------------
    // Hashing Helpers (FNV-1a 32-bit over UTF-8 bytes)
    // -----------------------------------------------------------------------

    public static uint HashBytes(ReadOnlySpan<byte> bytes)
    {
        uint h = FnvOffset32;
        for (var i = 0; i < bytes.Length; i++)
        {
            h ^= bytes[i];
            h = unchecked(h * FnvPrime32);
        }
        return h;
    }

    public static uint HashString(string s)
    {
        uint h = FnvOffset32;
        for (var i = 0; i < s.Length; i++)
        {
            var ch = s[i];
            if (ch >= 0x80)
                return HashUtf8Suffix(s.AsSpan(i), h);

            h ^= ch;
            h = unchecked(h * FnvPrime32);
        }
        return h;
    }

    private static uint HashUtf8Suffix(ReadOnlySpan<char> suffix, uint h)
    {
        var byteCount = Encoding.UTF8.GetByteCount(suffix);
        byte[]? rented = null;
        Span<byte> buf = byteCount <= 256
            ? stackalloc byte[byteCount]
            : (rented = ArrayPool<byte>.Shared.Rent(byteCount)).AsSpan(0, byteCount);

        try
        {
            var written = Encoding.UTF8.GetBytes(suffix, buf);
            for (var i = 0; i < written; i++)
            {
                h ^= buf[i];
                h = unchecked(h * FnvPrime32);
            }
            return h;
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }
}