using System.Collections;

namespace SemiconductorCsvAnalyzer.Models;

public sealed class MeasurementSchema
{
    internal string[] Keys { get; }
    internal Dictionary<string, int> Indices { get; }
    internal double[]? UnitFactors { get; }
    public MeasurementSchema(IEnumerable<string> keys, double[]? unitFactors = null)
    {
        Keys = keys.ToArray();
        Indices = new Dictionary<string, int>(Keys.Length, StringComparer.Ordinal);
        for (int i = 0; i < Keys.Length; i++) Indices.Add(Keys[i], i);
        if (unitFactors != null && (unitFactors.Length != Keys.Length || unitFactors.Any(f => !double.IsFinite(f) || f <= 0)))
            throw new ArgumentException("单位换算定义无效。");
        UnitFactors = unitFactors?.Any(f => f != 1) == true ? unitFactors.ToArray() : null;
    }
}

/// <summary>Raw-cell access by disk offset. Dense rows need no per-cell in-memory index.</summary>
public sealed class MeasurementCollection : IReadOnlyDictionary<string, string>
{
    private MeasurementSchema? _schema;
    private RawMeasurementStore? _store;
    private long _offset;
    private int _length, _count, _stdfRow;
    private byte[]? _presence;
    private Dictionary<string, string>? _editable;
    internal bool IsOnDisk => _store != null;
    internal RawMeasurementStore? RawStore => _store;

    public MeasurementCollection() => _editable = new();
    private MeasurementCollection(Dictionary<string, string> values) => _editable = values;
    private MeasurementCollection(MeasurementSchema schema, RawMeasurementStore store, long offset, int length,
        byte[]? presence, int count, int stdfRow)
    {
        _schema = schema; _store = store; _offset = offset; _length = length;
        _presence = presence; _count = count; _stdfRow = stdfRow;
    }
    public static implicit operator MeasurementCollection(Dictionary<string, string> values) => new(values);
    public MeasurementCollection(MeasurementSchema schema, IReadOnlyList<string?> values)
    {
        if (schema.Keys.Length != values.Count) throw new ArgumentException("测量值数量与测试项定义不一致。");
        _editable = new();
        for (int i = 0; i < values.Count; i++) if (values[i] is { } value) _editable.Add(schema.Keys[i], value);
    }
    internal static MeasurementCollection OnDisk(MeasurementSchema schema, RawMeasurementStore store,
        long offset, int length, byte[]? presence, int count, int stdfRow = -1) =>
        new(schema, store, offset, length, presence, count, stdfRow);

    // PRRs can complete in a different order from PIRs. After the transpose the
    // matrix follows acquisition order, while exceptional text keeps its original offset.
    internal void SetStdfRow(int row) => _stdfRow = row;

    internal void WriteLocation(System.IO.BinaryWriter writer)
    {
        writer.Write(_offset);
        writer.Write(_length);
        writer.Write(_count);
        writer.Write(_presence != null);
        if (_presence != null) writer.Write(_presence);
    }

    internal static MeasurementCollection ReadLocation(System.IO.BinaryReader reader, MeasurementSchema schema, RawMeasurementStore store,
        int stdfRow = -1)
    {
        long offset = reader.ReadInt64();
        int length = reader.ReadInt32(), count = reader.ReadInt32();
        var mask = reader.ReadBoolean() ? reader.ReadBytes((schema.Keys.Length + 7) / 8) : null;
        return OnDisk(schema, store, offset, length, mask, count, stdfRow);
    }

