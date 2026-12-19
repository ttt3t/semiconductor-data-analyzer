using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using SemiconductorCsvAnalyzer.Services;

namespace SemiconductorCsvAnalyzer.Models;

// A transient view over a delimited line or already decoded cells. Short CSV rows
// supply empty strings; only a null entry in an integrated/manual row means absent.
internal readonly ref struct MeasurementText
{
    private readonly ReadOnlySpan<string?> _decoded;
    private readonly ReadOnlySpan<char> _line;
    private readonly ReadOnlySpan<Range> _fields;
    private readonly ReadOnlySpan<int> _columns;

    internal MeasurementText(ReadOnlySpan<string?> decoded) => _decoded = decoded;
    internal MeasurementText(ReadOnlySpan<char> line, ReadOnlySpan<Range> fields, ReadOnlySpan<int> columns)
    {
        _line = line;
        _fields = fields;
        _columns = columns;
    }

    internal int Count => _columns.IsEmpty ? _decoded.Length : _columns.Length;
    internal bool Present(int i) => !_columns.IsEmpty || _decoded[i] != null;
    internal ReadOnlySpan<char> this[int i]
    {
        get
        {
            if (_columns.IsEmpty) return _decoded[i].AsSpan();
            int col = _columns[i];
            return col < _fields.Length ? _line[_fields[col]] : default;
        }
    }
}

/// <summary>Exact CSV text or native STDF R4 with a separate stream for invalid result descriptions.</summary>
internal sealed class RawMeasurementStore : IDisposable
{
    internal const byte StateAbsent = 0;
    internal const byte StateNumeric = 1;
    internal const byte StateNotApplicable = 2;
    internal const byte StateEmpty = 3;
    internal const byte StateText = 4;

    private FileStream _file;
    private FileStream? _stdfRows;
    private SsdColumns? _stdfColumns;
    internal SsdColumns? StdfColumns => _stdfColumns;
    private int _rowCount;
    private readonly object _gate = new();
    private RawRow? _cached;
    private bool _sealed;
    private int _leases;
    private bool _disposed;
    private readonly bool _operationOwned;

    private readonly List<WeakReference<SsdColumns>> _columns = new();
    internal void Attach(SsdColumns columns)
    {
        lock (_gate) _columns.Add(new(columns));
    }

    internal RawMeasurementStore(FileStream file)
    {
        _file = file;
        _sealed = true;
        _operationOwned = AnalysisOperation.Track(this);
    }

    internal void CopyTo(Stream target)
    {
        lock (_gate)
        {
            _file.Position = 0;
            SsdStorage.Copy(_file, target);
        }
    }

    internal void UseSnapshot(string path)
    {
        _file.Dispose();
        _file = SsdStorage.Open(path);
    }

