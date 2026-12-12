using System.IO;
using System.Windows;
using Microsoft.Win32;
using SemiconductorCsvAnalyzer.Services;

namespace SemiconductorCsvAnalyzer;

public partial class StorageSettingsWindow : Window
{
    private string _folder;
    public StorageSettingsWindow()
    {
        InitializeComponent();
        var saved = SsdStorage.Refresh();
        _folder = saved.Folder;
        Original.IsChecked = !saved.Enabled;
        Ssd.IsChecked = saved.Enabled;
        Budget.SelectedIndex = saved.BudgetMiB switch { 256 => 0, 1024 => 2, _ => 1 };
        Loaded += async (_, _) => await RefreshAsync();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            new SsdStorage(Ssd.IsChecked == true, 256 << Budget.SelectedIndex, _folder).Save();
            DialogResult = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { Notice.Text = "保存失败，请检查所选目录的可写权限。" + ex.Message; }
    }

    private async void Browse_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "选择 SSD 缓存的上级目录" };
        if (picker.ShowDialog(this) != true) return;
        _folder = picker.FolderName;
        await RefreshAsync();
    }

    private async void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "清理此目录中本软件保存的缓存？不会删除登记的原文件或产品信息。", "清理缓存",
            MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            await RefreshAsync(clear: true);
    }

    private async Task RefreshAsync(bool clear = false)
    {
        var storage = new SsdStorage(Folder: _folder);
        string root = Folder.Text = storage.Root;
        ClearCache.IsEnabled = false;
        Usage.Text = clear ? "正在清理…" : "正在统计…";
        try
        {
            long bytes = await Task.Run(() =>
            {
                long size = 0;
                foreach (var file in storage.CachedFiles())
                {
                    if (clear) file.Delete();
                    else size += file.Length;
                }
                return size;
            });
            if (root != Folder.Text) return;
            Usage.Text = bytes switch
            {
                0 => "此目录暂无已保存的缓存",
                < 1048576 => $"本地已保存 {bytes / 1024d:N1} KiB",
                _ => $"本地已保存 {bytes / 1048576d:N1} MiB"
            };
            ClearCache.IsEnabled = bytes > 0;
            Notice.Text = "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Usage.Text = "无法访问缓存目录"; Notice.Text = ex.Message; }
    }
}
