using System.Collections;
using System.IO;

namespace SemiconductorCsvAnalyzer.Services;

// Only the position of a chip and its preview filter stay in RAM. All groups share one session file.
internal sealed class SsdChips(BinaryWriter output, int steps) : IReadOnlyCollection<TemperatureChip>
{
    private readonly record struct Entry(long Order, long Offset, int Length, int Partition, string Wafer);
    private readonly List<Entry> _rows = new();
    private readonly Dictionary<string, int> _wafers = new();
    public int Count => _rows.Count;
    internal IEnumerable<string> Wafers => _wafers.Keys;

    internal void Add(TemperatureChip chip, long order, int partition)
    {
        long start = output.BaseStream.Position;
        output.Write(chip.Lot);
        foreach (var r in chip.Readings)
        {
            output.Write(r != null);
            if (r == null) continue;
            output.Write(r.FileId);
            output.Write((byte)r.Disposition);
            new SsdIdentity(r.Row, r.Wafer, r.Serial, r.Site, r.Uuid, r.X, r.Y, r.HBin, r.SBin, r.TestTime).Write(output);
        }
        _wafers[chip.Wafer] = _wafers.GetValueOrDefault(chip.Wafer) + 1;
        _rows.Add(new(order, start, checked((int)(output.BaseStream.Position - start)), partition, chip.Wafer));
    }

    internal void Finish() => _rows.Sort((a, b) => a.Order.CompareTo(b.Order));
    internal IReadOnlyCollection<TemperatureChip> ForWafer(string wafer) => new Filter(this, wafer, _wafers.GetValueOrDefault(wafer));

    private sealed class Filter(SsdChips all, string wafer, int count) : IReadOnlyCollection<TemperatureChip>
    {
        public int Count => count;
        public IEnumerator<TemperatureChip> GetEnumerator() => all.Read(wafer).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public IEnumerator<TemperatureChip> GetEnumerator() => Read(null).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private IEnumerable<TemperatureChip> Read(string? wafer)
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
            string lot = r.ReadString();
            var readings = new TemperatureReading?[steps];
            for (int i = 0; i < steps; i++)
            {
                if (!r.ReadBoolean()) continue;
                string fileId = r.ReadString();
                var disposition = (OriginalDisposition)r.ReadByte();
                var t = SsdIdentity.Read(r);
                readings[i] = new(t.HBin, t.SBin, disposition, t.Time, fileId, t.Row, t.Serial, t.Site, t.Wafer, t.X, t.Y, t.Uuid);
            }
            yield return new(lot, entry.Wafer, readings);
        }
    }
}
