using System.Text.Json;
using System.Text.Json.Serialization;

namespace SemiconductorCsvAnalyzer.Cli;

internal sealed class CommandUsageException(string message) : Exception(message);

internal sealed class CommandOptions
{
    private static readonly JsonSerializerOptions InputJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    private readonly Dictionary<string, List<string?>> _values = new(StringComparer.Ordinal);

    internal CommandOptions(ReadOnlySpan<string> args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            string option = args[i];
            if (!option.StartsWith("--", StringComparison.Ordinal) || option.Length == 2)
                throw new CommandUsageException($"预期命令选项，收到：{option}");
            if (!_values.TryGetValue(option[2..], out var values)) _values[option[2..]] = values = new();
            values.Add(i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i] : null);
        }
    }

    internal void Allow(params string[] options)
    {
        foreach (string name in _values.Keys)
            if (!options.Contains(name, StringComparer.Ordinal))
                throw new CommandUsageException($"此命令不支持 --{name}。");
    }

    internal string? One(string name)
    {
        var values = Many(name);
        if (values.Length > 1) throw new CommandUsageException($"--{name} 只能填写一次。");
        return values.SingleOrDefault();
    }

    internal string Required(string name) => One(name) ?? throw new CommandUsageException($"请填写 --{name}。");

    internal string[] Many(string name)
    {
        if (!_values.TryGetValue(name, out var values)) return Array.Empty<string>();
        return values.Select(value => !string.IsNullOrWhiteSpace(value) ? value :
            throw new CommandUsageException($"请为 --{name} 提供值。")).ToArray();
    }

    internal bool Flag(string name)
    {
        if (!_values.TryGetValue(name, out var values)) return false;
        if (values.Count != 1 || values[0] != null) throw new CommandUsageException($"--{name} 是开关，请填写一次。");
        return true;
    }

    internal T ReadJson<T>(string name) where T : class
    {
        string path = Required(name);
        return JsonSerializer.Deserialize<T>(File.ReadAllText(path), InputJson)
            ?? throw new CommandUsageException($"--{name} 的 JSON 内容为空：{path}");
    }
}
