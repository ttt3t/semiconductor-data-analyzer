namespace SemiconductorCsvAnalyzer.Models;

// Raw measurements retain blanks and invalid text without entering numeric statistics.
public sealed class CsvRecord
{
    public string Product { get; set; } = "";
    public string Program { get; set; } = "";
    public string Lot { get; set; } = "";
    public DateTime? StdfTestTime { get; set; }
    // Keep generated acquisition IDs binary until a consumer actually needs text.
    // Integrated files may supply arbitrary case-sensitive IDs, which remain verbatim.
    private string? _id;
    internal Guid GeneratedId { get; private set; }
    public CsvRecord() => GeneratedId = Guid.NewGuid();
    internal CsvRecord(Guid generatedId, string? id) { GeneratedId = generatedId; _id = id; }
    public string Id
    {
        get => _id ??= GeneratedId.ToString("N");
        set { GeneratedId = Guid.Empty; _id = value; }
    }
    public string WaferId { get; set; } = "";
    public string SerialNumber { get; set; } = "";
    // Display/run serials may be reassigned; physical no-XY retest identity must not change.
    // Null means the source serial has never been replaced, while empty means it was absent.
    public string? OriginalSerialNumber { get; set; }
    public string ChipSerialNumber => OriginalSerialNumber ?? SerialNumber;
    // Keep derived UUID metadata when switching back to CP; never overwrite the source SN.
    public bool IsFtIdentity { get; set; }
    internal bool UseFtSerialIdentity { get; set; }
    public string? RetestUuid { get; set; }
    public string UuidTestNumbers { get; set; } = "";
    // 0: legacy concatenation; 1: escaped, field-delimited UUID (single fields remain raw).
    public int UuidEncoding { get; set; }
    // Extended integrated exports contain normalized measurements and retain the original verified UUID separately.
    internal bool PreferCachedUuid { get; set; }
    public int? X { get; set; }
    public int? Y { get; set; }
    public string Site { get; set; } = "";
    // Legacy integrated-CSV payload only; never used for classification or filtering.
    public string Result { get; set; } = "";
    public string SBin { get; set; } = "";
    public string HBin { get; set; } = "";
    private MeasurementCollection? _measurements;
    public MeasurementCollection Measurements { get => _measurements ??= new(); set => _measurements = value; }
    // A yield-only read retains UUID fields, but still distinguishes an empty row
    // from a row with measurements in columns outside that projection.
    internal bool HasNonblankMeasurements { get; set; }
}
