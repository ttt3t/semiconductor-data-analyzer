using System.IO;
using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Services;

public static partial class ProductYieldService
{
    private sealed class WaferBounds
    {
        private double _left = double.PositiveInfinity, _right = double.NegativeInfinity;
        private double _bottom = double.PositiveInfinity, _top = double.NegativeInfinity;
        internal double X => (_left + _right) / 2;
        internal double Y => (_bottom + _top) / 2;
        internal double Radius { get; private set; }
        internal void Include(int x, int y)
        {
            _left = Math.Min(_left, x); _right = Math.Max(_right, x);
            _bottom = Math.Min(_bottom, y); _top = Math.Max(_top, y);
        }
        internal void Measure(double x, double y) =>
            Radius = Math.Max(Radius, Math.Sqrt((x - X) * (x - X) + (y - Y) * (y - Y)));
    }

    // Partition only after every file has completed validation. Equal full keys always land in one
    // partition; registration and physical row order within a partition are preserved.
    private sealed class SsdBatches(ManagedProduct product, bool locateRows) : IDisposable
    {
        public void Dispose()
        {
            foreach (var source in Files) source.Stream.Dispose();
            AnalysisOperation.Storage.TrimDisk();
        }

        internal readonly List<SsdIdentity.Source> Files = new();
        internal readonly Dictionary<(string Lot, string Wafer), WaferBounds> Bounds = new();
        internal int Partition { get; private set; }
        internal readonly Dictionary<DeviceKey, long> Order = new();
        internal readonly Dictionary<(string Kind, string Lot, string Wafer), int> Scopes = new();

        internal IEnumerable<Dictionary<DeviceKey, Dictionary<string, Observation>>> Read(SourceIndex sources)
        {
            var storage = AnalysisOperation.Storage;
            long rows = Files.Sum(f => (long)f.Count);
            int size = storage.BudgetMiB * 64;
            int count = (int)Math.Clamp((rows + size - 1) / size, 1, 256);
            var parts = new BinaryWriter[count];
            var points = new Dictionary<(string Lot, string Wafer), int>();
            using var coordinates = locateRows ? null : new BinaryWriter(storage.Temporary("xy"));
            try
            {
                for (int i = 0; i < count; i++) parts[i] = new BinaryWriter(storage.Temporary("part"));
                for (int index = 0; index < Files.Count; index++)
                {
                    var source = Files[index];
                    var (file, stage) = (source.File, source.Stage);
                    string lot = file.Lot.Trim();
                    bool fromStdf = file.UseStdfTestTime && file.TestTime == file.DetectedStdfTestTime;
                    var times = new Dictionary<string, DateTime?>();
                    var links = new HashSet<SourceScope>();
                    using var reader = new BinaryReader(new BufferedStream(source.Stream, 65536));
                    for (int i = 0; i < source.Count; i++)
                    {
                        if ((i & 1023) == 0) AnalysisOperation.CheckCancellation();
                        var row = SsdIdentity.Read(reader);
                        string wafer = stage.Kind == "FT" ? "" : file.WaferOverride.Length > 0 ? file.WaferOverride : row.Wafer;
                        var key = DeviceKey.From(stage.Kind, lot, wafer, file.Id, row, source.BySerial);
                        Scopes.TryAdd((stage.Kind, lot, wafer), Scopes.Count);
                        DateTime? time = file.TestTime;
                        if (fromStdf)
                        {
                            if (!times.TryGetValue(row.Wafer, out var fallback))
                                times[row.Wafer] = fallback = source.Metadata?.TimeForWafer(row.Wafer) ?? file.TestTime;
                            time = row.Time ?? fallback;
                        }
                        if (!locateRows)
                        {
                            links.Add(new(stage.Kind, lot, wafer, stage.Id, sources.Period(time)));
                            if (stage.Kind == "CP" && row.X is int x && row.Y is int y)
                            {
                                var scope = (lot, wafer);
                                if (!points.TryGetValue(scope, out int id))
                                {
                                    points.Add(scope, id = points.Count);
                                    Bounds.Add(scope, new());
                                }
                                Bounds[scope].Include(x, y);
                                coordinates!.Write(id); coordinates.Write(x); coordinates.Write(y);
                            }
                        }
                        var part = parts[(int)((uint)key.GetHashCode() % count)];
                        part.Write(index); part.Write(wafer);
                        if (locateRows) (row with { Time = time }).Write(part);
                        else
                        {
                            part.Write((byte)key.IdKind);
                            if (key.IdKind == DatasetService.ChipIdKind.Coordinates) { part.Write(key.X); part.Write(key.Y); }
                            else part.Write(key.Id!);
                            part.Write(row.HBin); part.Write(row.SBin);
                            part.Write(time.HasValue); if (time is DateTime t) part.Write(t.ToBinary());
                        }
                    }
                    foreach (var link in links) sources.Add(link, file.Id);
                }
                if (coordinates != null && points.Count > 0)
                {
                    var bounds = new WaferBounds[points.Count];
                    foreach (var (key, position) in points) bounds[position] = Bounds[key];
                    long end = coordinates.BaseStream.Position;
                    coordinates.BaseStream.Position = 0;
                    using var input = new BinaryReader(coordinates.BaseStream, System.Text.Encoding.UTF8, leaveOpen: true);
                    while (input.BaseStream.Position < end)
                    {
                        AnalysisOperation.CheckCancellation();
                        bounds[input.ReadInt32()].Measure(input.ReadInt32(), input.ReadInt32());
                    }
                }
                var devices = new Dictionary<DeviceKey, Dictionary<string, Observation>>();
                var labels = new SsdTextPool();
                for (Partition = 0; Partition < parts.Length; Partition++)
                {
                    var part = parts[Partition];
                    devices.Clear();
                    Order.Clear();
                    long end = part.BaseStream.Position;
                    part.BaseStream.Position = 0;
                    using var r = new BinaryReader(part.BaseStream, System.Text.Encoding.UTF8, leaveOpen: true);
                    while (r.BaseStream.Position < end)
                    {
                        AnalysisOperation.CheckCancellation();
                        int index = r.ReadInt32();
                        var source = Files[index];
                        string kind = source.Stage.Kind, lot = source.File.Lot.Trim(), wafer = labels.Get(r.ReadString());
                        DeviceKey key;
                        Observation observation;
                        if (locateRows)
                        {
                            var row = SsdIdentity.Read(r);
                            key = DeviceKey.From(kind, lot, wafer, source.File.Id, row, source.BySerial);
                            Order.TryAdd(key, ((long)index << 32) | (uint)row.Row);
                            observation = key.Known ? new TemperatureReading(row.HBin, row.SBin, source.Classifier.Classify(row.HBin),
                                row.Time, source.File.Id, row.Row, row.Serial, row.Site, row.Wafer, row.X, row.Y, row.Uuid)
                                : new Observation(false, row.HBin, row.SBin, source.Classifier.Classify(row.HBin), row.Time);
                        }
                        else
                        {
                            var idKind = (DatasetService.ChipIdKind)r.ReadByte();
                            key = idKind == DatasetService.ChipIdKind.Coordinates
                                ? new(kind, lot, wafer, idKind, null, r.ReadInt32(), r.ReadInt32())
                                : new(kind, lot, wafer, idKind, r.ReadString());
                            string hbin = labels.Get(r.ReadString()), sbin = labels.Get(r.ReadString());
                            observation = new(key.Known, hbin, sbin, source.Classifier.Classify(hbin),
                                r.ReadBoolean() ? DateTime.FromBinary(r.ReadInt64()) : null);
                        }
                        RecordObservation(product, devices, key, source.Stage.Id, observation);
                    }
                    if (devices.Count > 0) yield return devices;
                }
            }
            finally { foreach (var part in parts) part?.Dispose(); }
        }
    }

