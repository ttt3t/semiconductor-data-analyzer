using System.Collections;
using System.IO;

namespace SemiconductorCsvAnalyzer.Services;

internal interface ITemperaturePositions
{
    IEnumerable<(string FileId, int Row)> Positions(int step);
}

// Only the position of a chip and its preview filter stay in RAM. All groups share one session file.
internal sealed class SsdChips(BinaryWriter output, int steps, string[] fileIds) :
    IReadOnlyCollection<TemperatureChip>, ITemperaturePositions
{
    private readonly record struct Entry(long Order, long Offset, int Length, int Partition, string Wafer);
    private readonly List<Entry> _rows = new();
    private readonly Dictionary<string, int> _wafers = new();
    public int Count => _rows.Count;
    internal IEnumerable<string> Wafers => _wafers.Keys;

    internal void Add(string lot, string wafer, TemperatureReading?[] readings, long order, int partition,
        Dictionary<string, int> fileNumbers)
    {
        long start = output.BaseStream.Position;
        // The fixed-size prefix lets a single-step extraction skip all per-temperature text.
        foreach (var reading in readings)
        {
            output.Write(reading == null ? -1 : fileNumbers[reading.FileId]);
            output.Write(reading?.Row ?? -1);
        }
        output.Write(lot);
        foreach (var r in readings)
        {
            if (r == null) continue;
            output.Write((byte)r.Disposition);
            new SsdIdentity(r.Row, r.Wafer, r.Serial, r.Site, r.Uuid, r.X, r.Y, r.HBin, r.SBin, r.TestTime).WriteFields(output);
        }
        _wafers[wafer] = _wafers.GetValueOrDefault(wafer) + 1;
        _rows.Add(new(order, start, checked((int)(output.BaseStream.Position - start)), partition, wafer));
    }

    internal void Finish() => _rows.Sort((a, b) => a.Order.CompareTo(b.Order));
    internal IReadOnlyCollection<TemperatureChip> ForWafer(string wafer) => new Filter(this, wafer, _wafers.GetValueOrDefault(wafer));

    private sealed class Filter(SsdChips all, string wafer, int count) : IReadOnlyCollection<TemperatureChip>, ITemperaturePositions
    {
        public int Count => count;
        public IEnumerable<(string FileId, int Row)> Positions(int step) => all.ReadPositions(step, wafer);
        public IEnumerator<TemperatureChip> GetEnumerator() => all.Read(wafer).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public IEnumerator<TemperatureChip> GetEnumerator() => Read(null).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public IEnumerable<(string FileId, int Row)> Positions(int step) => ReadPositions(step, null);

    private IEnumerable<(string FileId, int Row)> ReadPositions(int step, string? wafer)
    {
        foreach (var (_, input) in ReadEntries(wafer))
        {
            input.BaseStream.Position = step * 2 * sizeof(int);
            int file = input.ReadInt32();
            if (file >= 0) yield return (fileIds[file], input.ReadInt32());
        }
    }

    private IEnumerable<TemperatureChip> Read(string? wafer)
    {
        var locations = new (int File, int Row)[steps];
        foreach (var (name, input) in ReadEntries(wafer))
        {
            for (int i = 0; i < steps; i++) locations[i] = (input.ReadInt32(), input.ReadInt32());
            string lot = input.ReadString();
            var readings = new TemperatureReading?[steps];
            for (int i = 0; i < steps; i++)
            {
                var (file, row) = locations[i];
                if (file < 0) continue;
                var disposition = (OriginalDisposition)input.ReadByte();
                var t = SsdIdentity.ReadFields(input, row);
                readings[i] = new(t.HBin, t.SBin, disposition, t.Time, fileIds[file], row, t.Serial, t.Site, t.Wafer, t.X, t.Y, t.Uuid);
            }
            yield return new(lot, name, readings);
        }
    }

    private IEnumerable<(string Wafer, BinaryReader Reader)> ReadEntries(string? wafer)
    {
        var file = (FileStream)output.BaseStream;
        // The restored display order interleaves partitions. Within each partition offsets
        // increase, so one small sequential read buffer can serve many successive chips.
        var pages = new Dictionary<int, (long Offset, int Size, byte[] Bytes)>();
        using var buffer = new MemoryStream(1024);
        using var r = new BinaryReader(buffer);
        foreach (var entry in _rows)
        {
            if (wafer != null && entry.Wafer != wafer) continue;
            AnalysisOperation.CheckCancellation();
            buffer.SetLength(entry.Length);
            if (!pages.TryGetValue(entry.Partition, out var page) || entry.Offset + entry.Length > page.Offset + page.Size)
            {
                var bytes = page.Bytes;
                if (bytes == null || bytes.Length < entry.Length) bytes = new byte[Math.Max(16384, entry.Length)];
                int size = 0;
                while (size < entry.Length)
                {
                    int n = RandomAccess.Read(file.SafeFileHandle, bytes.AsSpan(size), entry.Offset + size);
                    if (n == 0) throw new EndOfStreamException("跨温索引不完整，请重新扫描。");
                    size += n;
                }
                pages[entry.Partition] = page = (entry.Offset, size, bytes);
            }
            Buffer.BlockCopy(page.Bytes, (int)(entry.Offset - page.Offset), buffer.GetBuffer(), 0, entry.Length);
            buffer.Position = 0;
            yield return (entry.Wafer, r);
        }
    }
}
