using System.IO;
using System.Text.Json;
using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Services;

// The identity projection is independent of registration overrides, retest preferences and bin rules.
internal readonly record struct SsdIdentity(int Row, string Wafer, string Serial, string Site, string? Uuid,
    int? X, int? Y, string HBin, string SBin, DateTime? Time)
{
    internal void Write(BinaryWriter w)
    {
        w.Write(Row); WriteFields(w);
    }

    internal void WriteFields(BinaryWriter w)
    {
        w.Write(Wafer); w.Write(Serial); w.Write(Site);
        w.Write(Uuid != null); if (Uuid != null) w.Write(Uuid);
        w.Write(X.HasValue); if (X is int x) w.Write(x);
        w.Write(Y.HasValue); if (Y is int y) w.Write(y);
        w.Write(HBin); w.Write(SBin);
        w.Write(Time.HasValue); if (Time is DateTime time) w.Write(time.ToBinary());
    }

    internal static SsdIdentity Read(BinaryReader r) => ReadFields(r, r.ReadInt32());

    internal static SsdIdentity ReadFields(BinaryReader r, int row) => new(row, r.ReadString(), r.ReadString(), r.ReadString(),
        r.ReadBoolean() ? r.ReadString() : null, r.ReadBoolean() ? r.ReadInt32() : null, r.ReadBoolean() ? r.ReadInt32() : null,
        r.ReadString(), r.ReadString(), r.ReadBoolean() ? DateTime.FromBinary(r.ReadInt64()) : null);

    internal static SsdIdentity From(CsvRecord record, int row) => new(row, record.WaferId, record.ChipSerialNumber,
        record.Site, record.RetestUuid, record.X, record.Y, record.HBin.Trim(), record.SBin.Trim(), record.StdfTestTime);

    internal DatasetService.ChipIdKind IdentityKind(string kind, bool bySerial)
    {
        if (kind == "CP") return X.HasValue && Y.HasValue ? DatasetService.ChipIdKind.Coordinates : DatasetService.ChipIdKind.Record;
        if (bySerial) return string.IsNullOrWhiteSpace(Serial) ? DatasetService.ChipIdKind.Record : DatasetService.ChipIdKind.Serial;
        return string.IsNullOrWhiteSpace(Uuid) ? DatasetService.ChipIdKind.Record : DatasetService.ChipIdKind.Uuid;
    }

    internal sealed record Source(FileStream Stream, ManagedDataFile File, ProductTestStage Stage, int Count,
        HBinClassifier Classifier, StdfFileMetadata? Metadata, bool BySerial);

    internal static Source Prepare(ManagedDataFile file, ProductTestStage stage, AnalyzerConfig config, ManagedFileResult state)
    {
        const long magic = 0x325444495F414453;
        bool bySerial = config.UuidTestNumbers.Count == 0;
        using var input = SourceFileReader.Open(file.FilePath);
        var stamp = new SourceFileStamp(input);
        _ = input.ReadByte();
        string path = AnalysisOperation.Storage.SourcePath("identity", input, config, file.StdfMode, file.ArchiveEntry, file.Worksheet);
        if (File.Exists(path) && TryRead() is { } hit) return hit;
        SsdStorage.Publish(path, w =>
        {
            int row = 0, count = 0, missing = 0;
            string? first = null;
            bool multiple = false, empty = false;
            void Emit(CsvRecord record)
            {
                int position = row++;
                if (ProductYieldService.Blank(record)) return;
                first ??= record.WaferId;
                multiple |= first != record.WaferId;
                empty |= string.IsNullOrWhiteSpace(record.WaferId);
                var identity = From(record, position);
                if (identity.IdentityKind(stage.Kind, bySerial) == DatasetService.ChipIdKind.Record) missing++;
                identity.Write(w);
                count++;
            }
            var data = DataFileService.ReadForYield(file.FilePath, config, AnalysisOperation.Token, file.StdfMode,
                file.ArchiveEntry, file.Worksheet, Emit);
            // STDF parts may finish out of order. The parser restores PIR order before assigning positions.
            foreach (var record in data.Records)
            {
                AnalysisOperation.CheckCancellation();
                Emit(record);
            }
            long end = w.BaseStream.Position;
            w.Write(count); w.Write(missing); w.Write(multiple); w.Write(empty);
            w.Write(data.ImportWarning); w.Write(JsonSerializer.Serialize(data.StdfMetadata));
            w.Write(end); w.Write(magic);
            stamp.Validate(input);
        });
        return TryRead() ?? throw new InvalidDataException("无法读取 SSD 身份缓存。");

        Source? TryRead()
        {
            using var stream = SsdStorage.Open(path);
            if (stream.Length < 16) return null;
            stream.Position = stream.Length - 16;
            using var r = new BinaryReader(stream);
            long end = r.ReadInt64();
            if (r.ReadInt64() != magic || end < 0 || end >= stream.Length - 16) return null;
            stream.Position = end;
            int count = r.ReadInt32(), missing = r.ReadInt32();
            bool multiple = r.ReadBoolean(), empty = r.ReadBoolean();
            state.Warning = r.ReadString();
            var metadata = JsonSerializer.Deserialize<StdfFileMetadata>(r.ReadString());
            stamp.Validate(input);
            if (stage.Kind == "CP" && file.WaferOverride.Length > 0 && multiple)
                throw new InvalidDataException("含多个晶圆的文件不能整体指定为一个晶圆，请清空晶圆覆盖值并配置 Wafer 列。");
            if (stage.Kind == "CP" && file.WaferOverride.Length == 0 && empty)
                throw new InvalidDataException("CP 数据缺少晶圆名称，请在登记时指定真实晶圆号。");
            state.Records = count;
            state.MissingIdentity = missing;
            // Partitioning starts only after the last file is validated. Keep this snapshot available
            // even if another window trims the cache meanwhile, without reserving a buffer per file.
            var classifier = new HBinClassifier(config);
            var snapshot = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1, FileOptions.SequentialScan);
            return new(snapshot, file, stage, count, classifier, metadata, bySerial);
        }
    }
}
