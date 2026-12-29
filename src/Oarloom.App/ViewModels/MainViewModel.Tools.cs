using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Oarloom.App.Models;
using Oarloom.App.Services;
using Oarloom.App.ViewModels.Tabs;
using Oarloom.Core.Abstractions;
using Oarloom.Core.Design;
using Oarloom.Core.Drivers;
using Oarloom.Core.Query;

namespace Oarloom.App.ViewModels;

/// <summary>主界面上的工具类功能：复制表、在数据库中查找、运行 SQL 文件、导入向导。</summary>
public partial class MainViewModel
{
    /// <summary>由视图注入：弹出运行 SQL 文件 / 导入向导窗口。</summary>
    public Func<RunSqlFileViewModel, Task>? ShowRunSqlFile { get; set; }
    public Func<ImportWizardViewModel, Task>? ShowImportWizard { get; set; }

    // ================= 保存的查询 =================

    /// <summary>双击树上「查询」里的一项：打开这个 .sql 文件（已经打开的就切过去）。</summary>
    public async Task OpenSavedQueryAsync(ObjectNode node)
    {
        if (node.FilePath is null || node.Profile is null) return;
        if (Tabs.OfType<QueryTab>().FirstOrDefault(t => string.Equals(t.FilePath, node.FilePath, StringComparison.OrdinalIgnoreCase)) is { } opened)
        {
            SelectedTab = opened;
            return;
        }
        await NewQueryAsync(node);
        if (SelectedTab is QueryTab tab) tab.OpenFrom(node.FilePath);
    }

    /// <summary>「查询」节点右键：重命名。</summary>
    [RelayCommand]
    public async Task RenameSavedQueryAsync(ObjectNode? node)
    {
        node ??= SelectedNode;
        if (node?.Kind != DbObjectKind.Query || node.FilePath is null || Prompt is null) return;
        var name = (await Prompt("重命名查询", "新名称：", node.Name))?.Trim();
        if (string.IsNullOrEmpty(name) || name == node.Name) return;
        var target = QueryStore.PathFor(node.Profile!, node.Database, node.Schema, name);
        try
        {
            System.IO.File.Move(node.FilePath, target, overwrite: false);
            foreach (var tab in Tabs.OfType<QueryTab>().Where(t => string.Equals(t.FilePath, node.FilePath, StringComparison.OrdinalIgnoreCase)))
                tab.FilePath = target;
            Status = $"已重命名为「{name}」";
            await RefreshQueryFolderAsync(node.Profile!.Id, node.Database, node.Schema);
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("重命名失败", ex.GetBaseException().Message);
        }
    }

    /// <summary>「查询」节点右键：删除文件。</summary>
    [RelayCommand]
    public async Task DeleteSavedQueryAsync(ObjectNode? node)
    {
        node ??= SelectedNode;
        if (node?.Kind != DbObjectKind.Query || node.FilePath is null) return;
        if (!await AskAsync("删除查询", $"确定要删除查询「{node.Name}」吗？\n文件将从磁盘上删除。")) return;
        try
        {
            System.IO.File.Delete(node.FilePath);
            Status = $"已删除查询「{node.Name}」";
            await RefreshQueryFolderAsync(node.Profile!.Id, node.Database, node.Schema);
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("删除失败", ex.GetBaseException().Message);
        }
    }

    // ================= 复制表 =================

    [RelayCommand]
    public Task CopyTableWithDataAsync(ObjectNode? node) => CopyTableAsync(node, withData: true);

    [RelayCommand]
    public Task CopyTableStructureAsync(ObjectNode? node) => CopyTableAsync(node, withData: false);

