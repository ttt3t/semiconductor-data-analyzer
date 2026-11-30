using System.Formats.Tar;
using System.IO;
using System.IO.Compression;

namespace SemiconductorCsvAnalyzer.Services;

internal static class TarImportService
{
    internal static CsvImportSource[] Entries(string path, CancellationToken token)
    {
        var sources = new List<CsvImportSource>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        Scan(path, token, entry =>
        {
            if (!IsDataFile(entry)) return;
            if (!names.Add(entry.Name)) throw new InvalidDataException($"TAR 内存在重名路径，无法唯一选择：{entry.Name}");
            sources.Add(new(path, ArchiveEntry: entry.Name));
        });
        if (sources.Count == 0) throw ImportContainerService.NoDataMembers(path);
        return sources.ToArray();
    }

    internal static Dictionary<string, ImportTemporaryFile> Extract(string path, IEnumerable<string> entryNames, CancellationToken token)
    {
        var requested = entryNames.ToHashSet(StringComparer.Ordinal);
        var files = new Dictionary<string, ImportTemporaryFile>(StringComparer.Ordinal);
        try
        {
            Scan(path, token, entry =>
            {
                if (!requested.Contains(entry.Name) || !IsDataFile(entry)) return;
                if (files.ContainsKey(entry.Name))
                    throw new InvalidDataException($"TAR 中的文件路径不唯一：{entry.Name}");
                var temporary = ImportTemporaryFile.Create(entry.Name);
                files.Add(entry.Name, temporary);
                temporary.CopyMember(entry.DataStream, entry.Length, entry.Name, token);
            });
            var missing = requested.FirstOrDefault(name => !files.ContainsKey(name));
            if (missing != null) throw new InvalidDataException($"TAR 中没有可导入的文件：{missing}");
            return files;
        }
        catch
        {
            foreach (var file in files.Values) file.Dispose();
            throw;
        }
    }

    private static bool IsDataFile(TarEntry entry) =>
        entry.EntryType is (TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile) &&
        ImportContainerService.IsDataMember(entry.Name);

    private static void Scan(string path, CancellationToken token, Action<TarEntry> visit)
    {
        token.ThrowIfCancellationRequested();
        using var file = SourceFileReader.Open(path);
        var stamp = new SourceFileStamp(file);
        using var gzip = ImportContainerService.IsCompressedTar(path) ? new GZipStream(file, CompressionMode.Decompress, leaveOpen: true) : null;
        using var tar = new TarReader((Stream?)gzip ?? file, leaveOpen: true);
        while (tar.GetNextEntryAsync(copyData: false, token).AsTask().GetAwaiter().GetResult() is { } entry)
        {
            token.ThrowIfCancellationRequested();
            visit(entry);
        }
        token.ThrowIfCancellationRequested();
        stamp.Validate(file);
    }
}

/// <summary>Stage multiple selected members in one pass while preserving the caller's import order.</summary>
internal sealed class TarImportBatch : IDisposable
{
    private readonly Dictionary<string, string[]> _members;
    private readonly Dictionary<string, Dictionary<string, ImportTemporaryFile>> _files = new(StringComparer.Ordinal);

    public TarImportBatch(IEnumerable<CsvImportSource> sources)
    {
        _members = sources.Where(source => source.ArchiveEntry != null && ImportContainerService.IsTar(source.Path))
            .GroupBy(source => source.Path, StringComparer.Ordinal)
            .Where(group => group.Skip(1).Any())
            .ToDictionary(group => group.Key, group => group.Select(source => source.ArchiveEntry!).ToArray(), StringComparer.Ordinal);
    }

    public string? PreparedPath(CsvImportSource source)
    {
        if (source.ArchiveEntry == null || !_members.TryGetValue(source.Path, out var members)) return null;
        if (!_files.TryGetValue(source.Path, out var files))
        {
            files = TarImportService.Extract(source.Path, members, AnalysisOperation.Token);
            _files.Add(source.Path, files);
        }
        return files[source.ArchiveEntry].Path;
    }

    public void Dispose()
    {
        foreach (var archive in _files.Values)
            foreach (var file in archive.Values) file.Dispose();
        _files.Clear();
    }
}
