using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using WinNetManager.Models;
using WinNetManager.Services;

namespace WinNetManager.Views;

public partial class PersistentRouteTab : UserControl, IRefreshableTab
{
    private readonly RoutingManager _manager;
    private List<RouteEntry> _allRoutes = new();
    private ICollectionView? _routeView;
    private readonly Dictionary<RouteEntry, RouteEntry?> _originalSnapshots = new();
    private readonly TabMutationGate _mutations;

    protected override bool IsEnabledCore => base.IsEnabledCore && _mutations?.IsBusy != true;

    public PersistentRouteTab()
    {
        _mutations = new(() => CoerceValue(IsEnabledProperty));
        InitializeComponent();
        _manager = new RoutingManager();
        Loaded += async (_, _) => await LoadRoutesAsync();
    }

    public async Task RefreshAsync() => await LoadRoutesAsync();

    private async Task LoadRoutesAsync()
    {
        try
        {
            var routes = await Task.Run(() => _manager.GetPersistentRoutes());
            _allRoutes = routes;
            _originalSnapshots.Clear();
            foreach (var route in _allRoutes)
                _originalSnapshots[route] = route.Clone();

            _routeView = CollectionViewSource.GetDefaultView(_allRoutes);
            _routeView.Filter = RouteFilter;
            RoutesGrid.ItemsSource = _routeView;
            UpdateCount();
            EmptyState.Visibility = _allRoutes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            CopyableMessageBox.Show($"加载路由失败：{ex.Message}", "错误", MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// 是否有尚未应用的持久路由更改（用于关闭窗口前的提醒）。
    /// </summary>
    public bool HasPendingChanges =>
        _allRoutes?.Any(r => r.Status != ChangeStatus.Unchanged) ?? false;

    private bool RouteFilter(object obj)
    {
        if (obj is not RouteEntry route) return false;

        var selectedFamily = (CmbAddressFamily.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        if (!string.IsNullOrEmpty(selectedFamily) && route.AddressFamily != selectedFamily)
            return false;

        string filter = TxtFilter.Text?.Trim().ToLowerInvariant() ?? "";
        if (string.IsNullOrEmpty(filter)) return true;

        return (route.DestinationPrefix?.ToLowerInvariant().Contains(filter) == true)
            || (route.NextHop?.ToLowerInvariant().Contains(filter) == true)
            || (route.InterfaceAlias?.ToLowerInvariant().Contains(filter) == true)
            || (route.AddressFamily?.ToLowerInvariant().Contains(filter) == true)
            || (route.RouteMetric?.ToLowerInvariant().Contains(filter) == true)
            || (route.DynamicTaskStatus?.ToLowerInvariant().Contains(filter) == true)
            || (route.IsDynamicGateway && "dhcp 动态 自动".Contains(filter));
    }

    private void UpdateCount()
    {
        int total = _allRoutes?.Count ?? 0;
        int visible = _routeView?.Cast<object>().Count() ?? 0;
        int pending = _allRoutes?.Count(r => r.Status != ChangeStatus.Unchanged) ?? 0;

        string baseText = visible == total
            ? $"共 {total} 条持久路由"
            : $"显示 {visible} / 共 {total} 条持久路由";

        TbkCount.Text = pending > 0 ? $"{baseText}  |  待更改 {pending} 项" : baseText;

        BtnApply.IsEnabled = pending > 0;
        BtnCancelChanges.IsEnabled = pending > 0;

        EmptyState.Visibility = visible == 0 ? Visibility.Visible : Visibility.Collapsed;

        SetStatus(TbkCount.Text);
    }

    private List<RouteEntry> GetSelected() =>
        RoutesGrid.SelectedItems.Cast<RouteEntry>().ToList();

    // --- 按钮事件 ---

    private async void BtnRefresh_Click(object sender, RoutedEventArgs e) => await LoadRoutesAsync();

    private async void BtnSourceReturn_Click(object sender, RoutedEventArgs e)
    {
        using var operation = _mutations.TryEnter();
        if (operation is null) return;
        if (HasPendingChanges)
        {
            var r = MessageBox.Show(
                "持久路由还有未应用的更改。回源向导会直接写入系统。\n\n确定继续吗？建议先取消或应用那些更改。",
                "未应用的更改",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (r != MessageBoxResult.Yes) return;
        }

        var dlg = new SourceReturnWindow { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true && dlg.Applied)
            await LoadRoutesAsync();
    }

    private void BtnSelectAll_Click(object sender, RoutedEventArgs e) => RoutesGrid.SelectAll();

    private void BtnInvertSelection_Click(object sender, RoutedEventArgs e) =>
        NetworkProfileTab.InvertSelection(RoutesGrid, _allRoutes);

    private async void BtnNew_Click(object sender, RoutedEventArgs e)
    {
        using var operation = _mutations.TryEnter();
        if (operation is null) return;
        SetStatus("正在加载网络接口...");
        List<NetInterface> interfaces;
        try { interfaces = await Task.Run(() => _manager.GetInterfaces()); }
        catch { interfaces = new List<NetInterface>(); }

        if (!IsLoaded) return;
        SetStatus(TbkCount.Text);

        var editWindow = new RouteEditWindow(null, interfaces);
        editWindow.Owner = Window.GetWindow(this);

        if (editWindow.ShowDialog() == true)
        {
            var newRoute = editWindow.Route;
            newRoute.Status = ChangeStatus.Added;
            _allRoutes.Add(newRoute);
            _originalSnapshots[newRoute] = null;
            _routeView?.Refresh();
            UpdateCount();
        }
    }

    private async void BtnEdit_Click(object sender, RoutedEventArgs e)
    {
        using var operation = _mutations.TryEnter();
        if (operation is null) return;
        var selected = GetSelected();
        if (selected.Count != 1)
        {
            CopyableMessageBox.Show("请选择一条路由进行修改。", "未选择", MessageBoxImage.Information);
            return;
        }

        var route = selected[0];
        if (route.Status == ChangeStatus.Deleted)
        {
            CopyableMessageBox.Show("已标记删除的路由不能修改。", "提示", MessageBoxImage.Information);
            return;
        }

        SetStatus("正在加载网络接口...");
        List<NetInterface> interfaces;
        try { interfaces = await Task.Run(() => _manager.GetInterfaces()); }
        catch { interfaces = new List<NetInterface>(); }

        if (!IsLoaded) return;
        SetStatus(TbkCount.Text);

        if (!_allRoutes.Contains(route) || route.Status == ChangeStatus.Deleted) return;
        var editWindow = new RouteEditWindow(route, interfaces);
        editWindow.Owner = Window.GetWindow(this);

        if (editWindow.ShowDialog() == true)
        {
            // A cross-tab refresh can complete inside the modal dispatch loop.
            if (!_allRoutes.Contains(route) || route.Status == ChangeStatus.Deleted)
            {
                SetStatus("路由列表已刷新，请重新选择要修改的路由。");
                return;
            }
            var edited = editWindow.Route;
            if (!AreEqual(route, edited))
            {
                route.AddressFamily = edited.AddressFamily;
                route.DestinationPrefix = edited.DestinationPrefix;
                route.NextHop = edited.NextHop;
                route.IsDynamicGateway = edited.IsDynamicGateway;
                route.DynamicCurrentGateway = edited.DynamicCurrentGateway;
                route.DynamicTaskStatus = edited.DynamicTaskStatus;
                route.InterfaceAlias = edited.InterfaceAlias;
                route.RouteMetric = edited.RouteMetric;

                if (route.Status != ChangeStatus.Added)
                    route.Status = ChangeStatus.Modified;

                _routeView?.Refresh();
                UpdateCount();
            }
        }
    }

    private void BtnDelete_Click(object sender, RoutedEventArgs e)
    {
        using var operation = _mutations.TryEnter();
        if (operation is null) return;
        var selected = GetSelected();
        if (selected.Count == 0)
        {
            CopyableMessageBox.Show("请先选择要删除的路由。", "未选择", MessageBoxImage.Information);
            return;
        }

        foreach (var route in selected)
        {
            if (route.Status == ChangeStatus.Added)
            {
                _allRoutes.Remove(route);
                _originalSnapshots.Remove(route);
            }
            else
            {
                route.Status = ChangeStatus.Deleted;
            }
        }

        _routeView?.Refresh();
        UpdateCount();
    }

    private async void BtnCancelChanges_Click(object sender, RoutedEventArgs e)
    {
        using var operation = _mutations.TryEnter();
        if (operation is null) return;
        var pending = _allRoutes?.Count(r => r.Status != ChangeStatus.Unchanged) ?? 0;
        if (pending == 0) return;

        var result = MessageBox.Show(
            $"确定要取消所有 {pending} 项待更改吗？未应用的修改将丢失。",
            "确认取消",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (result == MessageBoxResult.Yes)
            await LoadRoutesAsync();
    }

    private async void BtnApply_Click(object sender, RoutedEventArgs e)
    {
        using var operation = _mutations.TryEnter();
        if (operation is null) return;
        var toDelete = _allRoutes.Where(r => r.Status == ChangeStatus.Deleted).ToList();
        var toModify = _allRoutes.Where(r => r.Status == ChangeStatus.Modified).ToList();
        var toAdd = _allRoutes.Where(r => r.Status == ChangeStatus.Added).ToList();

        if (toDelete.Count == 0 && toModify.Count == 0 && toAdd.Count == 0)
            return;

        var validationErrors = toModify.Concat(toAdd)
            .Select(r => (Route: r, IsValid: RoutingManager.ValidateRoute(r, out string err), Error: err))
            .Where(x => !x.IsValid)
            .Select(x => $"{x.Route.DestinationDisplay}: {x.Error}")
            .ToList();
        if (validationErrors.Count > 0)
        {
            CopyableMessageBox.Show("检测到无效路由，已停止应用更改：\n\n" + string.Join("\n", validationErrors), "无效输入", MessageBoxImage.Warning);
            return;
        }

        var sb = new StringBuilder();
        sb.AppendLine("即将执行以下操作：\n");

        if (toDelete.Count > 0)
        {
            sb.AppendLine($"删除 ({toDelete.Count})：");
            foreach (var r in toDelete)
                sb.AppendLine($"  • {r.DestinationDisplay}  via  {r.NextHopDisplay}");
            sb.AppendLine();
        }

        if (toModify.Count > 0)
        {
            sb.AppendLine($"修改 ({toModify.Count})：");
            foreach (var r in toModify)
            {
                var orig = _originalSnapshots.GetValueOrDefault(r);
                sb.AppendLine($"  • {orig?.DestinationDisplay ?? r.DestinationDisplay} via {orig?.NextHopDisplay ?? r.NextHopDisplay}");
                sb.AppendLine($"    → {r.DestinationDisplay} via {r.NextHopDisplay}  (接口: {r.InterfaceAlias}, 度量: {r.RouteMetric})");
            }
            sb.AppendLine();
        }

        if (toAdd.Count > 0)
        {
            sb.AppendLine($"新增 ({toAdd.Count})：");
            foreach (var r in toAdd)
                sb.AppendLine($"  • {r.DestinationDisplay}  via  {r.NextHopDisplay}  (接口: {r.InterfaceAlias}, 度量: {r.RouteMetric})");
            sb.AppendLine();
        }

        sb.AppendLine("确定要继续吗？");

        var confirm = MessageBox.Show(sb.ToString(), "确认应用更改", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        var (successes, errors) = await Task.Run(() =>
        {
            var errs = new List<string>();
            var oks = new List<string>();

            foreach (var route in toDelete)
            {
                var original = _originalSnapshots.GetValueOrDefault(route);
                if (original == null)
                {
                    errs.Add($"删除 {route.DestinationDisplay}：找不到原始快照");
                    continue;
                }
                var res = _manager.DeleteRoute(original);
                if (res.Success)
                    oks.Add($"删除 {route.DestinationDisplay}");
                else
                    errs.Add($"删除 {route.DestinationDisplay} 失败: {res.Message}");
            }

            foreach (var route in toModify)
            {
                var original = _originalSnapshots.GetValueOrDefault(route);
                if (original == null)
                {
                    errs.Add($"修改 {route.DestinationDisplay}：找不到原始快照");
                    continue;
                }
                var delRes = _manager.DeleteRoute(original);
                if (!delRes.Success)
                {
                    errs.Add($"修改 {route.DestinationDisplay}: 无法删除原路由 - {delRes.Message}");
                    continue;
                }
                var addRes = _manager.AddRoute(route);
                if (addRes.Success)
                {
                    oks.Add($"修改 {route.DestinationDisplay}");
                }
                else
                {
                    errs.Add($"修改 {route.DestinationDisplay}: 无法添加新路由 - {addRes.Message}");
                    var restoreRes = _manager.AddRoute(original);
                    if (!restoreRes.Success)
                        errs.Add($"  ⚠ 恢复原始路由也失败: {restoreRes.Message}");
                }
            }

            foreach (var route in toAdd)
            {
                var res = _manager.AddRoute(route);
                if (res.Success)
                    oks.Add($"新增 {route.DestinationDisplay}");
                else
                    errs.Add($"新增 {route.DestinationDisplay} 失败: {res.Message}");
            }

            return (oks, errs);
        });

        ShowApplyResult(successes, errors);

        // 收集命令预览
        var cmdPreview = new StringBuilder();
        foreach (var route in toDelete)
        {
            var original = _originalSnapshots.GetValueOrDefault(route);
            if (original != null)
                cmdPreview.AppendLine(GetRouteCommand(original, isDelete: true));
        }
        foreach (var route in toModify)
        {
            var original = _originalSnapshots.GetValueOrDefault(route);
            if (original != null)
            {
                cmdPreview.AppendLine(GetRouteCommand(original, isDelete: true));
                cmdPreview.AppendLine(GetRouteCommand(route, isDelete: false));
            }
        }
        foreach (var route in toAdd)
            cmdPreview.AppendLine(GetRouteCommand(route, isDelete: false));

        if (cmdPreview.Length > 0 && Window.GetWindow(this) is MainWindow mw)
            mw.SetCommandPreview(cmdPreview.ToString().Trim());

        await LoadRoutesAsync();
    }

    private static string GetRouteCommand(RouteEntry route, bool isDelete)
    {
        string safeAlias = ProcessRunner.EscapePsSingleQuoted(route.InterfaceAlias);
        string safeHop = ProcessRunner.EscapePsSingleQuoted(route.NextHop);
        string prefix = route.DestinationPrefix ?? "";

        if (route.IsDynamicGateway)
        {
            if (isDelete)
                return $"# 删除动态路由 {prefix} / {route.InterfaceAlias}，并删除计划任务 {route.DynamicTriggerTaskName}";

            return $"# 动态路由 {prefix}：计划任务 {route.DynamicTriggerTaskName} 将跟随接口 '{safeAlias}' 当前 IPv4 默认网关并以 metric {route.RouteMetric} 重建路由";
        }

        if (route.AddressFamily == "IPv6")
        {
            if (isDelete)
                return $"netsh interface ipv6 delete route prefix={prefix} interface='{safeAlias}' nexthop={safeHop} store=persistent";
            return $"netsh interface ipv6 add route prefix={prefix} interface='{safeAlias}' nexthop={safeHop} metric={route.RouteMetric} store=persistent";
        }

        if (isDelete)
            return $"netsh interface ipv4 delete route {prefix} interface='{safeAlias}' nexthop={safeHop} store=persistent";
        return $"netsh interface ipv4 add route {prefix} interface='{safeAlias}' nexthop={safeHop} metric={route.RouteMetric} store=persistent";
    }

    private static void ShowApplyResult(List<string> successes, List<string> errors)
    {
        var sb = new StringBuilder();
        if (successes.Count > 0)
        {
            sb.AppendLine($"成功 {successes.Count} 项：");
            foreach (var s in successes) sb.AppendLine($"  {s}");
            sb.AppendLine();
        }
        if (errors.Count > 0)
        {
            sb.AppendLine($"失败 {errors.Count} 项：");
            foreach (var err in errors) sb.AppendLine($"  {err}");
        }
        if (successes.Count == 0 && errors.Count == 0)
            sb.AppendLine("没有需要执行的操作。");

        var icon = errors.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information;
        CopyableMessageBox.Show(sb.ToString(), "操作结果", icon);
    }

    // --- 筛选 ---

    private void CmbAddressFamily_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        _routeView?.Refresh();
        UpdateCount();
    }

    private void TxtFilter_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        _routeView?.Refresh();
        UpdateCount();
    }

    private void BtnClearFilter_Click(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        TxtFilter.Clear();
        CmbAddressFamily.SelectedIndex = 0;
        _routeView?.Refresh();
        UpdateCount();
    }

    // --- 右键菜单 ---

    private void MenuCopy_Click(object sender, RoutedEventArgs e) =>
        NetworkProfileTab.CopySelectedCellValue(RoutesGrid);

    private async void MenuSyncDynamicGateway_Click(object sender, RoutedEventArgs e)
    {
        using var operation = _mutations.TryEnter();
        if (operation is null) return;
        var selected = GetSelected()
            .Where(r => r.Status != ChangeStatus.Deleted && r.IsDynamicGateway)
            .ToList();

        if (selected.Count == 0)
        {
            CopyableMessageBox.Show(
                "请选择至少一条 [DHCP] 动态网关路由。",
                "没有动态路由",
                MessageBoxImage.Information);
            return;
        }

        SetStatus($"正在同步 {selected.Count} 条动态网关路由...");

        var results = await Task.Run(() =>
        {
            var ok = new List<string>();
            var errors = new List<string>();

            foreach (var route in selected)
            {
                var result = _manager.SynchronizeDynamicRoute(route, waitForGateway: true);
                if (result.Success)
                    ok.Add($"{route.DestinationDisplay} / {route.InterfaceAlias}: {result.Message}");
                else
                    errors.Add($"{route.DestinationDisplay} / {route.InterfaceAlias}: {result.Message}");
            }

            return (ok, errors);
        });

        ShowApplyResult(results.ok, results.errors);
        await LoadRoutesAsync();
    }

    // --- 排序 ---

    private void Grid_Sorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        var dir = e.Column.SortDirection == ListSortDirection.Ascending
            ? ListSortDirection.Descending
            : ListSortDirection.Ascending;
        e.Column.SortDirection = dir;
        var view = CollectionViewSource.GetDefaultView(RoutesGrid.ItemsSource);
        view.SortDescriptions.Clear();
        string prop = e.Column.SortMemberPath;
        if (string.IsNullOrWhiteSpace(prop) &&
            (e.Column as DataGridBoundColumn)?.Binding is Binding b)
        {
            prop = b.Path.Path;
        }

        if (string.IsNullOrWhiteSpace(prop))
            return;

        view.SortDescriptions.Add(new SortDescription(prop, dir));
        if (view is ListCollectionView lcv)
            lcv.CustomSort = new NaturalSortByProperty(prop, dir);
    }

    // --- 工具 ---

    private static bool AreEqual(RouteEntry a, RouteEntry b)
    {
        if (a == null || b == null) return a == b;

        bool sameBase = a.AddressFamily == b.AddressFamily
            && a.DestinationPrefix == b.DestinationPrefix
            && string.Equals(a.InterfaceAlias, b.InterfaceAlias, StringComparison.OrdinalIgnoreCase)
            && a.RouteMetric == b.RouteMetric
            && a.IsDynamicGateway == b.IsDynamicGateway;

        if (!sameBase)
            return false;

        // The installed next hop and interface index are runtime observations for a
        // dynamic route, not configuration identity.
        if (a.IsDynamicGateway)
            return true;

        return a.NextHop == b.NextHop
            && a.InterfaceIndex == b.InterfaceIndex;
    }

    // --- 导入导出 ---

    private async void BtnExport_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出持久路由配置",
            FileName = $"WinNetManager_Routes_{DateTime.Now:yyyyMMdd}",
            DefaultExt = ".json",
            Filter = "JSON 文件 (*.json)|*.json",
        };

        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;

        try
        {
            var currentRoutes = await Task.Run(() => _manager.GetPersistentRoutes());
            var config = new WinNetConfig
            {
                PersistentRoutes = ConfigExportService.ToRouteConfigs(currentRoutes),
            };
            ConfigExportService.Export(dlg.FileName, config);

            var msg = $"已导出 {currentRoutes.Count} 条持久路由到：\n{dlg.FileName}";
            CopyableMessageBox.Show(msg, "导出完成", MessageBoxImage.Information);
            SetStatus(msg);
        }
        catch (Exception ex)
        {
            CopyableMessageBox.Show($"导出失败：{ex.Message}", "错误", MessageBoxImage.Error);
        }
    }

    private async void BtnImport_Click(object sender, RoutedEventArgs e)
    {
        using var operation = _mutations.TryEnter();
        if (operation is null) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "导入持久路由配置",
            Filter = "JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*",
        };

        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;

        try
        {
            var config = ConfigExportService.Import(dlg.FileName);
            var importedRoutes = ConfigExportService.ToRouteEntries(config.PersistentRoutes);

            if (importedRoutes.Count == 0)
            {
                CopyableMessageBox.Show("配置文件中未找到持久路由数据。", "提示", MessageBoxImage.Information);
                return;
            }

            await LoadRoutesAsync();

            var toAdd = new List<RouteEntry>();
            var toModify = new List<(RouteEntry Existing, RouteEntry New)>();
            var invalidRoutes = new List<string>();
            int skipped = 0;

            foreach (var imported in importedRoutes)
            {
                if (!RoutingManager.ValidateRoute(imported, out string validationError))
                {
                    invalidRoutes.Add($"{imported.DestinationPrefix} via {imported.NextHop}: {validationError}");
                    continue;
                }

                var exactMatch = _allRoutes.FirstOrDefault(r => AreEqual(r, imported));
                if (exactMatch != null)
                {
                    skipped++;
                    continue;
                }

                var keyMatch = _allRoutes.FirstOrDefault(r => MatchBusinessKey(r, imported));
                if (keyMatch != null)
                {
                    toModify.Add((keyMatch, imported));
                }
                else
                {
                    toAdd.Add(imported);
                }
            }

            if (toAdd.Count == 0 && toModify.Count == 0)
            {
                if (invalidRoutes.Count > 0)
                {
                    CopyableMessageBox.Show($"配置文件中没有可导入的有效路由。\n\n无效项：\n{string.Join("\n", invalidRoutes)}", "导入失败", MessageBoxImage.Warning);
                    return;
                }

                CopyableMessageBox.Show($"配置文件中所有 {skipped} 条路由均已存在，无需导入。", "提示", MessageBoxImage.Information);
                return;
            }

            // --- 干运行预览 ---
            var sb = new StringBuilder();
            sb.AppendLine($"即将导入 {importedRoutes.Count} 条持久路由：\n");
            sb.AppendLine($"新增：{toAdd.Count} 条");
            sb.AppendLine($"修改：{toModify.Count} 条");
            sb.AppendLine($"跳过（已存在）：{skipped} 条\n");

            if (toAdd.Count > 0)
            {
                sb.AppendLine("新增项：");
                foreach (var r in toAdd)
                    sb.AppendLine($"  • {r.DestinationDisplay} via {r.NextHopDisplay} (接口: {r.InterfaceAlias}, 度量: {r.RouteMetric})");
                sb.AppendLine();
            }

            if (toModify.Count > 0)
            {
                sb.AppendLine("修改项：");
                foreach (var (old, nw) in toModify)
                {
                    sb.AppendLine($"  • {old.DestinationDisplay} via {old.NextHopDisplay}");
                    sb.AppendLine($"    → {nw.DestinationDisplay} via {nw.NextHopDisplay} (接口: {nw.InterfaceAlias}, 度量: {nw.RouteMetric})");
                }
                sb.AppendLine();
            }

            if (invalidRoutes.Count > 0)
            {
                sb.AppendLine($"跳过无效项：{invalidRoutes.Count} 条");
                foreach (var item in invalidRoutes)
                    sb.AppendLine($"  - {item}");
                sb.AppendLine();
            }

            sb.AppendLine("确定要导入吗？导入后将标记为待更改，需点击「应用更改」写入系统。");

            var result = MessageBox.Show(sb.ToString(), "导入预览", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (result != MessageBoxResult.Yes) return;

            // --- 执行导入 ---
            foreach (var (_, nw) in toModify)
            {
                var keyMatch = _allRoutes.FirstOrDefault(r => MatchBusinessKey(r, nw));
                if (keyMatch != null)
                {
                    keyMatch.AddressFamily = nw.AddressFamily;
                    keyMatch.DestinationPrefix = nw.DestinationPrefix;
                    keyMatch.NextHop = nw.NextHop;
                    keyMatch.IsDynamicGateway = nw.IsDynamicGateway;
                    keyMatch.InterfaceAlias = nw.InterfaceAlias;
                    keyMatch.InterfaceIndex = nw.InterfaceIndex;
                    keyMatch.RouteMetric = nw.RouteMetric;

                    if (keyMatch.Status != ChangeStatus.Added)
                        keyMatch.Status = ChangeStatus.Modified;
                }
            }

            foreach (var r in toAdd)
            {
                r.Status = ChangeStatus.Added;
                _allRoutes.Add(r);
                _originalSnapshots[r] = null;
            }

            _routeView?.Refresh();
            UpdateCount();

            var msg = $"导入完成：新增 {toAdd.Count} 条，修改 {toModify.Count} 条，跳过 {skipped} 条。";
            msg += "\n\n请点击「应用更改」将修改写入系统。";

            CopyableMessageBox.Show(msg, "导入完成", MessageBoxImage.Information);
            SetStatus(msg);
        }
        catch (Exception ex)
        {
            CopyableMessageBox.Show($"导入失败：{ex.Message}", "错误", MessageBoxImage.Error);
        }
    }

    // --- 路由测试 ---

    private async void BtnRouteTest_Click(object sender, RoutedEventArgs e)
    {
        string target = TxtTestTarget.Text?.Trim() ?? "";
        string source = TxtTestSource.Text?.Trim() ?? "";
        if (string.IsNullOrEmpty(target))
        {
            CopyableMessageBox.Show("请输入目标 IP 地址或域名。", "提示", MessageBoxImage.Information);
            return;
        }
        if (!string.IsNullOrEmpty(source) && !System.Net.IPAddress.TryParse(source, out _))
        {
            CopyableMessageBox.Show("源地址必须是有效 IP。", "提示", MessageBoxImage.Warning);
            return;
        }

        TxtTestResult.Text = $"正在测试到 {target} 的路由...";

        try
        {
            var result = await Task.Run(() =>
            {
                var sb = new StringBuilder();

                // 1. 解析域名
                string ip = target;
                if (!System.Net.IPAddress.TryParse(target, out _))
                {
                    try
                    {
                        var addresses = System.Net.Dns.GetHostAddresses(target);
                        if (addresses.Length == 0)
                            return $"无法解析域名：{target}";
                        ip = addresses[0].ToString();
                        sb.AppendLine($"域名解析：{target} -> {ip}");
                        sb.AppendLine();
                    }
                    catch
                    {
                        return $"无法解析域名：{target}";
                    }
                }

                // 2. 查找匹配路由
                string localArg = string.IsNullOrEmpty(source) ? "" : $" -LocalIPAddress '{ProcessRunner.EscapePsSingleQuoted(source)}'";
                string routeScript =
                    $"Find-NetRoute -RemoteIPAddress '{ProcessRunner.EscapePsSingleQuoted(ip)}'{localArg} | " +
                    "Select-Object InterfaceAlias, InterfaceIndex, NextHop, RouteMetric | " +
                    "ConvertTo-Csv -NoTypeInformation";
                string routeError;
                string routeOutput = RunPowerShell(routeScript, out routeError, 15000);

                if (!string.IsNullOrEmpty(routeError) && routeError.IndexOf("警告", StringComparison.OrdinalIgnoreCase) < 0 && routeError.IndexOf("Warning", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    sb.AppendLine($"路由查询失败：{routeError.Trim()}");
                    if (routeError.IndexOf("1231", StringComparison.Ordinal) >= 0
                        || routeError.IndexOf("network location cannot be reached", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        sb.AppendLine("这不是目标地址写错。Windows 错误 1231 表示：从该源地址所在网卡出发，没有到达目标的可用路由（IPv6 常见于该卡没有生效 ::/0，或下一跳邻居不可达）。ipconfig 里有默认网关不代表可以发包。");
                    }
                }
                else
                {
                    var lines = routeOutput.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    if (lines.Length >= 2)
                    {
                        string[] headers = ParseCsvLine(lines[0]);
                        int idxAlias = Array.IndexOf(headers, "InterfaceAlias");
                        int idxIdx = Array.IndexOf(headers, "InterfaceIndex");
                        int idxHop = Array.IndexOf(headers, "NextHop");
                        int idxMetric = Array.IndexOf(headers, "RouteMetric");

                        for (int i = 1; i < lines.Length; i++)
                        {
                            string[] values = ParseCsvLine(lines[i]);
                            if (values.Length < 2) continue;

                            string alias = idxAlias >= 0 && idxAlias < values.Length ? values[idxAlias] : "";
                            string idx = idxIdx >= 0 && idxIdx < values.Length ? values[idxIdx] : "";
                            string hop = idxHop >= 0 && idxHop < values.Length ? values[idxHop] : "";
                            string metric = idxMetric >= 0 && idxMetric < values.Length ? values[idxMetric] : "";

                            sb.AppendLine($"匹配路由：接口={alias} (索引 {idx})  下一跳={hop}  度量={metric}");
                        }
                    }
                    else
                    {
                        sb.AppendLine("未找到匹配路由。");
                    }
                }

                sb.AppendLine();

                // 3. Ping 测试
                if (!string.IsNullOrEmpty(source))
                    AppendSourcePathDiagnostics(sb, source);

                string pingOutput;
                string pingError;
                if (!string.IsNullOrEmpty(source))
                {
                    pingOutput = ProcessRunner.Run("ping.exe", new[] { "-n", "4", "-S", source, ip }, out pingError, 20000);
                    if (!string.IsNullOrWhiteSpace(pingError))
                        sb.AppendLine(pingError.Trim());
                    if (!string.IsNullOrWhiteSpace(pingOutput))
                        sb.AppendLine(pingOutput.Trim());
                    return sb.ToString().Trim();
                }

                string pingScript = $"Test-Connection -ComputerName '{ProcessRunner.EscapePsSingleQuoted(ip)}' -Count 4 -ErrorAction SilentlyContinue | Select-Object ResponseTime | ConvertTo-Csv -NoTypeInformation";
                pingOutput = RunPowerShell(pingScript, out pingError, 20000);

                if (!string.IsNullOrEmpty(pingError) && pingError.IndexOf("警告", StringComparison.OrdinalIgnoreCase) < 0 && pingError.IndexOf("Warning", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    sb.AppendLine($"Ping 失败：{pingError.Trim()}");
                }
                else
                {
                    var lines = pingOutput.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    var latencies = new List<int>();
                    if (lines.Length >= 2)
                    {
                        int idxLatency = Array.IndexOf(ParseCsvLine(lines[0]), "ResponseTime");
                        for (int i = 1; i < lines.Length; i++)
                        {
                            string[] values = ParseCsvLine(lines[i]);
                            if (idxLatency >= 0 && idxLatency < values.Length && int.TryParse(values[idxLatency], out int lat))
                                latencies.Add(lat);
                        }
                    }

                    if (latencies.Count > 0)
                    {
                        sb.AppendLine($"Ping 测试：发送 4，收到 {latencies.Count}");
                        sb.AppendLine($"  延迟  最小={latencies.Min()}ms  平均={(int)latencies.Average()}ms  最大={latencies.Max()}ms");
                    }
                    else
                    {
                        sb.AppendLine("Ping 无响应（目标不可达或被防火墙拦截）。");
                    }
                }

                return sb.ToString().Trim();
            });

            TxtTestResult.Text = result;
            SetStatus($"路由测试完成：{target}");
        }
        catch (Exception ex)
        {
            TxtTestResult.Text = $"测试失败：{ex.Message}";
        }
    }

    private static string RunPowerShell(string script, out string error, int timeoutMs)
        => ProcessRunner.RunPowerShell(script, out error, timeoutMs);

    private static string[] ParseCsvLine(string line) => CsvParser.ParseLine(line);

    // --- 复制 ---

    private void MenuCopyAllTest_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(TxtTestResult.Text))
            Clipboard.SetText(TxtTestResult.Text);
    }

    private void MenuCopySelectedTest_Click(object sender, RoutedEventArgs e)
    {
        string text = !string.IsNullOrEmpty(TxtTestResult.SelectedText)
            ? TxtTestResult.SelectedText
            : TxtTestResult.Text;
        if (!string.IsNullOrEmpty(text))
            Clipboard.SetText(text);
    }

    // --- 工具 ---

    private static bool MatchBusinessKey(RouteEntry a, RouteEntry b)
    {
        bool sameBase = a.AddressFamily == b.AddressFamily
            && a.DestinationPrefix == b.DestinationPrefix
            && string.Equals(a.InterfaceAlias, b.InterfaceAlias, StringComparison.OrdinalIgnoreCase);

        if (!sameBase)
            return false;

        // A dynamic route's next hop changes by design and therefore is not part of
        // its business identity. Manual routes retain the original next-hop key.
        if (a.IsDynamicGateway || b.IsDynamicGateway)
            return true;

        return a.NextHop == b.NextHop;
    }


    private static void AppendSourcePathDiagnostics(StringBuilder sb, string source)
    {
        sb.AppendLine("源地址诊断：");
        string safeSrc = ProcessRunner.EscapePsSingleQuoted(source);
        string script =
            "$src='" + safeSrc + "'; " +
            "$a=Get-NetIPAddress -IPAddress $src -ErrorAction SilentlyContinue | Select-Object -First 1; " +
            "if(-not $a){'NOADDR';return}; " +
            "$family=if($a.AddressFamily -eq 23 -or [string]$a.AddressFamily -eq 'IPv6'){'IPv6'}else{'IPv4'}; " +
            "$def=if($family -eq 'IPv6'){'::/0'}else{'0.0.0.0/0'}; " +
            "'ADDR|'+$a.InterfaceAlias+'|'+$a.InterfaceIndex+'|'+$a.AddressState+'|'+$a.PrefixLength+'|'+$family; " +
            "$routes=@(Get-NetRoute -InterfaceAlias $a.InterfaceAlias -DestinationPrefix $def -ErrorAction SilentlyContinue); " +
            "if($routes.Count -eq 0){'NOROUTE|'+$def}else{foreach($r in $routes){'ROUTE|'+$r.DestinationPrefix+'|'+$r.NextHop+'|'+$r.RouteMetric+'|'+$r.InterfaceAlias}}; " +
            "$hop=($routes | Select-Object -First 1).NextHop; " +
            "if($hop -and $hop -ne '::' -and $hop -ne '0.0.0.0'){ $n=Get-NetNeighbor -InterfaceAlias $a.InterfaceAlias -IPAddress $hop -ErrorAction SilentlyContinue | Select-Object -First 1; if($n){'NEI|'+$n.IPAddress+'|'+$n.LinkLayerAddress+'|'+$n.State}else{'NEI|'+$hop+'||missing'} }";

        string error;
        string output = RunPowerShell(script, out error, 15000);
        if (!string.IsNullOrWhiteSpace(error)
            && error.IndexOf("Warning", StringComparison.OrdinalIgnoreCase) < 0
            && error.IndexOf("警告", StringComparison.OrdinalIgnoreCase) < 0)
        {
            sb.AppendLine("源路径诊断失败：" + error.Trim());
        }

        bool sawRoute = false;
        string? ifIndex = null;
        string? hop = null;
        foreach (var raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string line = raw.Trim();
            if (line == "NOADDR")
            {
                sb.AppendLine("本机没有这个源地址：" + source);
                return;
            }
            var parts = line.Split('|');
            if (parts[0] == "ADDR" && parts.Length >= 6)
            {
                ifIndex = parts[2];
                sb.AppendLine($"源地址 {source}  网卡 {parts[1]} (#{parts[2]})  状态 {parts[3]}  /{parts[4]}  {parts[5]}");
                if (parts[3].IndexOf("Deprecated", StringComparison.OrdinalIgnoreCase) >= 0)
                    sb.AppendLine("该地址已 Deprecated（隐私地址过期），Windows 可能拒绝用它发包。请换同网卡上 Preferred 的 IPv6。");
            }
            else if (parts[0] == "NOROUTE" && parts.Length >= 2)
            {
                sb.AppendLine("该网卡运行表里没有 {parts[1]}。ipconfig 的默认网关可能没有被安装成可用路由。");
            }
            else if (parts[0] == "ROUTE" && parts.Length >= 5)
            {
                sawRoute = true;
                hop = parts[2];
                sb.AppendLine($"默认路由 {parts[1]} via {parts[2]}  metric {parts[3]}  ({parts[4]})");
            }
            else if (parts[0] == "NEI" && parts.Length >= 4)
            {
                sb.AppendLine($"下一跳邻居 {parts[1]}  MAC={parts[2]}  状态 {parts[3]}");
                if (parts[3].IndexOf("Unreachable", StringComparison.OrdinalIgnoreCase) >= 0
                    || parts[3].IndexOf("Incomplete", StringComparison.OrdinalIgnoreCase) >= 0
                    || parts[3] == "missing")
                    sb.AppendLine("下一跳不可达。改跃点没用；需要先 ping 通网关。链路本地网关必须带 %接口索引。");
            }
        }

        if (!sawRoute)
            sb.AppendLine("结论：这张卡没有可用默认路由，所以会 Find-NetRoute 1231 / ping 一般故障。");
        if (!string.IsNullOrEmpty(hop) && hop.StartsWith("fe80:", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(ifIndex))
            sb.AppendLine("请先测网关：ping " + hop + "%" + ifIndex + " （%后是接口索引，必须带）。若不通，可把下一跳改成路由器全局 IPv6。");

        sb.AppendLine();
    }

    private void SetStatus(string msg)
    {
        if (Window.GetWindow(this) is MainWindow mw) mw.SetStatus(msg);
    }
}
