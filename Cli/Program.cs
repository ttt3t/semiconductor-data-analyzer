using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using SemiconductorCsvAnalyzer.Services;

namespace SemiconductorCsvAnalyzer.Cli;

internal static class Program
{
    private const string Help = """
        SemiconductorCsvAnalyzer.Cli
          products [--catalog PATH]
          create-product [--name NAME] [--ini PATH] [--kind CP|FT] [--catalog PATH]
          export-product --product NAME_OR_ID --output PATH.ini [--overwrite] [--catalog PATH]
          update-product --product NAME_OR_ID [--name NAME] [--ini PATH] [--catalog PATH]
          delete-product --product NAME_OR_ID --confirm [--catalog PATH]
          files --product NAME_OR_ID [--catalog PATH]
          register --product NAME_OR_ID --step NAME_OR_ID --file PATH ... [--lot LOT] [--wafer WAFER]
                   [--test-time "yyyy-MM-dd HH:mm:ss"] [--ini PATH] [--stdf-mode 93k|standard] [--catalog PATH]
          register --product NAME_OR_ID --sources SOURCES.json [--catalog PATH]
          edit-registration --product NAME_OR_ID --registration ID [--file PATH] [--member ARCHIVE_PATH]
                            [--sheet NAME] [--step NAME_OR_ID] [--lot LOT] [--wafer WAFER|--clear-wafer]
                            [--test-time TIME] [--ini PATH|--default-ini] [--stdf-mode 93k|standard] [--catalog PATH]
          remove-registration --product NAME_OR_ID --registration ID ... --confirm [--catalog PATH]
          set-yield --product NAME_OR_ID [--registration ID] [--step NAME_OR_ID|--combined CP|FT]
                    [--lot LOT] [--wafer WAFER] [--test-time TIME] [--origin TEXT]
                    (--total COUNT --good COUNT | --percent PERCENT) [--catalog PATH]
          yield --product NAME_OR_ID [--recalculate] [--catalog PATH]
          temperature-groups --product NAME_OR_ID --kind CP|FT [--lot LOT] [--wafer WAFER] [--catalog PATH]
          export-temperature --product NAME_OR_ID --kind CP|FT --pattern PFF [--pattern PPF ...]
                             --mode chips|all|step [--step NAME_OR_ID] --output PATH.xlsx [--overwrite]
                             [--lot LOT] [--wafer WAFER] [--catalog PATH]
          Patterns follow product step order. P=pass F=fail M=unmeasured U=no HBIN. Step mode also accepts .csv.
          inspect --file PATH [--member ARCHIVE_PATH]
          analyze --file PATH ... [--ini PATH] [--stdf-mode 93k|standard] [--same-wafer]
          analyze --product NAME_OR_ID --registration ID ... [--catalog PATH]
                  [--test NAME_OR_NUMBER ...] [--site SITE|--by-site] [--wafer WAFER|--by-wafer]
                  [--retest all|first|last|retests] [--filter FILTER.json]
          export (--file PATH ... | --product NAME_OR_ID --registration ID ...) --output PATH
                 [--format csv|fail-xlsx] [--filter FILTER.json] [--test NAME_OR_NUMBER ...]
                 [--site SITE] [--wafer WAFER] [--retest all|first|last|retests]
                 [--outlier-sigma NUMBER] [--overwrite] (same source options as analyze)

        For register or analyze with one archive, use --member once per selected member.
        For one Excel workbook, use --sheet NAME to select its worksheet.
        Results and errors are UTF-8 JSON on stdout.
        """;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args.Length == 0 || args[0] is "--help" or "-h" || args is [_, "--help" or "-h"])
        {
            Console.WriteLine(Help);
            return 0;
        }

        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            using var operation = new AnalysisOperation(cancellation.Token);
            var options = new CommandOptions(args.AsSpan(1));
            object result = args[0] switch
            {
                "products" => CatalogCommands.Products(options),
                "create-product" => CatalogCommands.Create(options),
                "export-product" => CatalogCommands.ExportProduct(options),
                "update-product" => CatalogCommands.UpdateProduct(options),
                "delete-product" => CatalogCommands.DeleteProduct(options),
                "files" => CatalogCommands.Files(options),
                "register" => CatalogCommands.Register(options),
                "edit-registration" => CatalogCommands.EditRegistration(options),
                "remove-registration" => CatalogCommands.RemoveRegistration(options),
                "set-yield" => CatalogCommands.SetYield(options),
                "yield" => CatalogCommands.Yield(options),
                "temperature-groups" => CatalogCommands.Temperature(options, export: false),
                "export-temperature" => CatalogCommands.Temperature(options, export: true),
                "inspect" => SourceCommands.Inspect(options),
                "analyze" => SourceCommands.Analyze(options),
                "export" => SourceCommands.Export(options),
                _ => throw new CommandUsageException($"未知命令：{args[0]}。用 --help 查看命令。")
            };
            Write(new { ok = true, result });
            return 0;
        }
        catch (OperationCanceledException) { return Fail(130, "cancelled", "操作已取消。"); }
        catch (CommandUsageException ex) { return Fail(2, "usage", ex.Message); }
        catch (JsonException ex) { return Fail(2, "usage", $"JSON 格式无效：{ex.Message}"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            FormatException or ArgumentException or InvalidOperationException or NotSupportedException)
        { return Fail(1, "operation_failed", ex.Message); }
        finally { Console.CancelKeyPress -= cancel; }
    }

    private static int Fail(int exitCode, string code, string message)
    {
        Write(new { ok = false, error = new { code, message } });
        return exitCode;
    }

    private static void Write(object output) => Console.WriteLine(JsonSerializer.Serialize(output, Json));
}
