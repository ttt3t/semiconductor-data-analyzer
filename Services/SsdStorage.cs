using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Services;

// Pool repeated labels within one source, without retaining every unique value in a high-cardinality column.
internal sealed class SsdTextPool
{
    private readonly HashSet<string> _strings = new(StringComparer.Ordinal);
    internal string Get(string value)
    {
        if (_strings.TryGetValue(value, out var previous)) return previous;
        if (_strings.Count < 8192) _strings.Add(value);
        return value;
    }
}

// Machine-local preferences must never travel with product INIs or registration files.
internal sealed record SsdStorage(bool Enabled = false, int BudgetMiB = 512, string Folder = "")
{
    private static string SettingsPath => Path.Combine(AppSettings.UserDirectory, "storage.json");
    private static SsdStorage _current = Load();
    internal static SsdStorage Current => Volatile.Read(ref _current);
    internal string Root => Path.Combine(Folder.Length == 0 ? AppSettings.UserDirectory : Folder, "SDA-Cache-v1");
    internal const long DiskLimit = 2L * 1024 * 1024 * 1024;
    internal long PageBudget => BudgetMiB * 1024L * 1024 / 2;
    internal int Workers(int records) => Math.Clamp((int)(BudgetMiB * 262144L / Math.Max(1L, records * 16L)), 1, 4);

    private static SsdStorage Load()
    {
        if (!File.Exists(SettingsPath)) return new();
        try
        {
            var settings = JsonSerializer.Deserialize<SsdStorage>(File.ReadAllText(SettingsPath));
            return settings is { BudgetMiB: 256 or 512 or 1024, Folder: not null } ? settings : new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    // The two desktop shortcuts can start independent processes. Refresh once per top-level
    // operation so a switch in either window applies to the other one's next import.
    internal static SsdStorage Refresh()
    {
        var saved = Load();
        if (saved != Current)
        {
            Volatile.Write(ref _current, saved);
            SsdColumns.Trim();
        }
        return saved;
    }

    internal void Save()
    {
        var settings = this with { Folder = Folder.Trim().Length == 0 ? "" : Path.GetFullPath(Folder.Trim()) };
        if (settings.Enabled)
        {
            using var check = settings.Temporary("check");
            settings.TrimDisk();
        }
        AtomicFile.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings));
        Volatile.Write(ref _current, settings);
        SsdColumns.Trim();
    }

    // Never include open work files, unfinished publications, or user files in either cleanup path.
    internal IEnumerable<FileInfo> CachedFiles()
    {
        var directory = new DirectoryInfo(Root);
        if (!directory.Exists) yield break;
        foreach (var file in directory.EnumerateFiles("*.sdacache"))
            if (System.Text.RegularExpressions.Regex.IsMatch(file.Name, @"^(source|identity|summary)-[0-9A-F]{64}\.sdacache$"))
                yield return file;
    }

    // One directory scan per import or calculation, including cancelled multi-file batches.
    internal readonly struct CacheBatch(SsdStorage storage) : IDisposable
    {
        public void Dispose() => storage.TrimDisk();
    }

    internal void TrimDisk(long limit = DiskLimit)
    {
        if (!Enabled) return;
        try
        {
            var files = new List<FileInfo>();
            long total = 0;
            foreach (var file in CachedFiles())
            {
                total += file.Length;
                // Discard obsolete summaries and oversized snapshots before evicting reusable data.
                if (file.Length > limit || file.Name.StartsWith("summary-", StringComparison.Ordinal))
                    Remove(file);
                else files.Add(file);
            }
            if (total <= limit) return;
            foreach (var file in files.OrderBy(f => f.LastWriteTimeUtc))
            {
                Remove(file);
                if (total <= limit) break;
            }

            void Remove(FileInfo file)
            {
                long bytes = file.Length;
                try
                {
                    File.Delete(file.FullName);
                    total -= bytes;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { /* A locked cache can be retried after the next batch. */ }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { /* Optional maintenance must not invalidate a successful import. */ }
    }

    internal FileStream Temporary(string type)
    {
        Directory.CreateDirectory(Root);
        return new FileStream(Path.Combine(Root, $"{Guid.NewGuid():N}.{type}"), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.Read, 65536, FileOptions.DeleteOnClose | FileOptions.SequentialScan);
    }

    internal static void Copy(Stream input, Stream output)
    {
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(262144);
        try
        {
            int read;
            while ((read = input.Read(buffer)) > 0)
            {
                AnalysisOperation.CheckCancellation();
                output.Write(buffer, 0, read);
            }
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }

    internal string SourcePath(string type, FileStream source, AnalyzerConfig c, StdfImportMode mode,
        string? member, string? sheet) => CachePath(type, 3, source.Name, source.Length,
            File.GetLastWriteTimeUtc(source.SafeFileHandle), mode, member, sheet,
            c.EncodingName, c.Delimiter, c.HasQuotedFields, c.TestItemRow, c.TestItemRows, c.TestItemColumns,
            c.SkipRepeatedHeaders, c.LowLimitRow, c.HighLimitRow, c.UnitRow, c.TestNumberRow, c.SBinRow, c.HBinRow,
            c.DataStartRow, c.TestItemStartColumn, c.SerialNumberColumn, c.XColumn, c.YColumn, c.SiteColumn,
            c.WaferColumn, c.SBinColumn, c.HBinColumn, c.ProductColumn, c.ProgramColumn, c.LotColumn,
            c.Product, c.Program, c.Lot, c.TestMode, c.UuidTestNumbers, c.MissingTokens, c.NotApplicableTokens);

    private string CachePath(string type, params object?[] definition)
    {
        Directory.CreateDirectory(Root);
        string hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(definition)));
        return Path.Combine(Root, $"{type}-{hash}.sdacache");
    }

    // Readers of existing immutable files keep their handle even after a new snapshot replaces the path.
    internal static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.Read | FileShare.Delete, 65536, FileOptions.SequentialScan);

    internal static void Publish(string path, Action<BinaryWriter> write, Action<string>? openSnapshot = null)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, FileOptions.SequentialScan))
            using (var writer = new BinaryWriter(output, Encoding.UTF8))
                write(writer);
            AnalysisOperation.CheckCancellation();
            // Open this exact snapshot before it becomes eligible for replacement or disk eviction.
            openSnapshot?.Invoke(temp);
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
