using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Services;

/// <summary>Transpose one bounded row batch at a time. Each column in a batch is one sequential range.</summary>
internal sealed class SsdColumns
{
    private readonly FileStream _file;
    private readonly int _rows, _width, _stride;
    private readonly long _start;
    private readonly Page?[] _pages;
    private double[] _batch = [];
    private int _first;
    private sealed class Page
    {
        public double[]? Data;
        public LinkedListNode<Page>? Node;
    }

    // The global LRU holds only numeric buffers, never a dataset or its file handle.
    private static readonly LinkedList<Page> Hot = new();
    private static long _bytes;
    [ThreadStatic] private static Page? _previous;
    [ThreadStatic] private static double[]? _scratch;
    [ThreadStatic] private static Page? _lastScan;
    [ThreadStatic] private static bool Scanning;

    internal readonly struct Scan : IDisposable
    {
        private readonly bool _previous;
        internal Scan(bool enabled)
        {
            _previous = Scanning;
            Scanning = enabled;
        }
        public void Dispose() => Scanning = _previous;
    }

    internal SsdColumns(FileStream file, int rows, int width, RawMeasurementStore? owner, long start = 0)
    {
        if (owner != null) Attach(owner);
        _file = file; _rows = rows; _width = width; _start = start;
        _stride = Math.Min(16384, Math.Max(1, 2097152 / width));
        _pages = new Page?[checked(((rows - 1) / _stride + 1) * width)];
    }

    // A merged view may retain rows from only one input. Keep the numeric file alive
    // until the last source lease is released, regardless of which input was first.
    private int _owners;
    internal void Attach(RawMeasurementStore owner)
    {
        owner.Attach(this);
        _owners++;
    }

    internal void Release()
    {
        if (Interlocked.Decrement(ref _owners) > 0) return;
        _file.Dispose();
        lock (Hot)
        {
            foreach (var page in _pages)
            {
                if (page?.Node == null) continue;
                Hot.Remove(page.Node);
                _bytes -= page.Data!.Length * sizeof(double);
                page.Node = null;
                page.Data = null;
            }
        }
    }

    internal void StartRow(int row)
    {
        if (row % _stride != 0) return;
        if (row > 0) FlushBatch(row);
        _first = row;
        int count = Math.Min(_rows - row, _stride) * _width;
        if (_batch.Length < count) _batch = new double[count];
        Array.Fill(_batch, double.NaN, 0, count);
    }

    internal void Set(int column, int row, double value) =>
        _batch[column * Math.Min(_stride, _rows - _first) + row - _first] = value;

    private void FlushBatch(int next) =>
        _file.Write(MemoryMarshal.AsBytes(_batch.AsSpan(0, (next - _first) * _width)));

    internal void Finish()
    {
        FlushBatch(_rows);
        _file.Flush();
        _batch = [];
    }

    internal void CopyTo(Stream target)
    {
        _file.Position = 0;
        SsdStorage.Copy(_file, target);
    }

    internal static void Trim()
    {
        lock (Hot)
        {
            while (Hot.First is { } node)
            {
                node.Value.Data = null;
                node.Value.Node = null;
                Hot.RemoveFirst();
            }
            _bytes = 0;
        }
    }

