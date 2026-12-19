using System.Collections;
using SemiconductorCsvAnalyzer.Services;

namespace SemiconductorCsvAnalyzer.Models;

/// <summary>Column values share the record table; sparse columns retain source row indexes.</summary>
public sealed class TestValueColumn : IList<TestValue>, IReadOnlyList<TestValue>
{
    private double[] _numbers = Array.Empty<double>();
    private float[]? _singleNumbers;
    private IReadOnlyList<CsvRecord> _records = Array.Empty<CsvRecord>();
    private int[]? _validRows;
    private bool _compact, _completed;
    private string? _testId;
    private int _count;
    private SsdColumns? _disk;
    private int _column;
    private SsdValidity? _valid;
    internal bool OnSsd => _disk != null || _source?.OnSsd == true;
    internal SsdColumns? Storage => _disk;
    internal IReadOnlyList<CsvRecord>? DenseRows => _completed && _count == _records.Count ? _records : null;
    // Groups can share physical row positions. Scatter order still requires identical dense ordinals.
    internal IReadOnlyList<CsvRecord>? GroupRows => _valid != null && _count >= _records.Count / 2 ? _records : DenseRows;
    internal SsdValidity? Validity => _valid;
    internal bool SharesRows(IReadOnlyList<CsvRecord> records) => _completed && ReferenceEquals(_records, records);
    internal void Prefetch(CancellationToken token)
    {
        if (_source != null) _source.Prefetch(token);
        else _disk?.Prefetch(_column, token);
    }

    internal void InitializeSsd(IReadOnlyList<CsvRecord> records, string testId, SsdColumns disk, int column, int[]? positions = null)
    {
        Clear();
        _disk = disk; _column = column; _records = records; _testId = testId; _sourceRows = positions;
    }

    internal void SaveValidity(System.IO.BinaryWriter writer)
    {
        writer.Write(_valid != null);
        _valid?.Write(writer);
    }

    internal void LoadValidity(System.IO.BinaryReader reader, int sourceCount, int[]? positions)
    {
        if (reader.ReadBoolean()) _valid = SsdValidity.Read(reader, sourceCount, positions);
        _count = _valid?.Finish() ?? _records.Count;
        if (_count == _records.Count) _valid = null;
        _completed = true;
    }
    private TestValueColumn? _source;
    private int[]? _sourceRows;
    private bool _sharedStorage;
    public int Count => _count;
    public bool IsReadOnly => false;
    internal double GetSourceRowValue(int row)
    {
        if ((uint)row >= (uint)_records.Count) throw new ArgumentOutOfRangeException(nameof(row));
        if (_valid != null && !_valid.Contains(row)) return double.NaN;
        if (_source != null && _validRows != null && Array.BinarySearch(_validRows, row) < 0)
            return double.NaN;
        return SourceNumber(row);
    }
    private double SourceNumber(int row)
    {
        if (_source != null) return _source.SourceNumber(_sourceRows![row]);
        int offset = _compact ? Array.BinarySearch(_validRows!, row) : row;
        return offset < 0 ? double.NaN : Number(offset);
    }
    internal double GetValueAt(int index)
    {
        int row = Row(index);
        return _source != null ? _source.SourceNumber(_sourceRows![row]) : Number(_compact ? index : row);
    }
    internal CsvRecord GetRecordAt(int index) => _records[Row(index)];
    private double Number(int offset) => _disk != null ? _disk.Get(_column, _sourceRows == null ? offset : _sourceRows[offset]) :
        _singleNumbers is { } singles ? singles[offset] : _numbers[offset];

    internal bool TryGetContiguousValues(out ReadOnlySpan<double> values)
    {
        if (_disk == null && _source == null && _singleNumbers == null && _valid == null && (_validRows == null || _compact))
        {
            values = _numbers.AsSpan(0, _count);
            return true;
        }
        values = default;
        return false;
    }

