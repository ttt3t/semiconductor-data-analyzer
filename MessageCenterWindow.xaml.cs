using System.Windows;
using System.Windows.Data;
using SemiconductorCsvAnalyzer.Controls;

namespace SemiconductorCsvAnalyzer;

public partial class MessageCenterWindow : Window
{
    private static MessageCenterWindow? _open;
    private readonly ListCollectionView _messages;

    private MessageCenterWindow()
    {
        InitializeComponent();
        var center = WindowMessages.Current;
        _messages = new ListCollectionView(center.Items);
        Categories.SelectedIndex = (int)(center.Items.FirstOrDefault(item => item.IsUnread)?.Kind ?? MessageKind.Message);
        _messages.Filter = item => item is WindowMessage message && message.Kind == (MessageKind)Categories.SelectedIndex;
        MessageList.IsSynchronizedWithCurrentItem = false;
        MessageList.ItemsSource = _messages;
        Categories.SelectionChanged += (_, _) =>
        {
            MessageList.SelectedIndex = -1;
            _messages.Refresh();
        };
        MessageList.SelectionChanged += (_, _) =>
        {
            if (MessageList.SelectedItem is WindowMessage message) center.MarkRead(message);
        };
        Closed += (_, _) =>
        {
            MessageList.ItemsSource = null;
            _messages.DetachFromSourceCollection();
            _open = null;
        };
    }

    internal static void ShowFor(Window owner)
    {
        WindowMessages.Current.RemoveExpired();
        if (_open == null)
        {
            _open = new MessageCenterWindow { Owner = owner };
            _open.Show();
            return;
        }
        if (_open.Owner != owner) _open.Owner = owner;
        if (_open.WindowState == WindowState.Minimized) _open.WindowState = WindowState.Normal;
        _open.Activate();
    }
}
