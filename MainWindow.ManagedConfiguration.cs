using System.Windows.Threading;
using SemiconductorCsvAnalyzer.Models;
using SemiconductorCsvAnalyzer.Services;

namespace SemiconductorCsvAnalyzer;

public partial class MainWindow
{
    private ManagedAnalysisConfiguration? _managedConfiguration;
    private (string Definition, string Name, ManagedTestItemMatch Match, bool UseNewLimits)? _managedKey;
    private bool _managedRefreshPending, _managedRefreshQueued;

    internal Task OpenTemperatureAsync(TemperatureSelection scan, TemperatureGroup[] selected, int[] steps, string name) =>
        RunImportAsync(async () =>
        {
            var (data, config) = await ReadImportAsync(() => scan.LoadAnalysis(selected, steps));
            // This is a detached snapshot of the winning records. Reloading entire registrations would lose the selection.
            _retestMode = RetestMode.All;
            var prepared = await PrepareAnalysisAsync(data, config);
            _config = config;
            _managedConfigLoaded = true;
            LstRetestMode.SelectedIndex = (int)_retestMode;
            ResetColumnFilters();
            CommitAnalysis(data, prepared);
            _currentDataName = name;
            UpdateConfigInfo();
            UpdateBottomInfo();
            TxtStatus.Text = $"跨温筛选 · {data.DeviceCount:N0} 颗 · {steps.Length} 个步骤 · {data.Records.Count:N0} 条实测记录 · 每步保留管理判定记录";
            PostImportNotices(data);
        });

    internal async Task OpenProductAnalysisAsync(IReadOnlyList<CsvImportSource> sources, ManagedAnalysisConfiguration link)
    {
        var product = link.Read();
        var config = ProductYieldService.DefaultConfig(product, ManagedAnalysisConfiguration.FirstRegistration(product, sources));
        await OpenManagedFilesAsync(sources, config, product.RetestMode);
        DetachManagedConfiguration();
        _managedConfigLoaded = true;
        _managedConfiguration = link;
        _managedKey = ManagedAnalysisConfiguration.Key(product);
        link.Store.Saved += ProductConfigurationChanged;
        if (link.Find() is { } latest && ManagedAnalysisConfiguration.Key(latest) != _managedKey)
            ProductConfigurationChanged();
    }

    private void DetachManagedConfiguration()
    {
        if (_managedConfiguration == null) return;
        _managedConfiguration.Store.Saved -= ProductConfigurationChanged;
        _managedConfiguration = null;
        _managedConfigLoaded = false;
        _managedRefreshPending = false;
        _managedKey = null;
    }

    private void ProductConfigurationChanged()
    {
        _managedRefreshPending = true;
        QueueManagedRefresh();
    }

    private void QueueManagedRefresh()
    {
        if (!_managedRefreshPending || _managedRefreshQueued || _isBusy || _closing) return;
        _managedRefreshQueued = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(async () =>
        {
            _managedRefreshQueued = false;
            if (!_managedRefreshPending || _isBusy || _closing || _managedConfiguration is not { } link) return;
            _managedRefreshPending = false;
            var product = link.Find();
            if (product == null)
            {
                DetachManagedConfiguration();
                return;
            }
            if (ManagedAnalysisConfiguration.Key(product) == _managedKey) return;
            try { await ApplyLinkedConfigurationAsync(link, product, null); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { TxtStatus.Text = "同步产品配置失败：" + ex.Message; }
        }));
    }

    private async Task ApplyLinkedConfigurationAsync(ManagedAnalysisConfiguration link, ManagedProduct product, ManagedProduct? original)
    {
        var ids = _sources.Select(source => source.RegistrationId ??
            throw new InvalidOperationException("当前分析包含未登记的数据。")).ToArray();
        var sources = ManagedAnalysisService.Sources(product, ids).ToList();
        if (sources.Count != ids.Length)
            throw new InvalidOperationException("当前分析的数据登记已变更，请重新打开数据。");
        var config = ProductYieldService.DefaultConfig(product, ManagedAnalysisConfiguration.FirstRegistration(product, sources));
        var key = ManagedAnalysisConfiguration.Key(product);
        await CommitSettingsAsync(config, sources, product.RetestMode, standalone: false, () =>
        {
            if (original != null) link.Save(original, product);
            else if (ManagedAnalysisConfiguration.Key(link.Read()) != key)
                throw new InvalidOperationException("产品配置已再次更新。");
            _managedKey = key;
        });
        if (original != null) link.NotifyCommitted();
    }
}