    private static void CombinePartitions(ManagementSnapshot snapshot, SsdBatches batches)
    {
        List<ManagedYieldRow> Yields(List<ManagedYieldRow> rows) =>
            rows.GroupBy(r => (r.Kind, r.Lot, r.Wafer, r.StageId, r.Period)).Select(g =>
            {
                var row = g.First();
                foreach (var r in g.Skip(1))
                {
                    row.Total += r.Total; row.Good += r.Good; row.Pass += r.Pass; row.PartialPass += r.PartialPass;
                    row.Pending += r.Pending; row.Failed += r.Failed; row.MissingTemperature += r.MissingTemperature;
                    row.MissingIdentity += r.MissingIdentity; row.SourceFileIds.UnionWith(r.SourceFileIds);
                }
                return row;
            }).OrderBy(r => batches.Scopes[(r.Kind, r.Lot, r.Wafer)]).ToList();

        static List<ManagedCategoryCount> Categories(List<ManagedCategoryCount> rows)
        {
            // An uncategorized bin can first appear in a later partition. Its denominator includes every valid SBin.
            var totals = rows.GroupBy(r => (r.Kind, r.Lot, r.Wafer, r.StageId, r.Period))
                .ToDictionary(g => g.Key, g => g.Sum(r => r.Count));
            return rows.GroupBy(r => (r.Kind, r.Lot, r.Wafer, r.StageId, r.Period, r.Category)).Select(g =>
            {
                var r = g.First();
                r.Count = g.Sum(x => x.Count);
                r.Total = totals[(r.Kind, r.Lot, r.Wafer, r.StageId, r.Period)];
                return r;
            }).ToList();
        }

        snapshot.Yields = Yields(snapshot.Yields);
        snapshot.MonthlyYields = Yields(snapshot.MonthlyYields);
        snapshot.Categories = Categories(snapshot.Categories);
        snapshot.MonthlyCategories = Categories(snapshot.MonthlyCategories);
        snapshot.StageBins = snapshot.StageBins.GroupBy(r => r with { Count = 0 })
            .Select(g => g.Key with { Count = g.Sum(r => r.Count) }).ToList();
        snapshot.CombinedBins = snapshot.CombinedBins.GroupBy(r => r with { Count = 0 })
            .Select(g => g.Key with { Count = g.Sum(r => r.Count) }).ToList();
        snapshot.FailBins = snapshot.FailBins.GroupBy(r => (r.Kind, r.Lot, r.Wafer, r.StageId, r.Period, r.BinType, r.Bin, r.Description))
            .Select(g => { var r = g.First(); r.Count = g.Sum(x => x.Count); return r; }).ToList();
        snapshot.Radial = snapshot.Radial.GroupBy(r => (r.Lot, r.Wafer, r.StageId, r.Region)).Select(g =>
        {
            var r = g.First();
            r.Total = g.Sum(x => x.Total); r.Good = g.Sum(x => x.Good);
            return r;
        }).ToList();
    }
}
