using System.Collections.ObjectModel;
using System.ComponentModel;

namespace SemiconductorCsvAnalyzer.Controls;

internal enum MessageKind { Message, Warning, Errors }

internal sealed class WindowMessage(MessageKind kind, string title, string body) : INotifyPropertyChanged
{
    internal MessageKind Kind { get; } = kind;
    public string Title { get; } = title;
    public string Body { get; } = body;
    public DateTime ReceivedAt { get; } = DateTime.Now;
    public bool IsUnread { get; private set; } = true;
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void MarkRead()
    {
        IsUnread = false;
        PropertyChanged?.Invoke(this, new(nameof(IsUnread)));
    }
}

public sealed class WindowMessages : INotifyPropertyChanged
{
    public static WindowMessages Current { get; } = new();
    internal ObservableCollection<WindowMessage> Items { get; } = new();
    public int UnreadCount { get; private set; }
    public event PropertyChangedEventHandler? PropertyChanged;

    private WindowMessages() { }

    internal void Add(MessageKind kind, string title, string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return;
        UnreadCount++;
        Items.Insert(0, new(kind, title, body));
        PropertyChanged?.Invoke(this, new(nameof(UnreadCount)));
    }

    internal void MarkRead(WindowMessage message)
    {
        if (!message.IsUnread) return;
        message.MarkRead();
        UnreadCount--;
        PropertyChanged?.Invoke(this, new(nameof(UnreadCount)));
    }
}