    internal void CopyValuesTo(Span<double> destination)
    {
        if (destination.Length < _count) throw new ArgumentException("Destination is too short.", nameof(destination));
        if (_disk != null)
        {
            if (_sourceRows == null) _disk.Copy(_column, destination, _valid != null);
            else for (int i = 0; i < _count; i++) destination[i] = GetValueAt(i);
            return;
        }
        if (TryGetContiguousValues(out var values))
        {
            values.CopyTo(destination);
            return;
        }
        if (_valid != null && _count >= _records.Count / 2)
        {
            int output = 0;
            for (int row = 0; row < _records.Count; row++)
                if (_valid.Contains(row)) destination[output++] = SourceNumber(row);
            return;
        }
        if (_source != null)
        {
            for (int i = 0; i < _count; i++) destination[i] = GetValueAt(i);
            return;
        }
        for (int i = 0; i < _count; i++) destination[i] = Number(i);
    }

    internal void Initialize(IReadOnlyList<CsvRecord> records, string testId, bool preferSingle = false)
    {
        _source = null; _sourceRows = null; _sharedStorage = false;
        _disk = null; _valid = null;
        _records = records; _testId = testId;
        if (preferSingle)
        {
            _numbers = Array.Empty<double>();
            _singleNumbers = new float[records.Count];
            Array.Fill(_singleNumbers, float.NaN);
        }
        else
        {
            _singleNumbers = null;
            _numbers = new double[records.Count];
            Array.Fill(_numbers, double.NaN);
        }
        _validRows = null; _count = 0;
        _compact = _completed = false;
    }

    // Share the immutable buffers, but let either side detach on edits. For an identity-only
    // change this replaces the row table directly, without retaining the previous one.
    internal TestValueColumn ShareWithRows(IReadOnlyList<CsvRecord> records)
    {
        _sharedStorage = true;
        var copy = (TestValueColumn)MemberwiseClone();
        copy._records = records;
        return copy;
    }

