using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using SemiconductorCsvAnalyzer.Services;

namespace SemiconductorCsvAnalyzer.Controls;

internal enum MessageKind { Message, Warning, Errors }

internal sealed record MessageContent(MessageKind Kind, string Title, string Body, DateTimeOffset ReceivedUtc);

internal sealed class WindowMessage(Guid id, MessageContent content, bool unread) : INotifyPropertyChanged
{
    internal Guid Id { get; } = id;
    internal MessageContent Content { get; } = content;
    internal MessageKind Kind => Content.Kind;
    public string Title => Content.Title;
    public string Body => Content.Body;
    public DateTime ReceivedAt => Content.ReceivedUtc.LocalDateTime;
    public bool IsUnread { get; private set; } = unread;
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void MarkRead()
    {
        IsUnread = false;
        PropertyChanged?.Invoke(this, new(nameof(IsUnread)));
    }
}

public sealed class WindowMessages : INotifyPropertyChanged
{
    private static readonly TimeSpan Retention = TimeSpan.FromDays(1);
    private static readonly Lazy<WindowMessages> Shared = new(() => new(Path.Combine(AppSettings.UserDirectory, "Messages"), TimeProvider.System));

    public static WindowMessages Current => Shared.Value;
    internal ObservableCollection<WindowMessage> Items { get; } = new();
    public int UnreadCount { get; private set; }
    public event PropertyChangedEventHandler? PropertyChanged;

    private readonly string _directory;
    private readonly TimeProvider _time;
    private readonly DispatcherTimer _cleanup;

    internal WindowMessages(string directory, TimeProvider time)
    {
        _directory = directory;
        _time = time;
        foreach (var message in Restore().OrderByDescending(message => message.Content.ReceivedUtc))
            Items.Add(message);
        UpdateUnreadCount();
        _cleanup = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMinutes(1) };
        _cleanup.Tick += (_, _) => RemoveExpired();
        if (Items.Count > 0) _cleanup.Start();
    }

    internal void Add(MessageKind kind, string title, string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return;
        RemoveExpired();
        var message = new WindowMessage(Guid.NewGuid(), new(kind, title, body, _time.GetUtcNow()), true);
        TryWrite(() => AtomicFile.WriteAllText(MessagePath(message.Id, unread: true), JsonSerializer.Serialize(message.Content)));
        Items.Insert(0, message);
        UpdateUnreadCount();
        _cleanup.Start();
    }

    internal void MarkRead(WindowMessage message)
    {
        if (!message.IsUnread || !Items.Contains(message)) return;
        TryWrite(() => File.Move(MessagePath(message.Id, unread: true), MessagePath(message.Id, unread: false)));
        message.MarkRead();
        UpdateUnreadCount();
    }

    internal void RemoveExpired()
    {
        var cutoff = _time.GetUtcNow() - Retention;
        for (int i = Items.Count - 1; i >= 0; i--)
        {
            var message = Items[i];
            if (message.Content.ReceivedUtc > cutoff) continue;
            Delete(message.Id);
            Items.RemoveAt(i);
        }
        UpdateUnreadCount();
        if (Items.Count == 0) _cleanup.Stop();
    }

    private void UpdateUnreadCount()
    {
        int count = Items.Count(message => message.IsUnread);
        if (UnreadCount == count) return;
        UnreadCount = count;
        PropertyChanged?.Invoke(this, new(nameof(UnreadCount)));
    }

    private IEnumerable<WindowMessage> Restore()
    {
        string[] files;
        try { files = Directory.Exists(_directory) ? Directory.GetFiles(_directory, "*.json") : Array.Empty<string>(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }

        var cutoff = _time.GetUtcNow() - Retention;
        foreach (string path in files)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            bool unread = !name.EndsWith(".read", StringComparison.Ordinal);
            if (!Guid.TryParseExact(unread ? name : name[..^5], "N", out Guid id)) continue;
            MessageContent? content;
            try { content = JsonSerializer.Deserialize<MessageContent>(File.ReadAllText(path)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { continue; }
            if (content == null || content.ReceivedUtc <= cutoff)
            {
                Delete(id);
                continue;
            }
            yield return new(id, content, unread);
        }
    }

    private string MessagePath(Guid id, bool unread) => Path.Combine(_directory, $"{id:N}{(unread ? "" : ".read")}.json");

    private void Delete(Guid id) => TryWrite(() =>
    {
        File.Delete(MessagePath(id, unread: true));
        File.Delete(MessagePath(id, unread: false));
    });

    private static void TryWrite(Action write)
    {
        try { write(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