    private double[] Block(int column, int first)
    {
        int slot = first / _stride * _width + column;
        var page = _pages[slot] ?? Interlocked.CompareExchange(ref _pages[slot], new Page(), null) ?? _pages[slot]!;
        int count = Math.Min(_stride, _rows - first);
        var values = Volatile.Read(ref page.Data);
        if (values != null && (Scanning || _previous == page)) return values;
        if (Scanning)
        {
            // A full summary scan must not evict interactive pages, or fill RAM with one-use columns.
            if (_lastScan == page) return _scratch!;
            _lastScan = null;
            if (_scratch == null || _scratch.Length < count) _scratch = new double[count];
            Read(_scratch);
            _lastScan = page;
            return _scratch;
        }
        _previous = page;
        lock (page)
        {
            values = page.Data;
            if (values == null)
            {
                values = new double[count];
                Read(values);
            }
            lock (Hot)
            {
                if (page.Node != null) Hot.Remove(page.Node);
                else _bytes += count * sizeof(double);
                page.Node = Hot.AddLast(page);
                Volatile.Write(ref page.Data, values);
                while (_bytes > SsdStorage.Current.PageBudget && Hot.First is { } node)
                {
                    _bytes -= node.Value.Data!.Length * sizeof(double);
                    Volatile.Write(ref node.Value.Data, null);
                    node.Value.Node = null;
                    Hot.RemoveFirst();
                }
            }
            return values;
        }

        void Read(double[] buffer)
        {
            long offset = _start + ((long)first * _width + (long)column * count) * sizeof(double);
            var bytes = MemoryMarshal.AsBytes(buffer.AsSpan(0, count));
            while (!bytes.IsEmpty)
            {
                int read = RandomAccess.Read(_file.SafeFileHandle, bytes, offset);
                if (read == 0) throw new EndOfStreamException("SSD 数值缓存不完整，请清理缓存并重新打开。");
                bytes = bytes[read..];
                offset += read;
            }
        }
    }

    internal double Get(int column, int row)
    {
        int first = row / _stride * _stride;
        return Block(column, first)[row - first];
    }

    internal void Copy(int column, Span<double> target)
    {
        for (int first = 0; first < _rows; first += _stride)
        {
            AnalysisOperation.CheckCancellation();
            Block(column, first).AsSpan(0, Math.Min(_rows - first, _stride)).CopyTo(target[first..]);
        }
    }

    internal void Prefetch(int column, CancellationToken token)
    {
        int end = Math.Min(_rows, 524288);
        for (int first = 0; first < end && !token.IsCancellationRequested; first += _stride)
            Block(column, first);
    }
}

// Missing/non-numeric positions cost one bit plus one prefix count per 64 rows.
internal sealed class SsdValidity
{
    private readonly ulong[] _bits;
    private int[] _ends = [];
    internal SsdValidity(int rows, int filled)
    {
        _bits = new ulong[(rows + 63) / 64];
        Array.Fill(_bits, ulong.MaxValue, 0, filled / 64);
        if (filled % 64 != 0) _bits[filled / 64] = (1UL << (filled % 64)) - 1;
    }
    internal void Mark(int row) => _bits[row / 64] |= 1UL << (row % 64);
    internal bool Contains(int row) => (_bits[row / 64] & (1UL << (row % 64))) != 0;
    internal int Finish()
    {
        _ends = new int[_bits.Length];
        int count = 0;
        for (int i = 0; i < _bits.Length; i++) _ends[i] = count += BitOperations.PopCount(_bits[i]);
        return count;
    }
    internal int Row(int index)
    {
        int lo = 0, hi = _ends.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (_ends[mid] <= index) lo = mid + 1;
            else hi = mid;
        }
        int skip = index - (lo > 0 ? _ends[lo - 1] : 0);
        ulong word = _bits[lo];
        if (System.Runtime.Intrinsics.X86.Bmi2.X64.IsSupported)
            word = System.Runtime.Intrinsics.X86.Bmi2.X64.ParallelBitDeposit(1UL << skip, word);
        else while (skip-- > 0) word &= word - 1;
        return lo * 64 + BitOperations.TrailingZeroCount(word);
    }
    internal void Write(BinaryWriter writer)
    {
        foreach (ulong word in _bits) writer.Write(word);
    }
    internal static SsdValidity Read(BinaryReader reader, int rows)
    {
        var mask = new SsdValidity(rows, 0);
        for (int i = 0; i < mask._bits.Length; i++) mask._bits[i] = reader.ReadUInt64();
        return mask;
    }
}