    /// <summary>复制表：新表名取「原名_copy1」，已存在就递增。</summary>
    public async Task<string?> CopyTableAsync(ObjectNode? node, bool withData)
    {
        node ??= Objects.Selected ?? SelectedNode;
        if (node?.Kind != DbObjectKind.Table || node.Profile is null) return null;
        var profile = node.Profile;
        var drv = DriverRegistry.Get(profile.Engine);
        var siblings = node.Parent?.Children.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? new HashSet<string>();
        var n = 1;
        while (siblings.Contains($"{node.Name}_copy{n}")) n++;
        var target = $"{node.Name}_copy{n}";

        Status = $"正在复制表「{node.Name}」…";
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var statements = await _connections.RunAsync(profile, node.Database, c =>
                TableCopier.CopyAsync(drv, c, node.Database ?? "", node.Schema, node.Name, target, withData));
            foreach (var sql in statements) HistoryLog.Add(profile, node.Schema ?? node.Database, sql, sw.Elapsed);
            Status = $"已复制表「{node.Name}」为「{target}」{(withData ? "（结构和数据）" : "（仅结构）")}";
            await RefreshContainerAsync(node, target);
            return target;
        }
        catch (Exception ex)
        {
            AppLog.Error("复制表", ex);
            await ShowErrorAsync("复制表失败", ex.GetBaseException().Message);
            return null;
        }
    }

    // ================= 在数据库中查找 =================

    [RelayCommand]
    public void FindInDatabase(ObjectNode? node)
    {
        node ??= Objects.Selected ?? SelectedNode ?? Objects.Container;
        var container = node?.Container ?? Objects.Container;
        if (container?.Profile is null) { Status = "请先在左侧选择一个数据库或模式"; return; }
        if (IsKeyValueNode(container)) return;
        var tab = new FindInDatabaseTab(container) { OpenHit = OpenSearchHitAsync };
        if (ActivateExisting(tab.Key)) return;
        AddTab(tab);
    }

    /// <summary>打开查找结果：数据结果带上匹配条件打开表，结构结果直接打开表。</summary>
    private async Task OpenSearchHitAsync(FindInDatabaseTab find, SearchHit hit)
    {
        var tableNode = await FindTableNodeAsync(find.Container, hit.Table);
        if (tableNode is null) { Status = $"对象树里找不到「{hit.Table}」，请刷新后重试"; return; }
        var tab = new TableDataTab(tableNode) { Confirm = Confirm, Alert = Alert };
        if (Tabs.FirstOrDefault(t => t.Key == tab.Key) is TableDataTab existing)
        {
            tab = existing;
            SelectedTab = existing;
        }
        else
        {
            AddTab(tab);
        }
        if (hit.Where is not null)
        {
            if (!await tab.ConfirmDiscardAsync()) return;
            tab.Filters.Clear();
            tab.FilterSqlMode = true;
            tab.WhereClause = hit.Where;
            tab.ShowFilterSort = true;
            await tab.ApplyFilterCommand.ExecuteAsync(null);
        }
        else if (tab.Rows.Count == 0)
        {
            await tab.LoadAsync();
        }
    }

    /// <summary>在容器下找表 / 视图节点（必要时展开「表」「视图」分组）。</summary>
    public static async Task<ObjectNode?> FindTableNodeAsync(ObjectNode container, string name)
    {
        await container.LoadAsync();
        foreach (var folder in container.Children.Where(c => c.Kind is DbObjectKind.TableFolder or DbObjectKind.ViewFolder).ToList())
        {
            await folder.LoadAsync();
            if (folder.Children.FirstOrDefault(c => c.IsTableLike && c.Name == name) is { } hit) return hit;
        }
        return null;
    }

    // ================= 运行 SQL 文件 =================

    [RelayCommand]
    public async Task RunSqlFileAsync(ObjectNode? node)
    {
        node ??= SelectedNode ?? Objects.Container;
        if (node?.Profile is null || ShowRunSqlFile is null) { Status = "请先选择一个连接或数据库"; return; }
        if (IsKeyValueNode(node)) return;
        var profile = node.Profile;
        var hasSchemaLayer = profile.Engine.HasSchemaLayer();
        string? database = node.Kind == DbObjectKind.Connection ? profile.Database : node.Database;
        string? schema = hasSchemaLayer ? node.Container?.Schema ?? node.Schema : null;
        var vm = new RunSqlFileViewModel(profile, database, schema);
        vm.Completed = () => _ = RefreshAfterScriptAsync(node);
        await ShowRunSqlFile(vm);
    }

    private async Task RefreshAfterScriptAsync(ObjectNode node)
    {
        try
        {
            // 脚本可能建了表、库：刷新用户选的那一层（没展开过的不用刷）
            if (node.Children.Any(c => !c.IsPlaceholder)) await node.RefreshAsync();
            var folder = node.Container?.Children.FirstOrDefault(c => c.Kind == DbObjectKind.TableFolder);
            if (folder is not null && folder.Children.Any(c => !c.IsPlaceholder)) await folder.RefreshAsync();
        }
        catch (Exception ex)
        {
            AppLog.Error("运行 SQL 文件后刷新", ex);
        }
    }

    // ================= 导入向导 =================

    [RelayCommand]
    public async Task ImportWizardAsync(object? parameter)
    {
        ObjectNode? container;
        string? targetTable = null;
        TableDataTab? dataTab = null;
        switch (parameter)
        {
            case TableDataTab tab:
                dataTab = tab;
                container = null;
                break;
            case ObjectNode n:
                container = n.Container;
                if (n.Kind == DbObjectKind.Table) targetTable = n.Name;
                break;
            default:
                var sel = Objects.Selected ?? SelectedNode;
                container = sel?.Container ?? Objects.Container;
                if (sel?.Kind == DbObjectKind.Table) targetTable = sel.Name;
                break;
        }

        ConnectionProfile profile;
        string database;
        string? schema;
        if (dataTab is not null)
        {
            (profile, database, schema, targetTable) = (dataTab.Profile, dataTab.Database, dataTab.Schema, dataTab.TableName);
        }
        else
        {
            if (container?.Profile is null) { Status = "请先选择一个数据库或表"; return; }
            if (IsKeyValueNode(container)) return;
            (profile, database, schema) = (container.Profile, container.Database ?? "", container.Schema);
        }
        if (ShowImportWizard is null) return;

        var drv = DriverRegistry.Get(profile.Engine);
        IReadOnlyList<string> tables;
        try
        {
            tables = (await _connections.RunAsync(profile, database, c => drv.ListTablesAsync(c, database, schema)))
                .Where(t => !t.Kind.Contains("VIEW", StringComparison.OrdinalIgnoreCase)).Select(t => t.Name).ToList();
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("读取表列表失败", ex.GetBaseException().Message);
            return;
        }

        var wizard = new ImportWizardViewModel(profile, database, schema, tables, targetTable)
        {
            DescribeTable = table => _connections.RunAsync(profile, database, c => drv.DescribeTableAsync(c, database, schema, table))
        };
        wizard.Completed = table => _ = AfterImportAsync(profile, database, schema, table, container);
        await ShowImportWizard(wizard);
    }

    private async Task AfterImportAsync(ConnectionProfile profile, string database, string? schema, string table, ObjectNode? container)
    {
        try
        {
            var folder = container?.Children.FirstOrDefault(c => c.Kind == DbObjectKind.TableFolder);
            if (folder is not null && folder.Children.Any(c => !c.IsPlaceholder)) await folder.RefreshAsync();
            // 已打开的这张表的数据页重新载入，马上能看到导入结果
            foreach (var tab in Tabs.OfType<TableDataTab>().Where(t => t.Profile.Id == profile.Id && t.Database == database && t.Schema == schema && t.TableName == table))
                if (!tab.HasChanges) await tab.LoadAsync();
        }
        catch (Exception ex)
        {
            AppLog.Error("导入后刷新", ex);
        }
    }
}
