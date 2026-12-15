using System.IO;
using System.Text.Json;
using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Services;

// One immutable source. STDF stores its native R4 matrix once, followed by metadata,
// row offsets and masks. Text inputs retain both the original text and transposed doubles.
// The footer is written last so incomplete snapshots can be discarded before any data is exposed.
internal static class SsdSource
{
    // SDA_SRC3 includes the original row's nonblank-measurement flag.
    private const long Magic = 0x334352535F414453;
    private const int Footer = 4 * sizeof(long);

    internal static void Write(string path, CsvParseResult data, CancellationToken token)
    {
        if (data.Records.Count == 0 || data.Items.Count == 0 ||
            data.Items[0].Values.Storage is not { } columns || data.Records[0].Measurements.RawStore is not { } raw) return;
        long numeric = 0;
        SsdStorage.Publish(path, w =>
        {
            var stream = w.BaseStream;
            raw.CopyTo(stream);
            numeric = stream.Position;
            columns.CopyTo(stream);
            long metadata = stream.Position;
            w.Write(data.Records.Count);
            w.Write(columns.NativeStdf);
            w.Write(data.MultipleDeviceWafers);
            w.Write(data.SourceDescription); w.Write(data.ImportWarning);
            w.Write(data.SerialNumberNotice); w.Write(data.ReassignedSerialNumberCount);
            w.Write(data.RetestIdentitySignature); w.Write(data.RetestIdentityNotice); w.Write(data.MissingUuidCount);
            w.Write(JsonSerializer.Serialize(data.StdfMetadata));
            w.Write(data.Items.Count);
            foreach (var item in data.Items)
            {
                w.Write(JsonSerializer.Serialize(DatasetService.CloneItem(item)));
                w.Write(item.StdfChannel); w.Write(item.UnitMergeSlot);
                Optional(item.UnitMergeNumber); Optional(item.UnitMergeDisplayName);
                Optional(item.NonNumericLowLimitText); Optional(item.NonNumericHighLimitText);
            }
            var offsets = new long[data.Records.Count];
            Span<byte> idBytes = stackalloc byte[16];
            for (int i = 0; i < data.Records.Count; i++)
            {
                if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
                var r = data.Records[i];
                offsets[i] = stream.Position;
                w.Write(r.GeneratedId != Guid.Empty);
                if (r.GeneratedId != Guid.Empty) { r.GeneratedId.TryWriteBytes(idBytes); w.Write(idBytes); }
                else w.Write(r.Id);
                w.Write(r.SerialNumber); Optional(r.OriginalSerialNumber);
                w.Write(r.WaferId); w.Write(r.Site); w.Write(r.SBin); w.Write(r.HBin); w.Write(r.Result);
                w.Write(r.Product); w.Write(r.Program); w.Write(r.Lot);
                w.Write(r.X.HasValue); if (r.X is int x) w.Write(x);
                w.Write(r.Y.HasValue); if (r.Y is int y) w.Write(y);
                w.Write(r.StdfTestTime.HasValue); if (r.StdfTestTime is DateTime time) w.Write(time.ToBinary());
                w.Write(r.IsFtIdentity); w.Write(r.UseFtSerialIdentity);
                Optional(r.RetestUuid); w.Write(r.UuidTestNumbers); w.Write(r.UuidEncoding); w.Write(r.PreferCachedUuid);
                w.Write(r.HasNonblankMeasurements);
                r.Measurements.WriteLocation(w);
            }
            long index = stream.Position;
            foreach (long offset in offsets) w.Write(offset);
            foreach (var item in data.Items)
            {
                item.Values.SaveValidity(w);
                item.Errors.Write(w);
            }
            token.ThrowIfCancellationRequested();
            w.Write(numeric); w.Write(metadata); w.Write(index); w.Write(Magic);

            void Optional(string? s) { w.Write(s != null); if (s != null) w.Write(s); }
        }, snapshot =>
        {
            raw.UseSnapshot(snapshot);
            columns.UseSnapshot(snapshot, numeric);
        });
    }