    public RawMeasurementStore(bool stdf = false)
    {
        // A private snapshot remains valid if the source CSV is moved or overwritten.
        // DeleteOnClose also cleans up on process exit, including abnormal exits.
        var storage = AnalysisOperation.Storage;
        string path = Path.Combine(Path.GetTempPath(), "CsvAnalyzer-" + Guid.NewGuid().ToString("N") + ".rawcache");
        _file = storage.Enabled ? storage.Temporary("raw") : new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read,
            65536, FileOptions.DeleteOnClose | FileOptions.RandomAccess);
        if (stdf)
            _stdfRows = storage.Enabled ? storage.Temporary("stdf") : new FileStream(path + ".r4", FileMode.CreateNew,
                FileAccess.ReadWrite, FileShare.Read, 65536, FileOptions.DeleteOnClose | FileOptions.RandomAccess);
        _operationOwned = AnalysisOperation.Track(this);
    }

    internal MeasurementCollection Append(MeasurementSchema schema, MeasurementText values)
    {
        if (_sealed) throw new InvalidOperationException("原文快照已完成写入。");
        if (schema.Keys.Length != values.Count) throw new ArgumentException("测量值数量与测试项定义不一致。");
        int headerBytes = checked(values.Count * sizeof(int));
        int length = headerBytes;
        bool hasNull = false;
        for (int i = 0; i < values.Count; i++)
        {
            if (values.Present(i)) length = checked(length + values[i].Length * sizeof(char));
            else hasNull = true;
        }
        byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Max(1, length));
        byte[]? presence = hasNull ? new byte[(values.Count + 7) / 8] : null;
        int count = 0, end = 0;
        try
        {
            for (int i = 0; i < values.Count; i++)
            {
                bool present = !hasNull || values.Present(i);
                if (present)
                {
                    var value = values[i];
                    MemoryMarshal.AsBytes(value).CopyTo(buffer.AsSpan(headerBytes + end * sizeof(char)));
                    end += value.Length; count++;
                    if (presence != null) presence[i >> 3] |= (byte)(1 << (i & 7));
                }
                BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(i * sizeof(int)),
                    present ? checked(end + 1) : -checked(end + 1));
            }
            long offset = _file.Position;
            _file.Write(buffer.AsSpan(0, length));
            return MeasurementCollection.OnDisk(schema, this, offset, length, presence, count);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    public MeasurementCollection AppendStdf(MeasurementSchema schema, ReadOnlySpan<byte> states,
        Span<float> numbers, Dictionary<int, string>? invalidTexts)
    {
        if (_sealed) throw new InvalidOperationException("原文快照已完成写入。");
        if (schema.Keys.Length != states.Length || states.Length != numbers.Length)
            throw new ArgumentException("测量值数量与测试项定义不一致。");

        // Only finite results become numbers in StdfParser. Use the other encodings
        // for the three nonnumeric cases. The presence mask distinguishes absent from blank.
        int count = states.Length;
        byte[]? presence = null;
        for (int i = 0; i < states.Length; i++)
        {
            switch (states[i])
            {
                case StateNumeric: continue;
                case StateAbsent:
                    if (presence == null)
                    {
                        presence = new byte[(states.Length + 7) / 8];
                        Array.Fill(presence, byte.MaxValue);
                    }
                    presence[i >> 3] &= (byte)~(1 << (i & 7));
                    count--;
                    numbers[i] = float.NaN;
                    break;
                case StateEmpty: numbers[i] = float.NaN; break;
                case StateNotApplicable: numbers[i] = float.PositiveInfinity; break;
                case StateText: numbers[i] = float.NegativeInfinity; break;
            }
        }
        _stdfRows!.Write(MemoryMarshal.AsBytes(numbers));
        long offset = _file.Position;
        int length = 0;
        if (invalidTexts is { Count: > 0 })
        {
            // Only invalid measurements need text. Index their exact UTF-16 strings by source column.
            int n = invalidTexts.Count;
            int header = checked((1 + 2 * n) * sizeof(int));
            length = header;
            foreach (var value in invalidTexts.Values) length = checked(length + value.Length * sizeof(char));
            var buffer = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                var index = MemoryMarshal.Cast<byte, int>(buffer.AsSpan(0, header));
                index[0] = n;
                int slot = 0, end = 0;
                for (int col = 0; col < states.Length; col++)
                {
                    if (states[col] != StateText) continue;
                    string value = invalidTexts[col];
                    MemoryMarshal.AsBytes(value.AsSpan()).CopyTo(buffer.AsSpan(header + end * sizeof(char)));
                    index[1 + slot] = col;
                    index[1 + n + slot] = end += value.Length;
                    slot++;
                }
                _file.Write(buffer, 0, length);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
        return MeasurementCollection.OnDisk(schema, this, offset, length, presence, count, _rowCount++);
    }

    public void Seal()
    {
        _file.Flush(); _file.Position = 0;
        if (_stdfRows != null) { _stdfRows.Flush(); _stdfRows.Position = 0; }
        _sealed = true;
    }

    // Called before the source is published. Interactive columns and raw exports now
    // use the same R4 matrix. Do not retain a second copy in the working directory.
    internal void UseStdfColumns(SsdColumns columns)
    {
        _stdfColumns = columns;
        _cached = null;
        _stdfRows?.Dispose();
        _stdfRows = null;
    }

    public RawRow Read(long offset, int length, int fields, int stdfRow)
    {
        lock (_gate)
        {
            if (!_sealed) throw new InvalidOperationException("原文快照尚未完成写入。");
            long key = stdfRow >= 0 ? stdfRow : offset;
            if (_cached?.Offset == key) return _cached;
            int size = stdfRow >= 0 ? checked(length + fields * sizeof(float)) : length;
            byte[] bytes = new byte[size];
            ReadBytesLocked(offset, bytes, fields, stdfRow);
            return _cached = new RawRow(key, bytes, fields, stdfRow >= 0);
        }
    }

    public RawRow Read(long offset, int length, int fields, int stdfRow, ref byte[]? reusableBuffer)
    {
        lock (_gate)
        {
            if (!_sealed) throw new InvalidOperationException("原文快照尚未完成写入。");
            long key = stdfRow >= 0 ? stdfRow : offset;
            if (_cached?.Offset == key) return _cached;
            int size = stdfRow >= 0 ? checked(length + fields * sizeof(float)) : length;
            if (reusableBuffer == null || reusableBuffer.Length < size)
            {
                if (reusableBuffer != null) ArrayPool<byte>.Shared.Return(reusableBuffer);
                reusableBuffer = ArrayPool<byte>.Shared.Rent(Math.Max(65536, size));
            }
            ReadBytesLocked(offset, reusableBuffer.AsSpan(0, size), fields, stdfRow);
            return new RawRow(key, reusableBuffer, fields, stdfRow >= 0);
        }
    }

    private void ReadBytesLocked(long offset, Span<byte> destination, int fields, int stdfRow)
    {
        if (stdfRow >= 0)
        {
            var numbers = destination[..(fields * sizeof(float))];
            if (_stdfColumns != null)
                _stdfColumns.CopyStdfRow(stdfRow, MemoryMarshal.Cast<byte, float>(numbers));
            else
            {
                long position = (long)stdfRow * numbers.Length;
                if (_stdfRows!.Position != position) _stdfRows.Position = position;
                _stdfRows.ReadExactly(numbers);
            }
            destination = destination[numbers.Length..];
        }
        if (destination.IsEmpty) return;
        if (_file.Position != offset) _file.Position = offset;
        _file.ReadExactly(destination);
    }

    internal void Acquire()
    { lock (_gate) { ObjectDisposedException.ThrowIf(_disposed, this); _leases++; } }
    internal void Release()
    { lock (_gate) { if (_leases > 0 && --_leases == 0 && _operationOwned) Dispose(); } }
    internal void DisposeIfUnleased()
    { lock (_gate) { if (_leases == 0) Dispose(); } }
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true; _cached = null; _stdfRows?.Dispose(); _file.Dispose();
            foreach (var reference in _columns)
                if (reference.TryGetTarget(out var columns)) columns.Release();
        }
    }

    internal sealed class RawRow
    {
        public long Offset { get; }
        private readonly byte[] _bytes;
        private readonly int _fields;
        private readonly double[]? _unitFactors;
        private readonly bool _stdf;
        public RawRow(long offset, byte[] bytes, int fields, bool stdf, double[]? unitFactors = null)
        { Offset = offset; _bytes = bytes; _fields = fields; _stdf = stdf; _unitFactors = unitFactors; }
        internal RawRow WithUnitFactors(double[]? factors) => factors == null ? this : new(Offset, _bytes, _fields, _stdf, factors);
        internal ReadOnlySpan<float> StdfNumbers => MemoryMarshal.Cast<byte, float>(_bytes.AsSpan(0, _fields * sizeof(float)));
        private int End(int index) => Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(_bytes.AsSpan(index * sizeof(int)))) - 1;
        public bool IsNumeric(int index)
        {
            if (_unitFactors is { } factors && factors[index] != 1)
                return TryOriginalNumber(index, out double number) && double.IsFinite(number * factors[index]);
            return _stdf && float.IsFinite(StdfNumbers[index]);
        }
        public double ReadNumeric(int index)
        {
            if (_unitFactors is { } factors && factors[index] != 1)
                return TryOriginalNumber(index, out double number) ? number * factors[index] : double.NaN;
            return StdfNumbers[index];
        }
        public ReadOnlySpan<char> RawTextSpan(int index)
        {
            if (_unitFactors is { } factors && factors[index] != 1 && TryOriginalNumber(index, out double number))
                return (number * factors[index]).ToString("R", CultureInfo.InvariantCulture).AsSpan();
            return OriginalTextSpan(index);
        }
        private bool TryOriginalNumber(int index, out double number)
        {
            if (!_stdf) return DatasetService.TryValue(OriginalTextSpan(index), out number);
            number = StdfNumbers[index];
            return double.IsFinite(number);
        }
        private ReadOnlySpan<char> OriginalTextSpan(int index)
        {
            if (_stdf)
            {
                float value = StdfNumbers[index];
                if (!float.IsNegativeInfinity(value)) return StdfText(value);
                var extra = _bytes.AsSpan(_fields * sizeof(float));
                var header = MemoryMarshal.Cast<byte, int>(extra);
                int n = header[0];
                int slot = header.Slice(1, n).BinarySearch(index);
                int begin = slot == 0 ? 0 : header[n + slot];
                int end = header[n + slot + 1];
                return MemoryMarshal.Cast<byte, char>(extra[((1 + 2 * n) * sizeof(int))..]).Slice(begin, end - begin);
            }
            int start = index == 0 ? 0 : End(index - 1);
            return MemoryMarshal.Cast<byte, char>(_bytes.AsSpan(_fields * sizeof(int) + start * sizeof(char),
                (End(index) - start) * sizeof(char)));
        }
        internal static ReadOnlySpan<char> StdfText(double value) => double.IsNaN(value) ? default :
            double.IsPositiveInfinity(value) ? StdfParser.NotApplicableValue : value.ToString("R", CultureInfo.InvariantCulture);
    }
}