    internal void InitializeView(TestValueColumn source, IReadOnlyList<CsvRecord> records, int[] sourceRows, string testId,
        List<int>? changedRows)
    {
        Clear();
        _source = source.ShareWithRows(source._records);
        _sourceRows = sourceRows;
        _records = records;
        _testId = testId;
        _completed = true;
        // Project an existing mask without re-reading values. A partial retest can
        // also hide a present reading, but cannot restore a gap from an earlier view.
        if (source.DenseRows != null || source._valid != null)
        {
            _valid = source._valid?.SelectRows(sourceRows);
            if (changedRows != null)
                foreach (int row in changedRows)
                {
                    if ((row & 1023) == 0) AnalysisOperation.CheckCancellation();
                    if (records[row].Measurements.ContainsKey(testId)) continue;
                    (_valid ??= new SsdValidity(records.Count, records.Count)).Unmark(row);
                }
            _count = _valid?.Finish() ?? records.Count;
            if (_count == records.Count) _valid = null;
            return;
        }
        List<int>? valid = null;
        int nextChange = 0;
        for (int row = 0; row < records.Count; row++)
        {
            if ((row & 1023) == 0) AnalysisOperation.CheckCancellation();
            bool present = true;
            if (changedRows != null && nextChange < changedRows.Count && changedRows[nextChange] == row)
            {
                nextChange++;
                present = records[row].Measurements.ContainsKey(testId);
            }
            if (present && double.IsFinite(_source.GetSourceRowValue(sourceRows[row])))
            {
                _count++;
                valid?.Add(row);
            }
            else if (valid == null)
            {
                valid = new List<int>(row);
                for (int previous = 0; previous < row; previous++) valid.Add(previous);
            }
        }
        _validRows = valid?.ToArray();
    }
    internal void SetRow(int row, double number)
    {
        if (_completed) throw new InvalidOperationException("The column is already complete.");
        if (!double.IsFinite(number)) throw new ArgumentOutOfRangeException(nameof(number));
        if (_disk != null)
        {
            if (row != _count) _valid ??= new SsdValidity(_records.Count, _count);
            _valid?.Mark(row);
            if (!_disk.NativeStdf) _disk.Set(_column, row, number);
            _count++;
            return;
        }
        bool wasMissing = double.IsNaN(Number(row));
        if (_singleNumbers is { } singles)
        {
            float value = (float)number;
            // STDF R4 values are exact. Mixed imports or other higher precision
            // values promote the whole column rather than rounding a limit crossing.
            if ((double)value == number) singles[row] = value;
            else
            {
                _numbers = new double[singles.Length];
                for (int i = 0; i < singles.Length; i++) _numbers[i] = singles[i];
                _singleNumbers = null;
                _numbers[row] = number;
            }
        }
        else _numbers[row] = number;
        if (wasMissing) _count++;
    }
    internal void Complete()
    {
        if (_completed) return;
        _completed = true;
        int sourceCount = _records.Count;
        if (_count == sourceCount) return;
        if (_disk != null)
        {
            _valid ??= new SsdValidity(sourceCount, _count);
            _valid.Finish();
            return;
        }
        // Mostly filled columns retain their row layout. A few gaps should not
        // allocate one int per reading on the source and on each derived view.
        if ((long)_count * 5 >= (long)sourceCount * 3)
        {
            _valid = new SsdValidity(sourceCount, sourceCount);
            for (int row = 0; row < sourceCount; row++)
                if (!double.IsFinite(Number(row))) _valid.Unmark(row);
            _valid.Finish();
            return;
        }
        _compact = true;
        _validRows = new int[_count];
        var compactDoubles = _singleNumbers == null ? new double[_count] : null;
        var compactSingles = _singleNumbers != null ? new float[_count] : null;
        int next = 0;
        for (int row = 0; row < sourceCount; row++)
        {
            double number = Number(row);
            if (!double.IsFinite(number)) continue;
            _validRows[next] = row;
            if (compactDoubles != null) compactDoubles[next] = number;
            if (compactSingles != null) compactSingles[next] = (float)number;
            next++;
        }
        if (compactDoubles != null) _numbers = compactDoubles;
        if (compactSingles != null) _singleNumbers = compactSingles;
    }
    private int Row(int index)
    {
        if ((uint)index >= (uint)_count) throw new ArgumentOutOfRangeException(nameof(index));
        return _valid?.Row(index) ?? (_validRows == null ? index : _validRows[index]);
    }
    public TestValue this[int index]
    {
        get { int row = Row(index); return new TestValue(_records[row], GetValueAt(index), _testId); }
        set { Row(index); MakeEditable(); _numbers[index] = value.Value; ((List<CsvRecord>)_records)[index] = value.Record; }
    }