    private bool Present(int i) => _presence == null || (_presence[i >> 3] & (1 << (i & 7))) != 0;
    internal bool PresentAt(int index)
    {
        if (_editable != null)
            return _schema != null && (uint)index < (uint)_schema.Keys.Length && _editable.ContainsKey(_schema.Keys[index]);
        return _presence == null || (_presence[index >> 3] & (1 << (index & 7))) != 0;
    }
    internal RawMeasurementStore.RawRow ReadRow(ref byte[]? reusableBuffer) =>
        _store!.Read(_offset, _length, _schema!.Keys.Length, _stdfRow, ref reusableBuffer).WithUnitFactors(_schema.UnitFactors);
    internal MeasurementCollection SelectKeys(Func<string, bool> include)
    {
        if (_store == null)
        {
            var selected = _editable!.Where(p => include(p.Key)).ToDictionary(p => p.Key, p => p.Value);
            return selected.Count == Count ? this : new(selected);
        }
        var presence = new byte[(_schema!.Keys.Length + 7) / 8];
        int count = 0;
        for (int i = 0; i < _schema.Keys.Length; i++)
            if (Present(i) && include(_schema.Keys[i]))
            { presence[i >> 3] |= (byte)(1 << (i & 7)); count++; }
        return count == Count ? this : OnDisk(_schema, _store, _offset, _length, presence, count, _stdfRow);
    }
    internal MeasurementCollection Remap(MeasurementSchema schema)
    {
        if (_store == null) throw new InvalidOperationException("原文尚未保存到快照。");
        if (schema.Keys.Length != _schema!.Keys.Length) throw new ArgumentException("测试项布局不一致。");
        return OnDisk(schema, _store, _offset, _length, _presence, _count, _stdfRow);
    }
    internal MeasurementSchema? Schema => _schema;
    public int Count => _editable?.Count ?? _count;
    public IEnumerable<string> Keys => _editable != null ? _editable.Keys : EnumerateOnDiskKeys();
    private IEnumerable<string> EnumerateOnDiskKeys()
    {
        var keys = _schema!.Keys;
        for (int i = 0; i < keys.Length; i++)
            if (Present(i)) yield return keys[i];
    }
    public IEnumerable<string> Values => Keys.Select(key => this[key]);
    public string this[string key]
    {
        get => TryGetValue(key, out var value) ? value : throw new KeyNotFoundException(key);
        set { MakeEditable(); _editable![key] = value; }
    }
    public bool ContainsKey(string key) => _editable != null ? _editable.ContainsKey(key) :
        _schema!.Indices.TryGetValue(key, out int i) && Present(i);
    internal double? ReadNumber(string key, bool readRow = false)
    {
        if (_editable != null)
            return _editable.TryGetValue(key, out string? text) && Services.DatasetService.TryValue(text, out double parsed) ? parsed : null;
        if (!_schema!.Indices.TryGetValue(key, out int index) || !Present(index)) return null;
        if (!readRow && _store!.StdfColumns is { } columns)
        {
            // Single-test filters read just one page, without reconstructing the entire chip.
            double value = columns.Get(index, _stdfRow) * (_schema.UnitFactors?[index] ?? 1);
            return double.IsFinite(value) ? value : null;
        }
        var row = _store!.Read(_offset, _length, _schema.Keys.Length, _stdfRow).WithUnitFactors(_schema.UnitFactors);
        if (row.IsNumeric(index)) return row.ReadNumeric(index);
        return Services.DatasetService.TryValue(row.RawTextSpan(index), out double number) ? number : null;
    }
    public bool TryGetText(string key, out ReadOnlySpan<char> value)
    {
        if (_editable != null)
        {
            bool found = _editable.TryGetValue(key, out var text); value = text.AsSpan(); return found;
        }
        if (_schema!.Indices.TryGetValue(key, out int i) && Present(i))
        { value = _store!.Read(_offset, _length, _schema.Keys.Length, _stdfRow).WithUnitFactors(_schema.UnitFactors).RawTextSpan(i); return true; }
        value = default; return false;
    }
    internal bool TryGetOriginalText(string key, out ReadOnlySpan<char> value)
    {
        if (_editable != null) { bool found = _editable.TryGetValue(key, out var text); value = text.AsSpan(); return found; }
        if (_schema!.Indices.TryGetValue(key, out int i) && Present(i))
        {
            // FT identities usually need only one or two test columns. Only invalid text needs the side stream.
            if (_store!.StdfColumns is { } columns)
            {
                double number = columns.Get(i, _stdfRow);
                if (!double.IsNegativeInfinity(number))
                { value = RawMeasurementStore.RawRow.StdfText(number); return true; }
            }
            value = _store.Read(_offset, _length, _schema.Keys.Length, _stdfRow).RawTextSpan(i);
            return true;
        }
        value = default; return false;
    }
    public bool TryGetValue(string key, out string value)
    {
        if (_editable != null) return _editable.TryGetValue(key, out value!);
        bool found = TryGetText(key, out var text); value = found ? text.ToString() : null!; return found;
    }
    public void Add(string key, string value) { MakeEditable(); _editable!.Add(key, value); }
    private void MakeEditable()
    {
        if (_editable != null) return;
        _editable = this.ToDictionary(p => p.Key, p => p.Value);
        _store = null; _schema = null; _presence = null;
    }
    public IEnumerator<KeyValuePair<string, string>> GetEnumerator()
    { foreach (string key in Keys) yield return new(key, this[key]); }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
