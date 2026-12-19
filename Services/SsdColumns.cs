using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Services;

/// <summary>Transpose one bounded row batch at a time. Each column in a batch is one sequential range.</summary>
internal sealed class SsdColumns
{
    private FileStream _file;
    private readonly int _rows, _width, _stride;
    private long _start;
    private readonly Page?[] _pages;
    private double[] _batch = [];
    private float[] _stdfBatch = [];
    internal bool NativeStdf { get; }
    private readonly int _cellBytes;
    private int _first, _rowBatch = -1;
    private sealed class Page
    {
        public byte[]? Data;
        public LinkedListNode<Page>? Node;
    }

    // The global LRU holds only numeric buffers, never a dataset or its file handle.
    private static readonly LinkedList<Page> Hot = new();
    private static long _bytes;
    [ThreadStatic] private static Page? _previous;
    [ThreadStatic] private static byte[]? _scratch;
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

    internal SsdColumns(FileStream file, int rows, int width, RawMeasurementStore? owner, long start = 0, bool nativeStdf = false)
    {
        if (owner != null) Attach(owner);
        _file = file; _rows = rows; _width = width; _start = start;
        _stride = Math.Min(16384, Math.Max(1, 2097152 / width));
        NativeStdf = nativeStdf;
        _cellBytes = nativeStdf ? sizeof(float) : sizeof(double);
        // Row-wise reads (Run, export, merge) share one batch per source, counted in
        // the same LRU. A sequential export should not evict the interactive columns.
        _pages = new Page?[checked(((rows - 1) / _stride + 1) * width + (nativeStdf ? 1 : 0))];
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
                _bytes -= page.Data!.Length;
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
        if (NativeStdf)
        {
            if (_stdfBatch.Length < count) _stdfBatch = new float[count];
            return;
        }
        if (_batch.Length < count) _batch = new double[count];
        Array.Fill(_batch, double.NaN, 0, count);
    }

    internal void Set(int column, int row, double value) =>
        _batch[column * Math.Min(_stride, _rows - _first) + row - _first] = value;

    internal void SetStdfRow(int row, ReadOnlySpan<float> values)
    {
        int count = Math.Min(_stride, _rows - _first);
        for (int column = 0, index = row - _first; column < values.Length; column++, index += count)
            _stdfBatch[index] = values[column];
    }

    private void FlushBatch(int next)
    {
        int count = (next - _first) * _width;
        _file.Write(NativeStdf ? MemoryMarshal.AsBytes(_stdfBatch.AsSpan(0, count))
            : MemoryMarshal.AsBytes(_batch.AsSpan(0, count)));
    }

    internal void Finish()
    {
        FlushBatch(_rows);
        _file.Flush();
        _batch = [];
        _stdfBatch = [];
    }

    internal void CopyTo(Stream target)
    {
        _file.Position = 0;
        SsdStorage.Copy(_file, target);
    }

    internal void UseSnapshot(string path, long start)
    {
        _file.Dispose();
        _file = SsdStorage.Open(path);
        _start = start;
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

    private byte[] Block(int column, int first)
    {
        int slot = column < 0 ? _pages.Length - 1 : first / _stride * _width + column;
        var page = _pages[slot] ?? Interlocked.CompareExchange(ref _pages[slot], new Page(), null) ?? _pages[slot]!;
        int count = Math.Min(_stride, _rows - first);
        var values = Volatile.Read(ref page.Data);
        // RawMeasurementStore serializes copying a row. No caller retains the batch buffer.
        bool refill = column < 0 && _rowBatch != first;
        if (!refill && values != null && (Scanning || _previous == page)) return values;
        int size = count * _cellBytes * (column < 0 ? _width : 1);
        long offset = _start + ((long)first * _width + (long)Math.Max(0, column) * count) * _cellBytes;
        if (Scanning && column >= 0)
        {
            // A full summary scan must not evict interactive pages, or fill RAM with one-use columns.
            if (_lastScan == page) return _scratch!;
            _lastScan = null;
            if (_scratch == null || _scratch.Length < size) _scratch = new byte[size];
            ReadBlock(offset, _scratch.AsSpan(0, size));
            _lastScan = page;
            return _scratch;
        }
        _previous = page;
        lock (page)
        {
            values = page.Data;
            if (values == null || refill)
            {
                if (values == null || values.Length != size) values = new byte[size];
                if (column < 0) _rowBatch = -1;
                ReadBlock(offset, values);
                if (column < 0) _rowBatch = first;
            }
            lock (Hot)
            {
                if (page.Node != null)
                {
                    Hot.Remove(page.Node);
                    Hot.AddLast(page.Node);
                    _bytes -= page.Data!.Length;
                }
                else page.Node = Hot.AddLast(page);
                _bytes += size;
                Volatile.Write(ref page.Data, values);
                while (_bytes > SsdStorage.Current.PageBudget && Hot.First is { } node)
                {
                    _bytes -= node.Value.Data!.Length;
                    Volatile.Write(ref node.Value.Data, null);
                    node.Value.Node = null;
                    Hot.RemoveFirst();
                }
            }
            return values;
        }
    }

    private void ReadBlock(long offset, Span<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            int read = RandomAccess.Read(_file.SafeFileHandle, bytes, offset);
            if (read == 0) throw new EndOfStreamException("SSD 数值缓存不完整，请清理缓存并重新打开。");
            bytes = bytes[read..];
            offset += read;
        }
    }

