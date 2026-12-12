using System.Windows;
using SemiconductorCsvAnalyzer.Services;

namespace SemiconductorCsvAnalyzer;

public partial class IniLayoutWindow : Window
{
    private readonly Func<string, int?, Task> _sync;
    private bool _saving;

    internal IniLayoutWindow(string text, string scope, Func<string, int?, Task> sync, CsvImportSource? sample = null)
    {
        _sync = sync;
        InitializeComponent();
        WindowLayoutPersistence.FitToWorkArea(this);
        ScopeText.Text = scope;
        Editor.Configure(text, sample, null, "config.ini");
        Editor.PreviewStateChanged += () => SyncButton.IsEnabled = !Editor.IsPreviewing && !_saving;
        Closing += (_, e) => e.Cancel = _saving;
        Closed += (_, _) => Editor.Stop();
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_saving || Editor.IsPreviewing) return;
        try
        {
            string text = Editor.ReadCurrent();
            _saving = true;
            Editor.IsEnabled = SyncButton.IsEnabled = CancelButton.IsEnabled = false;
            await _sync(text, null);
            _saving = false;
            IndependentWindow.Accept(this);
        }
        catch (OperationCanceledException) { SaveStatus.Text = "已取消同步"; }
        catch (Exception ex) { SaveStatus.Text = "同步失败：" + ex.Message; }
        finally
        {
            _saving = false;
            Editor.IsEnabled = SyncButton.IsEnabled = CancelButton.IsEnabled = true;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();
}
