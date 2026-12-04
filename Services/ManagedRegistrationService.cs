using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Services;

internal static class ManagedRegistrationService
{
    internal static (ManagedDataFile File, bool Added) Register(ManagedProduct product, ManagedDataFile candidate)
    {
        var existing = product.Files.FirstOrDefault(file => SameSource(file, candidate));
        if (existing != null) return (existing, false);
        product.Files.Add(candidate);
        return (candidate, true);
    }

    internal static bool SameSource(ManagedDataFile file, ManagedDataFile candidate) =>
        string.Equals(file.FilePath, candidate.FilePath, OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
        file.ArchiveEntry == candidate.ArchiveEntry && file.Worksheet == candidate.Worksheet &&
        file.StageId == candidate.StageId && file.Lot == candidate.Lot && file.WaferOverride == candidate.WaferOverride;

    internal static void ApplyStdfMetadata(ManagedDataFile file, StdfFileMetadata metadata,
        bool useLot, bool useWafer, bool useTime)
    {
        if (useLot && metadata.LotId.Length > 0) file.Lot = metadata.LotId;
        if (useWafer)
        {
            string[] wafers = metadata.WaferIds;
            if (wafers.Length == 1 && metadata.Wafers.All(wafer => wafer.WaferId.Length > 0)) file.WaferOverride = wafers[0];
            else if (metadata.Wafers.Count > 1) file.WaferOverride = "";
        }
        if (useTime && metadata.TestTime is DateTime time)
        {
            file.TestTime = file.DetectedStdfTestTime = time;
            file.UseStdfTestTime = true;
        }
    }
}