    // Compatibility for small manually constructed datasets and callers. Loaded data
    // uses Initialize/SetRow and never stores a record reference for each test cell.
    private void MakeEditable()
    {
        if (!_sharedStorage && _source == null && _testId == null && _validRows == null && _singleNumbers == null && _records is List<CsvRecord>) return;
        var numbers = new double[_count];
        var records = new List<CsvRecord>(_count);
        for (int i = 0; i < _count; i++) { int row = Row(i); numbers[i] = GetValueAt(i); records.Add(_records[row]); }
        _valid = null; _disk = null;
        _numbers = numbers; _singleNumbers = null; _records = records; _validRows = null; _testId = null;
        _source = null; _sourceRows = null; _sharedStorage = false;
        _compact = _completed = false;
    }
    public void Add(TestValue value)
    {
        MakeEditable();
        if (_count == _numbers.Length) Array.Resize(ref _numbers, Math.Max(4, checked(_count * 2)));
        _numbers[_count++] = value.Value;
        ((List<CsvRecord>)_records).Add(value.Record);
    }
    public void AddRange(IEnumerable<TestValue> values) { foreach (var value in values) Add(value); }
    public void Clear()
    { _disk = null; _valid = null; _numbers = Array.Empty<double>(); _singleNumbers = null; _records = Array.Empty<CsvRecord>(); _validRows = null; _testId = null; _count = 0; _compact = _completed = false; _source = null; _sourceRows = null; _sharedStorage = false; }
    public int IndexOf(TestValue value)
    { for (int i = 0; i < Count; i++) if (this[i].Equals(value)) return i; return -1; }
    public bool Contains(TestValue value) => IndexOf(value) >= 0;
    public void CopyTo(TestValue[] array, int index) { for (int i = 0; i < Count; i++) array[index + i] = this[i]; }
    public void Insert(int index, TestValue value)
    {
        if ((uint)index > (uint)_count) throw new ArgumentOutOfRangeException(nameof(index));
        MakeEditable();
        if (_count == _numbers.Length) Array.Resize(ref _numbers, Math.Max(4, checked(_count * 2)));
        Array.Copy(_numbers, index, _numbers, index + 1, _count - index);
        _numbers[index] = value.Value; ((List<CsvRecord>)_records).Insert(index, value.Record); _count++;
    }
    public void RemoveAt(int index)
    {
        Row(index); MakeEditable();
        Array.Copy(_numbers, index + 1, _numbers, index, _count - index - 1);
        ((List<CsvRecord>)_records).RemoveAt(index); _count--;
    }
    public bool Remove(TestValue value) { int i = IndexOf(value); if (i < 0) return false; RemoveAt(i); return true; }
    public IEnumerator<TestValue> GetEnumerator() { for (int i = 0; i < _count; i++) yield return this[i]; }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>Filtering keeps row indexes, without copying measurement objects or values.</summary>
public sealed class IndexedTestValues : IReadOnlyList<TestValue>
{
    private readonly IReadOnlyList<TestValue> _source;
    private readonly IReadOnlyList<int> _indices;
    public IndexedTestValues(IReadOnlyList<TestValue> source, IReadOnlyList<int> indices)
    { _source = source; _indices = indices; }
    public int Count => _indices.Count;
    public TestValue this[int index] => _source[_indices[index]];
    internal double GetValueAt(int index) => _source is TestValueColumn col ? col.GetValueAt(_indices[index]) : _source[_indices[index]].Value;
    internal CsvRecord GetRecordAt(int index) => _source is TestValueColumn col ? col.GetRecordAt(_indices[index]) : _source[_indices[index]].Record;

    internal void CopyValuesTo(Span<double> destination, ReadOnlySpan<double> column = default)
    {
        int n = _indices.Count;
        if (!column.IsEmpty)
        {
            for (int i = 0; i < n; i++) destination[i] = column[_indices[i]];
        }
        else if (_source is TestValueColumn col)
        {
            for (int i = 0; i < n; i++)
                destination[i] = col.GetValueAt(_indices[i]);
        }
        else
        {
            for (int i = 0; i < n; i++)
                destination[i] = _source[_indices[i]].Value;
        }
    }

    public static IndexedTestValues ForSite(IReadOnlyList<TestValue> source, string site)
        => ForScope(source, site, null);

    public static IndexedTestValues ForScope(IReadOnlyList<TestValue> source, string? site, string? wafer)
        => ForScope(source, site, wafer, default);

    internal static IndexedTestValues ForScope(IReadOnlyList<TestValue> source, string? site, string? wafer, CancellationToken token)
    {
        var indices = new List<int>();
        if (source is TestValueColumn col)
        {
            for (int i = 0; i < col.Count; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                var record = col.GetRecordAt(i);
                if ((site == null || record.SiteKey == site) &&
                    (wafer == null || record.WaferId == wafer))
                    indices.Add(i);
            }
            return new(source, indices);
        }
        for (int i = 0; i < source.Count; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            var value = source[i];
            if ((site == null || value.SiteKey == site) &&
                (wafer == null || value.WaferId == wafer)) indices.Add(i);
        }
        return new(source, indices);
    }
    public IEnumerator<TestValue> GetEnumerator() { for (int i = 0; i < Count; i++) yield return this[i]; }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