    // A merge visits whole text sources in order. Keep just one transposed
    // batch for the operation, without populating the interactive page cache.
    internal sealed class CsvBatchReader
    {
        private SsdColumns? _source;
        private double[] _buffer = [];
        private int _first, _count, _index;

        internal void Seek(SsdColumns source, int row)
        {
            int first = row / source._stride * source._stride;
            if (source != _source || first != _first)
            {
                _source = source;
                _first = first;
                _count = Math.Min(source._stride, source._rows - first);
                int size = _count * source._width;
                if (_buffer.Length < size) _buffer = new double[size];
                source.ReadBlock(source._start + (long)first * source._width * sizeof(double),
                    MemoryMarshal.AsBytes(_buffer.AsSpan(0, size)));
            }
            _index = row - first;
        }

        internal double this[int column] => _buffer[column * _count + _index];
    }

    internal double Get(int column, int row)
    {
        int first = row / _stride * _stride;
        var bytes = Block(column, first).AsSpan();
        return NativeStdf ? MemoryMarshal.Cast<byte, float>(bytes)[row - first]
            : MemoryMarshal.Cast<byte, double>(bytes)[row - first];
    }

    internal void CopyStdfRow(int row, Span<float> values)
    {
        int first = row / _stride * _stride;
        int count = Math.Min(_stride, _rows - first);
        var block = MemoryMarshal.Cast<byte, float>(Block(-1, first).AsSpan());
        for (int column = 0, index = row - first; column < values.Length; column++, index += count)
            values[column] = block[index];
    }

    internal void Copy(int column, Span<double> target, bool skipMissing = false)
    {
        int written = 0;
        for (int first = 0; first < _rows; first += _stride)
        {
            AnalysisOperation.CheckCancellation();
            int count = Math.Min(_rows - first, _stride);
            var bytes = Block(column, first).AsSpan(0, count * _cellBytes);
            if (NativeStdf)
            {
                var source = MemoryMarshal.Cast<byte, float>(bytes);
                if (skipMissing)
                {
                    foreach (float value in source) if (float.IsFinite(value)) target[written++] = value;
                }
                else for (int i = 0; i < source.Length; i++) target[first + i] = source[i];
            }
            else if (skipMissing)
            {
                foreach (double value in MemoryMarshal.Cast<byte, double>(bytes))
                    if (double.IsFinite(value)) target[written++] = value;
            }
            else MemoryMarshal.Cast<byte, double>(bytes).CopyTo(target[first..]);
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
    internal void Unmark(int row) => _bits[row / 64] &= ~(1UL << (row % 64));
    internal bool Contains(int row) => (_bits[row / 64] & (1UL << (row % 64))) != 0;
    // Inverse of Row: shared group indexes contain physical rows, while the
    // summary buffer contains only valid readings in acquisition order.
    internal int Ordinal(int row)
    {
        int block = row / 64;
        ulong bit = 1UL << (row % 64);
        ulong word = _bits[block];
        return (word & bit) == 0 ? -1 : _ends[block] - BitOperations.PopCount(word & ~(bit - 1));
    }
    internal int Finish()
    {
        _ends = new int[_bits.Length];
        int count = 0;
        for (int i = 0; i < _bits.Length; i++) _ends[i] = count += BitOperations.PopCount(_bits[i]);
        return count;
    }
    internal int Row(int index)
    {
        // The physical row lies between the requested ordinal and that ordinal
        // plus all missing cells. Dense partial retests usually need just one or two words.
        int lo = index / 64, hi = _ends.Length - (_ends[^1] - index - 1) / 64;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (_ends[mid] <= index) lo = mid + 1;
            else hi = mid;
        }
        int skip = index - (lo > 0 ? _ends[lo - 1] : 0);
        ulong word = _bits[lo];
        if (word == ulong.MaxValue) return lo * 64 + skip;
        if (System.Runtime.Intrinsics.X86.Bmi2.X64.IsSupported)
            word = System.Runtime.Intrinsics.X86.Bmi2.X64.ParallelBitDeposit(1UL << skip, word);
        else while (skip-- > 0) word &= word - 1;
        return lo * 64 + BitOperations.TrailingZeroCount(word);
    }
    internal void Write(BinaryWriter writer)
    {
        foreach (ulong word in _bits) writer.Write(word);
    }
    internal static SsdValidity Read(BinaryReader reader, int rows, int[]? positions)
    {
        var mask = new SsdValidity(rows, 0);
        for (int i = 0; i < mask._bits.Length; i++) mask._bits[i] = reader.ReadUInt64();
        return positions == null ? mask : mask.SelectRows(positions);
    }

    // Build one word at a time. Positions are in view order, not necessarily contiguous.
    internal SsdValidity SelectRows(int[] positions)
    {
        var selected = new SsdValidity(positions.Length, 0);
        for (int block = 0; block < selected._bits.Length; block++)
        {
            if ((block & 63) == 0) AnalysisOperation.CheckCancellation();
            int first = block * 64;
            int length = Math.Min(64, positions.Length - first);
            ulong word = 0;
            for (int bit = 0; bit < length; bit++)
            {
                int row = positions[first + bit];
                word |= ((_bits[row / 64] >> (row % 64)) & 1UL) << bit;
            }
            selected._bits[block] = word;
        }
        return selected;
    }
}
