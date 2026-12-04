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
          files --product NAME_OR_ID [--catalog PATH]
          register --product NAME_OR_ID --step NAME_OR_ID --file PATH ... [--lot LOT] [--wafer WAFER]
                   [--test-time "yyyy-MM-dd HH:mm:ss"] [--ini PATH] [--stdf-mode 93k|standard] [--catalog PATH]
          yield --product NAME_OR_ID [--recalculate] [--catalog PATH]
          inspect --file PATH [--member ARCHIVE_PATH]
          analyze --file PATH ... [--ini PATH] [--stdf-mode 93k|standard] [--same-wafer]
          analyze --product NAME_OR_ID --registration ID ... [--catalog PATH]
                  [--test NAME_OR_NUMBER ...] [--site SITE|--by-site] [--wafer WAFER|--by-wafer]
                  [--retest all|first|last|retests]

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
                "files" => CatalogCommands.Files(options),
                "register" => CatalogCommands.Register(options),
                "yield" => CatalogCommands.Yield(options),
                "inspect" => SourceCommands.Inspect(options),
                "analyze" => SourceCommands.Analyze(options),
                _ => throw new CommandUsageException($"未知命令：{args[0]}。用 --help 查看命令。")
            };
            Write(new { ok = true, result });
            return 0;
        }
        catch (OperationCanceledException) { return Fail(130, "cancelled", "操作已取消。"); }
        catch (CommandUsageException ex) { return Fail(2, "usage", ex.Message); }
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