    internal static CsvParseResult? Read(string path, int[]? positions, bool overrideWafer, CancellationToken token)
    {
        if (!File.Exists(path)) return null;
        using var input = SsdStorage.Open(path);
        if (input.Length < Footer) return null;
        using var r = new BinaryReader(input);
        input.Position = input.Length - Footer;
        long numeric = r.ReadInt64(), metadata = r.ReadInt64(), index = r.ReadInt64();
        if (r.ReadInt64() != Magic || numeric < 0 || metadata < numeric || index <= metadata || index >= input.Length - Footer)
            return null;
        input.Position = metadata;
        int count = r.ReadInt32();
        bool nativeStdf = r.ReadBoolean();
        if (r.ReadBoolean() && overrideWafer) return null; // keep the full multi-wafer validation path
        if (positions != null && positions[^1] >= count) throw new InvalidDataException("跨温记录位置已变化，请重新扫描。");
        var data = new CsvParseResult
        {
            SourceDescription = r.ReadString(), ImportWarning = r.ReadString(),
            SerialNumberNotice = r.ReadString(), ReassignedSerialNumberCount = r.ReadInt32(),
            RetestIdentitySignature = r.ReadString(), RetestIdentityNotice = r.ReadString(), MissingUuidCount = r.ReadInt32(),
            StdfMetadata = JsonSerializer.Deserialize<StdfFileMetadata>(r.ReadString()),
            Records = new(positions?.Length ?? count)
        };
        int width = r.ReadInt32();
        if (metadata - numeric != (long)count * width * (nativeStdf ? sizeof(float) : sizeof(double))) return null;
        for (int i = 0; i < width; i++)
        {
            var item = JsonSerializer.Deserialize<TestItemData>(r.ReadString())!;
            // Multiple temperature steps can project the same cached file. Give each
            // projection independent columns before building its positional schema.
            if (positions != null) item.Id = Guid.NewGuid().ToString("N");
            item.StdfChannel = r.ReadString(); item.UnitMergeSlot = r.ReadInt32();
            item.UnitMergeNumber = Optional(); item.UnitMergeDisplayName = Optional();
            item.NonNumericLowLimitText = Optional(); item.NonNumericHighLimitText = Optional();
            data.Items.Add(item);
        }
        long[]? offsets = null;
        if (positions != null)
        {
            offsets = new long[positions.Length];
            input.Position = index;
            for (int i = 0; i < positions.Length; i++)
            {
                if (i == 0 || positions[i] != positions[i - 1] + 1) input.Position = index + positions[i] * sizeof(long);
                offsets[i] = r.ReadInt64();
            }
        }
        var schema = new MeasurementSchema(data.Items.Select(item => item.Id));
        var strings = new SsdTextPool();
        var raw = new RawMeasurementStore(SsdStorage.Open(path));
        var columns = new SsdColumns(SsdStorage.Open(path), count, width, raw, numeric, nativeStdf);
        if (nativeStdf) raw.UseStdfColumns(columns);
        Span<byte> idBytes = stackalloc byte[16];
        for (int i = 0; i < (positions?.Length ?? count); i++)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            if (offsets != null && input.Position != offsets[i]) input.Position = offsets[i];
            bool generated = r.ReadBoolean();
            if (generated) input.ReadExactly(idBytes);
            data.Records.Add(new(generated ? new Guid(idBytes) : Guid.Empty, generated ? null : r.ReadString())
            {
                SerialNumber = r.ReadString(), OriginalSerialNumber = Optional(),
                WaferId = Shared(), Site = Shared(), SBin = Shared(), HBin = Shared(), Result = Shared(),
                Product = Shared(), Program = Shared(), Lot = Shared(),
                X = r.ReadBoolean() ? r.ReadInt32() : null, Y = r.ReadBoolean() ? r.ReadInt32() : null,
                StdfTestTime = r.ReadBoolean() ? DateTime.FromBinary(r.ReadInt64()) : null,
                IsFtIdentity = r.ReadBoolean(), UseFtSerialIdentity = r.ReadBoolean(),
                RetestUuid = Optional(), UuidTestNumbers = Shared(), UuidEncoding = r.ReadInt32(), PreferCachedUuid = r.ReadBoolean(),
                HasNonblankMeasurements = r.ReadBoolean(),
                Measurements = MeasurementCollection.ReadLocation(r, schema, raw, nativeStdf ? positions?[i] ?? i : -1)
            });
        }
        input.Position = index + (long)count * sizeof(long);
        for (int i = 0; i < width; i++)
        {
            token.ThrowIfCancellationRequested();
            var item = data.Items[i];
            item.Values.InitializeSsd(data.Records, item.Id, columns, i, positions);
            item.Values.LoadValidity(r, count, positions);
            item.Errors.Read(r, data.Records, count, positions);
        }
        data.DeviceRows = DatasetService.BuildDeviceRows(data.Records);
        if (positions != null)
            return new() { Items = data.Items, Records = data.Records, DeviceRows = data.DeviceRows, ProjectedRows = true };
        if (data.StdfMetadata != null) data.StdfWaferOrigins = StdfWaferMerge.ReadOrigins(data.StdfMetadata, data.Wafers);
        return data;

        string? Optional() => r.ReadBoolean() ? r.ReadString() : null;
        string Shared() => strings.Get(r.ReadString());
    }
}
