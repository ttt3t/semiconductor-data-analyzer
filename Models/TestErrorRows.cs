using System.Collections;
using System.IO;
using SemiconductorCsvAnalyzer.Services;

namespace SemiconductorCsvAnalyzer.Models;

// A blank/error-heavy test must not retain one object reference per invalid cell.
public sealed class TestErrorRows : IReadOnlyList<CsvRecord>
{
    private readonly List<CsvRecord> _items = new();
    private IReadOnlyList<CsvRecord>? _records;
    private SsdValidity? _mask;
    private int _count;
    public int Count => _records == null ? _items.Count : _count;
    public CsvRecord this[int index] => _records == null ? _items[index] :
        (uint)index < _count ? _records[_mask!.Row(index)] : throw new ArgumentOutOfRangeException(nameof(index));

    internal void Reset(IReadOnlyList<CsvRecord>? records)
    {
        _items.Clear(); _mask = null; _count = 0; _records = records;
    }

    internal void AddRow(int row, CsvRecord record)
    {
        if (_records == null) _items.Add(record);
        else (_mask ??= new SsdValidity(_records.Count, 0)).Mark(row);
    }

    internal void Complete() => _count = _mask?.Finish() ?? 0;

    internal void Write(BinaryWriter writer)
    {
        writer.Write(_mask != null);
        _mask?.Write(writer);
    }

    internal void Read(BinaryReader reader, IReadOnlyList<CsvRecord> records, int sourceCount, int[]? positions)
    {
        Reset(records);
        if (reader.ReadBoolean()) _mask = SsdValidity.Read(reader, sourceCount, positions);
        Complete();
    }

    public IEnumerator<CsvRecord> GetEnumerator()
    {
        if (_records == null) return _items.GetEnumerator();
        return Enumerable.Range(0, _count).Select(i => this[i]).GetEnumerator();
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
