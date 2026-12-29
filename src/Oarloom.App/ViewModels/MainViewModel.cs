using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oarloom.App.Models;
using Oarloom.App.Services;
using Oarloom.App.ViewModels.Tabs;
using System.IO;
using Oarloom.Core.Abstractions;
using Oarloom.Core.Drivers;

namespace Oarloom.App.ViewModels;

/// <summary>
/// 主窗口。交互约定：
///   单击树节点 —— 右侧「对象」页切到该节点所在容器的对象清单，信息窗格显示该对象属性；
///   双击 —— 连接/库/分组展开或收起（未打开的先打开），表/视图打开数据页；
///   右键 —— 按节点类型弹出对应菜单（菜单由视图层按下面这些命令拼装）。
/// </summary>
public partial class MainViewModel : ViewModelBase
{
    private readonly ConnectionManager _connections = new();
    private readonly ProfileStore _store = new();

    public ObservableCollection<ObjectNode> Tree { get; } = new();
    public ObservableCollection<TabBase> Tabs { get; } = new();
    public ObjectsTab Objects { get; }
    public InfoPaneViewModel Info { get; } = new();

    [ObservableProperty] private ObjectNode? _selectedNode;
    [ObservableProperty] private TabBase? _selectedTab;
    [ObservableProperty] private string _status = "就绪";
    [ObservableProperty] private string _connectionInfo = "";
    [ObservableProperty] private string _memoryInfo = "";
    [ObservableProperty] private string _navFilter = "";
    [ObservableProperty] private bool _showInfoPane;
    [ObservableProperty] private bool _showNavPane = true;

    // ---------- 由视图注入的对话框能力（ViewModel 不引用任何窗口类型，保持可测试） ----------
    public Func<ConnectionProfile?, Task<ConnectionProfile?>>? ConnectionDialogFactory { get; set; }
    public Func<string, string, Task<bool>>? Confirm { get; set; }
    public Func<string, string, string, Task<string?>>? Prompt { get; set; }
    public Func<string, string, Task>? Alert { get; set; }
    public Func<string, Task>? CopyText { get; set; }
    public Func<ExportWizardViewModel, Task>? ShowExportWizard { get; set; }
    /// <summary>选择保存位置（建议文件名），返回本地路径；取消返回 null。</summary>
    public Func<string, Task<string?>>? PickSaveSqlFile { get; set; }
    /// <summary>由视图注入：通用保存文件（标题, 建议文件名, 扩展名, 类型说明）与打开文件（标题, 通配符）。</summary>
    public Func<string, string, string, string, Task<string?>>? PickSaveFile { get; set; }
    public Func<string, IReadOnlyList<string>, Task<string?>>? PickOpenFile { get; set; }
    public Action? ExitAction { get; set; }

    public MainViewModel()
    {
        Objects = new ObjectsTab(LoadObjectsAsync);
        Objects.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ObjectsTab.Selected) && Objects.Selected is { } sel) ShowInfo(sel);
        };
        Tabs.Add(Objects);
        SelectedTab = Objects;

        ObjectNode.ErrorReporter = (node, ex) =>
        {
            Status = $"{node.Name} 打开失败：{ex.GetBaseException().Message}";
            _ = ShowErrorAsync(node.Kind == DbObjectKind.Connection ? "连接失败" : "打开失败", ex.GetBaseException().Message);
        };

        foreach (var p in _store.Load()) Tree.Add(BuildConnectionNode(p));
    }

    /// <summary>
    /// 状态栏右下角实时显示本进程内存。
    /// 这是本项目对「不吃内存」的自我约束——指标一直摆在用户眼前，退化会立刻被看见。
    /// </summary>
    public void RefreshMemoryInfo()
    {
        // 进程占用里包含运行时、渲染、字体等固定开销；括号里是真正的数据占用，出问题时看这个更有意义
        var working = Environment.WorkingSet / 1024.0 / 1024.0;
        var managed = GC.GetTotalMemory(false) / 1024.0 / 1024.0;
        MemoryInfo = $"内存 {working:F0} MB（数据 {managed:F0} MB）";
    }

    /// <summary>关掉大页签后主动回收一次：翻过大表之后堆里会留下一大块，不回收的话内存看着一直很高。</summary>
    private static void TrimMemory()
    {
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: true);
    }

    // ================= 树的构建（全部懒加载） =================

    private ObjectNode BuildConnectionNode(ConnectionProfile profile)
    {
        var node = new ObjectNode
        {
            Name = profile.Name,
            Kind = DbObjectKind.Connection,
            Profile = profile,
            Loader = profile.Engine.IsKeyValue() ? LoadRedisDatabasesAsync : LoadDatabasesAsync
        };
        node.MarkExpandable();
        return node;
    }

    /// <summary>Redis 连接展开：列出 0~N 号库，带各自的键数。</summary>
    private async Task LoadRedisDatabasesAsync(ObjectNode node)
    {
        var profile = node.Profile!;
        var redis = await RedisConnections.GetAsync(profile);
        var dbs = await redis.ListDatabasesAsync();
        node.IsConnected = true;
        foreach (var (index, keys) in dbs)
            node.Children.Add(new ObjectNode
            {
                Name = keys > 0 ? $"db{index} ({keys:N0})" : $"db{index}",
                Kind = DbObjectKind.Database,
                Parent = node,
                Profile = profile,
                Database = $"db{index}",
                RowCount = keys
            });
        ApplyTreeFilter();
    }

    /// <summary>打开 Redis 键浏览页（双击库节点）。</summary>
    public async Task OpenRedisKeysAsync(ObjectNode node)
    {
        var tab = new RedisKeysTab(node) { Confirm = Confirm, Prompt = Prompt, Alert = Alert };
        if (ActivateExisting(tab.Key)) return;
        AddTab(tab);
        await tab.LoadAsync();
    }

    /// <summary>打开 Redis 命令行。</summary>
    [RelayCommand]
    public void OpenRedisConsole(ObjectNode? node)
    {
        node ??= SelectedNode;
        if (node?.Profile is null || !node.Profile.Engine.IsKeyValue()) return;
        var db = int.TryParse(node.Database?.TrimStart('d', 'b'), out var i) ? i : 0;
        var tab = new RedisConsoleTab(node.Profile, db);
        if (ActivateExisting(tab.Key)) return;
        AddTab(tab);
    }

    private async Task LoadDatabasesAsync(ObjectNode node)
    {
        var profile = node.Profile!;
        var drv = DriverRegistry.Get(profile.Engine);
        // 连接级会话用配置里的初始库（可能为空）
        var dbs = await _connections.RunAsync(profile, profile.Database, c => drv.ListDatabasesAsync(c));
        node.IsConnected = true;

        foreach (var db in dbs)
        {
            var dbNode = new ObjectNode
            {
                Name = db.Name,
                Kind = DbObjectKind.Database,
                Parent = node,
                Profile = profile,
                Database = db.Name,
                Loader = profile.Engine.HasSchemaLayer() ? LoadSchemasAsync : LoadFoldersAsync
            };
            dbNode.MarkExpandable();
            node.Children.Add(dbNode);
        }
        ApplyTreeFilter();
        UpdateConnectionInfo();
    }

    private async Task LoadSchemasAsync(ObjectNode node)
    {
        var profile = node.Profile!;
        var drv = DriverRegistry.Get(profile.Engine);
        var schemas = await _connections.RunAsync(profile, node.Database, c => drv.ListSchemasAsync(c, node.Database!));
        node.IsConnected = true;

        foreach (var s in schemas)
        {
            var sNode = new ObjectNode
            {
                Name = s.Name,
                Kind = DbObjectKind.Schema,
                Parent = node,
                Profile = profile,
                Database = node.Database,
                Schema = s.Name,
                Loader = LoadFoldersAsync
            };
            sNode.MarkExpandable();
            node.Children.Add(sNode);
        }
        ApplyTreeFilter();
        await RefreshObjectsIfShowing(node);
    }

    /// <summary>「查询」分组：列出本机保存的 .sql 文件。</summary>
    private Task LoadSavedQueriesAsync(ObjectNode node)
    {
        foreach (var file in QueryStore.List(node.Profile!, node.Database, node.Schema))
            node.Children.Add(new ObjectNode
            {
                Name = Path.GetFileNameWithoutExtension(file),
                Kind = DbObjectKind.Query,
                Parent = node,
                Profile = node.Profile,
                Database = node.Database,
                Schema = node.Schema,
                FilePath = file
            });
        ApplyTreeFilter();
        return Task.CompletedTask;
    }

    /// <summary>刷新某个库 / 模式下的「查询」分组（保存查询之后调用）。</summary>
    public async Task RefreshQueryFolderAsync(Guid profileId, string? database, string? schema)
    {
        IEnumerable<ObjectNode> All(IEnumerable<ObjectNode> nodes) => nodes.SelectMany(n => new[] { n }.Concat(All(n.Children)));
        foreach (var folder in All(Tree).Where(n => n.Kind == DbObjectKind.QueryFolder && n.Profile?.Id == profileId
                                                    && n.Database == database && n.Schema == schema).ToList())
            if (folder.Children.Any(c => !c.IsPlaceholder)) await folder.RefreshAsync();
    }

    /// <summary>建「表 / 视图 / 函数」分组。</summary>
    private async Task LoadFoldersAsync(ObjectNode node)
    {
        var profile = node.Profile!;
        if (node.Kind == DbObjectKind.Database)
        {
            // 库节点在这里真正「打开」：先建会话，连不上就让展开失败
            await _connections.RunAsync(profile, node.Database, _ => Task.CompletedTask);
            node.IsConnected = true;
        }

        ObjectNode Folder(string name, DbObjectKind kind, ObjectCategory cat)
        {
            var f = new ObjectNode
            {
                Name = name, Kind = kind, Parent = node, Profile = profile,
                Database = node.Database, Schema = node.Schema,
                Loader = n => LoadFolderChildrenAsync(n, cat)
            };
            f.MarkExpandable();
            return f;
        }

        node.Children.Add(Folder("表", DbObjectKind.TableFolder, ObjectCategory.Tables));
        node.Children.Add(Folder("视图", DbObjectKind.ViewFolder, ObjectCategory.Views));
        if (profile.Engine != DbEngine.Sqlite)
            node.Children.Add(Folder("函数", DbObjectKind.FunctionFolder, ObjectCategory.Functions));

        // 「查询」：本机保存的 .sql（放在库节点下）
        var queries = new ObjectNode
        {
            Name = "查询", Kind = DbObjectKind.QueryFolder, Parent = node, Profile = profile,
            Database = node.Database, Schema = node.Schema, Loader = LoadSavedQueriesAsync
        };
        queries.MarkExpandable();
        node.Children.Add(queries);
        ApplyTreeFilter();
        await RefreshObjectsIfShowing(node);
    }

    private async Task LoadFolderChildrenAsync(ObjectNode folder, ObjectCategory category)
    {
        var container = folder.Parent!;
        foreach (var n in await LoadObjectsAsync(container, category, folder))
            folder.Children.Add(n);
        ApplyTreeFilter();
    }

    private Task<IReadOnlyList<ObjectNode>> LoadObjectsAsync(ObjectNode container, ObjectCategory category) =>
        LoadObjectsAsync(container, category, container);

    /// <summary>取某个容器下的一类对象。树的分组和「对象」页共用这一个入口。</summary>
    private async Task<IReadOnlyList<ObjectNode>> LoadObjectsAsync(ObjectNode container, ObjectCategory category, ObjectNode parent)
    {
        var profile = container.Profile!;
        var drv = DriverRegistry.Get(profile.Engine);
        var db = container.Database!;
        var schema = container.Schema;

        if (category == ObjectCategory.Functions)
        {
            var routines = await _connections.RunAsync(profile, db, c => drv.ListRoutinesAsync(c, db, schema));
            return routines.Select(r => new ObjectNode
            {
                Name = r.Name,
                Kind = r.Kind == "PROCEDURE" ? DbObjectKind.Procedure : DbObjectKind.Function,
                Parent = parent, Profile = profile, Database = db, Schema = schema, Routine = r
            }).ToList();
        }

        var views = category == ObjectCategory.Views;
        var tables = await _connections.RunAsync(profile, db, c => drv.ListTablesAsync(c, db, schema));
        return tables.Where(t => (t.Kind == "VIEW") == views).Select(t => new ObjectNode
        {
            Name = t.Name,
            Kind = views ? DbObjectKind.View : DbObjectKind.Table,
            Parent = parent, Profile = profile, Database = db, Schema = schema,
            RowCount = t.RowCountEstimate, Comment = t.Comment, TableInfo = t
        }).ToList();
    }

    /// <summary>库刚被打开时，如果「对象」页正停在它上面，把清单补出来。</summary>
    private async Task RefreshObjectsIfShowing(ObjectNode opened)
    {
        if (Objects.Container is { } c && (c == opened || c.DatabaseNode == opened || c.Parent == opened))
            await Objects.RefreshAsync();
        else if (SelectedNode is { } sel && (sel == opened || sel.Container == opened))
            await SyncObjectsTab(sel);
    }

    // ================= 选择联动（单击） =================

    partial void OnSelectedNodeChanged(ObjectNode? value)
    {
        OnPropertyChanged(nameof(IsRedisContext));
        OnPropertyChanged(nameof(IsSqlContext));
        if (value is null || value.IsPlaceholder) return;
        ShowInfo(value);
        UpdateConnectionInfo();
        if (value.Profile?.Engine.IsKeyValue() == true) return;   // Redis 没有表/视图这些对象页
        _ = SyncObjectsTab(value);
    }

    /// <summary>
    /// SQL 专属功能（查询、导入导出、运行脚本、在库中查找等）在 Redis 连接上没有意义。
    /// 菜单栏和快捷键不像右键菜单那样分引擎，所以这些入口统一在这里挡一道。
    /// </summary>
    private bool IsKeyValueNode(ObjectNode? node)
    {
        if (node?.Profile?.Engine.IsKeyValue() != true) return false;
        Status = "Redis 是键值库，这个功能只对 SQL 数据库有效";
        return true;
    }

    /// <summary>「查看 → 显示列类型」：数据网格列头要不要在字段名下再写一行类型。</summary>
    public bool ShowColumnTypes
    {
        get => AppSettings.Current.ShowColumnTypes;
        set
        {
            if (AppSettings.Current.ShowColumnTypes == value) return;
            AppSettings.Current.ShowColumnTypes = value;
            AppSettings.Current.Save();
            OnPropertyChanged();
            foreach (var t in Tabs.OfType<TableDataTab>()) t.RefreshHeaders();
        }
    }

    /// <summary>选中的是 Redis 连接下的节点：工具栏换成键值库那一套（键 / 命令行）。</summary>
    public bool IsRedisContext => SelectedNode?.Profile?.Engine.IsKeyValue() == true;

    /// <summary>选中的是关系库：表 / 视图 / 函数那一组按钮只在这时有意义。</summary>
    public bool IsSqlContext => !IsRedisContext;

    /// <summary>工具栏「键」：打开当前 Redis 库的键列表（选中的是连接就取 db0）。</summary>
    [RelayCommand]
    public async Task OpenRedisKeysFromToolbarAsync()
    {
        var node = SelectedNode;
        if (node?.Profile?.Engine.IsKeyValue() != true) return;
        if (node.Kind == DbObjectKind.Connection)
        {
            await node.LoadAsync();
            node = node.Children.FirstOrDefault(c => c.Kind == DbObjectKind.Database);
        }
        if (node is not null) await OpenRedisKeysAsync(node);
    }

    private Task SyncObjectsTab(ObjectNode node)
    {
        var category = node.Kind switch
        {
            DbObjectKind.TableFolder or DbObjectKind.Table => ObjectCategory.Tables,
            DbObjectKind.ViewFolder or DbObjectKind.View => ObjectCategory.Views,
            DbObjectKind.FunctionFolder or DbObjectKind.Function or DbObjectKind.Procedure => ObjectCategory.Functions,
            _ => Objects.Category
        };
        var select = node.IsTableLike || node.IsRoutine ? node.Name : null;
        return Objects.ShowAsync(node.Container, category, select);
    }

    private void UpdateConnectionInfo()
    {
        var p = SelectedNode?.Profile;
        if (p is null) { ConnectionInfo = ""; return; }
        var where = p.Engine.IsFileBased() ? p.Engine.DisplayName() : $"{p.Engine.DisplayName()}  {p.Host}:{p.Port}";
        var db = SelectedNode!.Schema is null ? SelectedNode.Database : $"{SelectedNode.Database}.{SelectedNode.Schema}";
        ConnectionInfo = $"{p.Name}   {where}{(db is null ? "" : $"   {db}")}";
    }

    /// <summary>
    /// 详情侧栏显示对象的来源路径、元数据和 DDL。
    /// 状态栏中间的位置层级也在这里一起更新。
    /// </summary>
    private void ShowInfo(ObjectNode node)
    {
        var p = node.Profile;
        if (p is null) { Info.Clear(); Breadcrumb.Clear(); return; }
        // Redis 没有驱动，取 DDL 的那几个分支也用不到，所以按需再取，别在入口就要
        var drv = p.Engine.IsKeyValue() ? null : DriverRegistry.Get(p.Engine);

        var path = new List<InfoPathItem>();
        if (node.Kind != DbObjectKind.Connection)
            path.Add(new InfoPathItem(p.Name, "", EngineBadgeOf(p), EngineColorOf(p)));
        if (node.Database is not null && node.Kind != DbObjectKind.Database)
            path.Add(new InfoPathItem(node.Database, "ImgDatabase"));
        if (node.Schema is not null && node.Kind != DbObjectKind.Schema)
            path.Add(new InfoPathItem(node.Schema, "ImgSchema"));

        Breadcrumb.Clear();
        Breadcrumb.Add(new InfoPathItem(p.Name, "", EngineBadgeOf(p), EngineColorOf(p)));
        if (node.Database is not null) Breadcrumb.Add(new InfoPathItem(node.Database, "ImgDatabase"));
        if (node.Schema is not null) Breadcrumb.Add(new InfoPathItem(node.Schema, "ImgSchema"));

        void Show(string subtitle, (string, string?)[] items, Func<Task<string>>? ddl) =>
            Info.Show(node.Name, subtitle, node.IconKey, node.IconBrushKey, items, ddl, path,
                node.ImageKey, node.IsConnectionNode ? node.EngineBadge : null, node.IsConnectionNode ? node.EngineColor : null);

        var t = node.TableInfo;
        switch (node.Kind)
        {
            case DbObjectKind.Connection:
                Show(p.Engine.DisplayName(),
                    p.Engine.IsFileBased()
                        ? new[] { ("文件", (string?)p.Database),
                                  ("大小", System.IO.File.Exists(p.Database) ? Oarloom.Core.Drivers.SqliteDriver.FormatSize(new System.IO.FileInfo(p.Database).Length) : "文件不存在"),
                                  ("SQLite 版本", _connections.ServerVersion(p.Id)),
                                  ("状态", node.IsConnected ? "已打开" : "已关闭") }
                        : new[] { ("主机", (string?)p.Host), ("端口", p.Port.ToString()), ("用户名", p.User),
                                  ("初始数据库", p.Database), ("服务器版本", _connections.ServerVersion(p.Id)),
                                  ("状态", node.IsConnected ? "已打开" : "已关闭") },
                    null);
                break;

            case DbObjectKind.Database or DbObjectKind.Schema:
                Show(node.KindName,
                    p.Engine.IsKeyValue()
                        // Redis 的库就是 0~15 号槽位，能说的只有里面有多少个键
                        ? new[] { ("键数", (string?)node.RowCount?.ToString("N0")), ("状态", node.Parent?.IsConnected == true ? "已打开" : "已关闭") }
                        : new[] { ("状态", (string?)((node.DatabaseNode?.IsConnected ?? false) ? "已打开" : "已关闭")) },
                    null);
                break;

            case DbObjectKind.Table:
                Show("表",
                    new[]
                    {
                        ("行", (string?)node.RowCountText), ("引擎", t?.StorageEngine),
                        ("自动递增", t?.AutoIncrement?.ToString()), ("数据长度", t?.DataLength is { } len ? $"{ObjectNode.FormatSize(len)} ({len:N0})" : null),
                        ("创建日期", node.CreatedText), ("修改日期", node.ModifiedText),
                        ("排序规则", t?.Collation), ("注释", node.Comment)
                    },
                    () => _connections.RunAsync(p, node.Database,
                        c => drv!.GetCreateTableDdlAsync(c, node.Database!, node.Schema, node.Name)));
                break;

            case DbObjectKind.View:
                Show("视图", new[] { ("创建日期", (string?)node.CreatedText), ("修改日期", node.ModifiedText), ("注释", node.Comment) },
                    () => _connections.RunAsync(p, node.Database,
                        c => drv!.GetViewDdlAsync(c, node.Database!, node.Schema, node.Name)));
                break;

            case DbObjectKind.Function or DbObjectKind.Procedure:
                Show(node.KindName, Array.Empty<(string, string?)>(),
                    () => _connections.RunAsync(p, node.Database,
                        c => drv!.GetRoutineDdlAsync(c, node.Database!, node.Schema, node.Routine!)));
                break;

            default:
                Show(node.KindName, Array.Empty<(string, string?)>(), null);
                break;
        }
    }

    private static string EngineBadgeOf(ConnectionProfile p) => new ObjectNode { Kind = DbObjectKind.Connection, Profile = p }.EngineBadge;
    private static string EngineColorOf(ConnectionProfile p) => new ObjectNode { Kind = DbObjectKind.Connection, Profile = p }.EngineColor;

    /// <summary>状态栏中间的位置层级：连接 › 库 › 模式。</summary>
    public ObservableCollection<InfoPathItem> Breadcrumb { get; } = new();

    // ================= 导航窗格搜索 =================

    partial void OnNavFilterChanged(string value) => ApplyTreeFilter();

    /// <summary>
    /// 只过滤已经载入的节点，不为了搜索去展开数据库。
    /// 节点自己匹配或有子孙匹配就显示；搜索时自动展开有命中的已载入分支。
    /// </summary>
    private void ApplyTreeFilter()
    {
        var f = NavFilter.Trim();
        foreach (var n in Tree) Apply(n, false);

        // parentHit：祖先里已经有节点匹配了。这时整棵子树都显示——否则在库上搜到之后展开，
        // 「表 / 视图」这些分组名不含关键字会被隐藏，看起来就是「展开了什么都没有」。
        bool Apply(ObjectNode n, bool parentHit)
        {
            var self = f.Length > 0 && n.Name.Contains(f, StringComparison.OrdinalIgnoreCase);
            var childHit = false;
            foreach (var c in n.Children)
                childHit |= Apply(c, parentHit || self);

            if (n.IsPlaceholder)
            {
                n.IsVisible = f.Length == 0 || parentHit;
                return false;
            }

            n.IsVisible = f.Length == 0 || parentHit || self || childHit;
            if (f.Length > 0 && childHit && !n.IsExpanded && n.Children.Any(c => !c.IsPlaceholder))
                n.IsExpanded = true;
            return self || childHit;
        }
    }

    [RelayCommand]
    private void ClearNavFilter() => NavFilter = "";

    // ================= 双击 =================

    /// <summary>
    /// 双击树节点或对象页里的行。连接/库/分组的展开收起由树控件自己处理（和 Windows 树一致），
    /// 这里负责表/视图打开数据页、函数看定义、对象页里双击库外对象。
    /// </summary>
    [RelayCommand]
    public async Task ActivateNodeAsync(ObjectNode? node)
    {
        node ??= SelectedNode;
        if (node is null || node.IsPlaceholder) return;

        switch (node.Kind)
        {
            case DbObjectKind.Table or DbObjectKind.View:
                await OpenTableAsync(node);
                break;
            case DbObjectKind.Function or DbObjectKind.Procedure:
                ShowInfo(node);
                ShowInfoPane = true;
                Info.SelectedTabIndex = 1;
                break;
            case DbObjectKind.Query:
                await OpenSavedQueryAsync(node);
                break;
            case DbObjectKind.Database when node.Profile?.Engine.IsKeyValue() == true:
                await OpenRedisKeysAsync(node);
                break;
            default:
                node.IsExpanded = !node.IsExpanded;
                break;
        }
    }

    /// <summary>对象页工具栏的「打开表 / 打开视图 / 查看定义」。</summary>
    [RelayCommand]
    private Task OpenSelectedObjectAsync() =>
        Objects.Selected is { } sel ? ActivateNodeAsync(sel) : Task.CompletedTask;

    // ================= 表 / 视图 =================

    [RelayCommand]
    public async Task OpenTableAsync(ObjectNode? node)
    {
        node ??= Objects.Selected ?? SelectedNode;
        if (node is null || !node.IsTableLike) return;
        var tab = new TableDataTab(node) { Confirm = Confirm, Alert = Alert };
        if (ActivateExisting(tab.Key)) return;
        AddTab(tab);
        await tab.LoadAsync();
    }

    [RelayCommand]
    public async Task DesignTableAsync(ObjectNode? node)
    {
        node ??= Objects.Selected ?? SelectedNode;
        if (node?.Kind != DbObjectKind.Table || node.Container is not { } container) return;
        await OpenDesignerAsync(new DesignTableTab(container, node.Name));
    }

    /// <summary>新建表：在所在库 / 模式下打开一个空白设计页。</summary>
    [RelayCommand]
    public async Task NewTableAsync(ObjectNode? node)
    {
        node ??= Objects.Selected ?? SelectedNode ?? Objects.Container;
        var container = node?.Container ?? Objects.Container;
        if (container is null) { Status = "请先在左侧选择一个数据库"; return; }
        await OpenDesignerAsync(new DesignTableTab(container, null));
    }

    private async Task OpenDesignerAsync(DesignTableTab tab)
    {
        if (ActivateExisting(tab.Key)) return;
        tab.Confirm = Confirm;
        tab.Alert = Alert;
        tab.Prompt = Prompt;
        tab.PickColumns = PickColumns;
        tab.Saved = (oldName, newName) => _ = OnTableSavedAsync(tab, oldName, newName);
        AddTab(tab);
        await tab.LoadAsync();
    }

    /// <summary>表结构保存后刷新树上的「表」分组和对象页，并选中这张表。</summary>
    private async Task OnTableSavedAsync(DesignTableTab tab, string? oldName, string newName)
    {
        Status = oldName is null ? $"已创建表「{newName}」" : oldName == newName ? $"已保存表「{newName}」" : $"已保存并重命名为「{newName}」";
        var container = FindContainer(tab);
        if (container is null) return;
        var folder = container.Children.FirstOrDefault(c => c.Kind == DbObjectKind.TableFolder);
        if (folder is not null && folder.Children.Any(c => !c.IsPlaceholder)) await folder.RefreshAsync();
        if (Objects.Container == container)
        {
            await Objects.ShowAsync(null, ObjectCategory.Tables);
            await Objects.ShowAsync(container, ObjectCategory.Tables, newName);
        }
        // 已打开的这张表的数据页，结构变了要重新载入
        foreach (var data in Tabs.OfType<TableDataTab>().Where(t => t.Key.EndsWith($"|{oldName ?? newName}") && t.Key.Contains(tab.ProfileId.ToString())).ToList())
            await CloseTabAsync(data);
    }

    private ObjectNode? FindContainer(DesignTableTab tab)
    {
        IEnumerable<ObjectNode> All(IEnumerable<ObjectNode> nodes) => nodes.SelectMany(n => new[] { n }.Concat(All(n.Children)));
        return All(Tree).FirstOrDefault(n => n.Container == n && n.Profile?.Id == tab.ProfileId && n.Database == tab.Database && n.Schema == tab.Schema);
    }

    /// <summary>由视图注入：选择索引 / 外键字段的对话框。</summary>
    public Func<string, IReadOnlyList<string>, IReadOnlyList<IndexColumnChoice>, bool, Task<IReadOnlyList<IndexColumnChoice>?>>? PickColumns { get; set; }

    [RelayCommand]
    public async Task DropObjectAsync(ObjectNode? node)
    {
        node ??= Objects.Selected ?? SelectedNode;
        if (node is null || !node.IsTableLike) return;
        var what = node.Kind == DbObjectKind.View ? "视图" : "表";
        if (!await AskAsync($"删除{what}", $"确定要删除{what}「{node.Name}」吗？\n此操作不可撤销。")) return;

        var drv = DriverRegistry.Get(node.Profile!.Engine);
        if (await ExecMaintenanceAsync(node, drv.BuildDropObject(node.Schema, node.Name, node.Kind == DbObjectKind.View), $"已删除{what}「{node.Name}」"))
            await RefreshContainerAsync(node);
    }

    [RelayCommand]
    public async Task EmptyTableAsync(ObjectNode? node)
    {
        node ??= Objects.Selected ?? SelectedNode;
        if (node?.Kind != DbObjectKind.Table) return;
        if (!await AskAsync("清空表", $"确定要清空表「{node.Name}」的全部记录吗？\n此操作不可撤销。")) return;
        var drv = DriverRegistry.Get(node.Profile!.Engine);
        await ExecMaintenanceAsync(node, drv.BuildEmptyTable(node.Schema, node.Name), $"已清空表「{node.Name}」");
    }

    [RelayCommand]
    public async Task TruncateTableAsync(ObjectNode? node)
    {
        node ??= Objects.Selected ?? SelectedNode;
        if (node?.Kind != DbObjectKind.Table) return;
        if (!await AskAsync("截断表", $"确定要截断表「{node.Name}」吗？\n全部记录将被删除，自增值重置，此操作不可撤销。")) return;
        var drv = DriverRegistry.Get(node.Profile!.Engine);
        await ExecMaintenanceAsync(node, drv.BuildTruncateTable(node.Schema, node.Name), $"已截断表「{node.Name}」");
    }

    [RelayCommand]
    public async Task RenameObjectAsync(ObjectNode? node)
    {
        node ??= Objects.Selected ?? SelectedNode;
        if (node is null || !node.IsTableLike || Prompt is null) return;
        var newName = (await Prompt("重命名", "新名称：", node.Name))?.Trim();
        if (string.IsNullOrEmpty(newName) || newName == node.Name) return;

        var drv = DriverRegistry.Get(node.Profile!.Engine);
        if (await ExecMaintenanceAsync(node, drv.BuildRenameObject(node.Schema, node.Name, newName, node.Kind == DbObjectKind.View), $"已重命名为「{newName}」"))
            await RefreshContainerAsync(node, newName);
    }

    [RelayCommand]
    public async Task CopyNameAsync(ObjectNode? node)
    {
        node ??= SelectedNode;
        if (node is null || CopyText is null) return;
        await CopyText(node.Name);
        Status = $"已复制「{node.Name}」";
    }

    private async Task<bool> ExecMaintenanceAsync(ObjectNode node, string sql, string okMessage)
    {
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await _connections.RunAsync(node.Profile!, node.Database, async c =>
            {
                await using var cmd = c.CreateCommand();
                cmd.CommandText = sql;
                await cmd.ExecuteNonQueryAsync();
            });
            HistoryLog.Add(node.Profile!, node.Schema ?? node.Database, sql, sw.Elapsed);
            Status = okMessage;
            return true;
        }
        catch (Exception ex)
        {
            Status = $"操作失败：{ex.Message}";
            if (Alert is not null) await Alert("操作失败", $"{ex.Message}\n\n{sql}");
            return false;
        }
    }

    /// <summary>对象增删改名后，刷新树上对应分组和「对象」页。</summary>
    private async Task RefreshContainerAsync(ObjectNode node, string? selectName = null)
    {
        var container = node.Container;
        if (container is not null)
        {
            var folderKind = node.Kind == DbObjectKind.View ? DbObjectKind.ViewFolder : DbObjectKind.TableFolder;
            var folder = container.Children.FirstOrDefault(c => c.Kind == folderKind);
            if (folder is not null && folder.Children.Any(c => !c.IsPlaceholder)) await folder.RefreshAsync();
        }
        if (Objects.Container == container)
        {
            await Objects.ShowAsync(null, Objects.Category);
            await Objects.ShowAsync(container, Objects.Category, selectName);
        }
    }

    // ================= 导出 =================

    /// <summary>
    /// 对象页工具栏 / 右键「导出向导」：列出所在容器的全部表和视图，
    /// 点的是某张表就只勾它，点的是库或分组就全勾。
    /// </summary>
    [RelayCommand]
    public async Task ExportObjectsAsync(ObjectNode? node)
    {
        node ??= Objects.Selected ?? SelectedNode;
        var container = node?.Container ?? Objects.Container;
        if (container is null || ShowExportWizard is null) { Status = "请先选择一个数据库"; return; }

        try
        {
            var objects = (await LoadObjectsAsync(container, ObjectCategory.Tables))
                .Concat(await LoadObjectsAsync(container, ObjectCategory.Views)).ToList();
            var items = objects.Select(o => new ExportItem
            {
                Profile = o.Profile!, Database = o.Database!, Schema = o.Schema, Name = o.Name,
                Checked = node?.IsTableLike != true || o.Name == node.Name
            });
            await ShowExportWizard(new ExportWizardViewModel(items));
        }
        catch (Exception ex)
        {
            if (Alert is not null) await Alert("导出向导", ex.Message);
        }
    }

    /// <summary>表数据页「导出」：只导出这张表，带上当前生效的筛选和排序，导出全部记录而不只是当前页。</summary>
    [RelayCommand]
    public async Task ExportTableDataAsync(TableDataTab? tab)
    {
        tab ??= SelectedTab as TableDataTab;
        if (tab is null || ShowExportWizard is null) return;
        var src = tab.ExportSource;
        await ShowExportWizard(new ExportWizardViewModel(new[]
        {
            new ExportItem { Profile = src.Profile, Database = src.Database, Schema = src.Schema, Name = src.Table, Where = src.Where, Order = src.Order }
        }));
    }

    /// <summary>查询页「导出结果」：重新执行当前结果页对应的语句，把全部结果（不止已装载的 1000 行）写出。</summary>
    [RelayCommand]
    public async Task ExportQueryResultAsync(QueryTab? tab)
    {
        tab ??= SelectedTab as QueryTab;
        if (tab?.ExportItem() is not { } item || ShowExportWizard is null) { Status = "请先执行查询，再导出结果"; return; }
        await ShowExportWizard(new ExportWizardViewModel(new[] { item }));
    }

    [RelayCommand]
    public Task DumpStructureAndDataAsync(ObjectNode? node) => DumpSqlAsync(node, withData: true);

    [RelayCommand]
    public Task DumpStructureAsync(ObjectNode? node) => DumpSqlAsync(node, withData: false);

    /// <summary>右键「转储 SQL 文件」：表转储单表，库 / 模式 / 表分组转储其下全部表。</summary>
    private async Task DumpSqlAsync(ObjectNode? node, bool withData)
    {
        node ??= SelectedNode;
        var container = node?.Container;
        if (node is null || container is null || PickSaveSqlFile is null) return;

        var tables = node.Kind == DbObjectKind.Table
            ? new List<string> { node.Name }
            : (await LoadObjectsAsync(container, ObjectCategory.Tables)).Select(t => t.Name).ToList();
        var suggested = node.Kind == DbObjectKind.Table ? node.Name : container.Schema ?? container.Database!;
        var path = await PickSaveSqlFile(suggested + ".sql");
        if (string.IsNullOrEmpty(path)) return;

        var profile = container.Profile!;
        var driver = DriverRegistry.Get(profile.Engine);
        var temp = path + ".part";
        var done = false;   // 进度消息异步投递，结束后迟到的消息不能盖掉结果
        try
        {
            await using (var conn = await ConnectionManager.OpenDedicatedAsync(profile, container.Database))
            await using (var file = System.IO.File.Create(temp))
            {
                await Core.Export.TableExporter.DumpSqlAsync(conn, driver, container.Database!, container.Schema, tables, withData, file,
                    new Progress<string>(msg => { if (!done) Status = msg; }));
            }
            done = true;
            System.IO.File.Move(temp, path, overwrite: true);
            Status = $"转储完成：{tables.Count} 张表 → {path}";
            if (Alert is not null) await Alert("转储 SQL 文件", $"已完成，共 {tables.Count} 张表{(withData ? "（结构和数据）" : "（仅结构）")}。\n\n{path}");
        }
        catch (Exception ex)
        {
            done = true;
            try { System.IO.File.Delete(temp); } catch { /* 忽略 */ }
            Status = $"转储失败：{ex.Message}";
            if (Alert is not null) await Alert("转储失败", ex.Message);
        }
    }

    // ================= 连接 / 库 =================

    [RelayCommand]
    public async Task NewConnectionAsync()
    {
        if (ConnectionDialogFactory is null) return;
        var profile = await ConnectionDialogFactory(null);
        if (profile is null) return;
        var node = BuildConnectionNode(profile);
        Tree.Add(node);
        PersistProfiles();
        SelectedNode = node;
        Status = $"已添加连接「{profile.Name}」";
    }

    [RelayCommand]
    public async Task EditConnectionAsync(ObjectNode? node)
    {
        node ??= SelectedNode;
        if (node?.Kind != DbObjectKind.Connection || ConnectionDialogFactory is null) return;
        var edited = await ConnectionDialogFactory(node.Profile);
        if (edited is null) return;

        // 连接参数变了，已打开的会话和子树都要作废
        await CloseConnectionAsync(node);
        var idx = Tree.IndexOf(node);
        var fresh = BuildConnectionNode(edited);
        Tree[idx] = fresh;
        PersistProfiles();
        SelectedNode = fresh;
        Status = $"已保存连接「{edited.Name}」";
    }

    [RelayCommand]
    public async Task DuplicateConnectionAsync(ObjectNode? node)
    {
        node ??= SelectedNode;
        if (node?.Kind != DbObjectKind.Connection) return;
        var copy = node.Profile!.Clone();
        copy.Id = Guid.NewGuid();
        copy.Name = $"{copy.Name}_copy";
        var fresh = BuildConnectionNode(copy);
        Tree.Insert(Tree.IndexOf(node) + 1, fresh);
        PersistProfiles();
        SelectedNode = fresh;
        await Task.CompletedTask;
    }

    [RelayCommand]
    public async Task DeleteConnectionAsync(ObjectNode? node)
    {
        node ??= SelectedNode;
        if (node?.Kind != DbObjectKind.Connection) return;
        if (!await AskAsync("删除连接", $"确定要删除连接「{node.Name}」吗？\n只删除本机保存的连接配置，不影响数据库。")) return;
        await CloseConnectionAsync(node);
        Tree.Remove(node);
        PersistProfiles();
        Info.Clear();
        Status = $"已删除连接「{node.Name}」";
    }

    [RelayCommand]
    public async Task OpenConnectionAsync(ObjectNode? node)
    {
        node ??= SelectedNode;
        if (node is null) return;
        node.IsExpanded = true;
        await node.LoadAsync();
    }

    [RelayCommand]
    public async Task CloseConnectionAsync(ObjectNode? node)
    {
        node ??= SelectedNode;
        if (node?.Kind != DbObjectKind.Connection) return;
        if (node.Profile!.Engine.IsKeyValue()) await RedisConnections.CloseAsync(node.Profile!.Id);
        else await _connections.CloseAsync(node.Profile!.Id);
        await CloseTabsWhere(t => TabBelongsTo(t, node.Profile!.Id));
        if (Objects.Container?.Profile?.Id == node.Profile!.Id) Objects.Clear();
        node.Unload();
        if (SelectedNode == node) ShowInfo(node);
        Status = $"已关闭连接「{node.Name}」";
    }

    [RelayCommand]
    public async Task CloseDatabaseAsync(ObjectNode? node)
    {
        node ??= SelectedNode;
        if (node?.Kind != DbObjectKind.Database) return;
        await _connections.CloseDatabaseAsync(node.Profile!, node.Database!);
        if (Objects.Container?.DatabaseNode == node) Objects.Clear();
        node.Unload();
        if (SelectedNode == node) ShowInfo(node);
        Status = $"已关闭数据库「{node.Name}」";
    }

    [RelayCommand]
    public async Task RefreshNodeAsync(ObjectNode? node)
    {
        node ??= SelectedNode;
        if (node is null) return;

        // 表/函数这种叶子节点刷新它所在的分组
        var target = node.Loader is null ? node.Parent : node;
        if (target is not null && (target.Kind != DbObjectKind.Connection || target.IsConnected))
            await target.RefreshAsync();
        if (Objects.Container is not null && (node.Container == Objects.Container || node == Objects.Container))
            await Objects.RefreshAsync();
    }

    public void PersistProfiles() =>
        _store.Save(Tree.Where(n => n.Profile is not null).Select(n => n.Profile!));

    // ================= 查询 =================

    [RelayCommand]
    public async Task NewQueryAsync(ObjectNode? node)
    {
        node ??= Objects.Selected ?? SelectedNode;
        if (node?.Profile is null) { Status = "请先在左侧选择一个连接"; return; }
        if (IsKeyValueNode(node)) { OpenRedisConsole(node); return; }   // Redis 下「新建查询」就是开命令行

        var profile = node.Profile;
        var drv = DriverRegistry.Get(profile.Engine);
        // 达梦的切换单位是模式，其余是库；SQLite 固定 main
        var current = profile.Engine == DbEngine.Dameng ? node.Schema : node.Database;
        // 保存的查询按「库 + 模式」分目录存放，和树上「查询」节点所在的层级对应
        var storeDatabase = node.Container?.Database ?? node.Database;
        var storeSchema = node.Container?.Schema ?? node.Schema;
        var count = Tabs.OfType<QueryTab>().Count() + 1;

        var tab = new QueryTab($"无标题 - 查询{(count > 1 ? $" {count}" : "")}", profile, current, () =>
            profile.Engine == DbEngine.Dameng
                ? _connections.RunAsync(profile, null, async c =>
                    (IReadOnlyList<string>)(await drv.ListSchemasAsync(c, "")).Select(s => s.Name).ToList())
                : _connections.RunAsync(profile, profile.Database, async c =>
                    (IReadOnlyList<string>)(await drv.ListDatabasesAsync(c)).Select(d => d.Name).ToList()),
            _connections)
        {
            PickSavePath = name => PickSaveFile is null ? Task.FromResult<string?>(null) : PickSaveFile("保存查询", name, "sql", "SQL 脚本文件"),
            PickOpenPath = () => PickOpenFile is null ? Task.FromResult<string?>(null) : PickOpenFile("打开 SQL 文件", new[] { "*.sql", "*.txt", "*" }),
            Confirm = (t, m) => AskAsync(t, m),
            PickStorePath = async suggested =>
            {
                if (Prompt is null) return null;
                var name = (await Prompt("保存查询", "查询名称：", suggested))?.Trim();
                return string.IsNullOrEmpty(name) ? null : QueryStore.PathFor(profile, storeDatabase, storeSchema, name);
            }
        };
        tab.Saved = async path =>
        {
            if (QueryStore.IsStored(path))
                await RefreshQueryFolderAsync(profile.Id, storeDatabase, storeSchema);
        };
        AddTab(tab);
        await tab.LoadDatabasesAsync();
    }

    // ================= 页签 =================

    private bool ActivateExisting(string key)
    {
        var existing = Tabs.FirstOrDefault(t => t.Key == key);
        if (existing is null) return false;
        SelectedTab = existing;
        return true;
    }

    private void AddTab(TabBase tab)
    {
        tab.CloseRequested = t => _ = CloseTabAsync(t);
        Tabs.Add(tab);
        SelectedTab = tab;
    }

    /// <summary>工具 → 历史日志（Ctrl+L）。</summary>
    [RelayCommand]
    public void ShowHistory()
    {
        if (ActivateExisting("history")) return;
        AddTab(new HistoryTab());
    }

    [RelayCommand]
    public async Task CloseTabAsync(TabBase? tab)
    {
        tab ??= SelectedTab;
        if (tab is null || !tab.CanClose) return;
        if (tab is TableDataTab data && !await data.ConfirmDiscardAsync()) return;
        if (tab is DesignTableTab design && !await design.ConfirmCloseAsync()) return;
        if (tab is QueryTab query && !await query.ConfirmCloseAsync()) return;
        if (tab is TableDataTab { InTransaction: true } tx && !await AskAsync("关闭", $"「{tx.TableName}」的事务还没有提交，关闭将回滚事务里的全部修改。继续吗？")) return;
        var idx = Tabs.IndexOf(tab);
        Tabs.Remove(tab);
        SelectedTab = Tabs.Count == 0 ? null : Tabs[Math.Min(idx, Tabs.Count - 1)];
        await tab.DisposeAsync();
        if (tab is TableDataTab or QueryTab) TrimMemory();
    }

    private async Task CloseTabsWhere(Func<TabBase, bool> match)
    {
        foreach (var t in Tabs.Where(t => t.CanClose && match(t)).ToList())
            await CloseTabAsync(t);
    }

    private static bool TabBelongsTo(TabBase tab, Guid profileId) =>
        tab.Key.Contains(profileId.ToString(), StringComparison.Ordinal)
        || tab is QueryTab q && q.ProfileId == profileId;

    // ================= 主工具栏 =================

    [RelayCommand]
    private async Task ShowCategoryAsync(ObjectCategory category)
    {
        SelectedTab = Objects;
        var container = SelectedNode?.Container ?? Objects.Container;
        if (container is null) { Status = "请先在左侧选择一个数据库"; return; }
        await Objects.ShowAsync(container, category);
    }

    [RelayCommand]
    private void ToggleInfoPane() => ShowInfoPane = !ShowInfoPane;

    [RelayCommand]
    private void ToggleNavPane() => ShowNavPane = !ShowNavPane;

    [RelayCommand]
    private void ToggleColumnTypes() => ShowColumnTypes = !ShowColumnTypes;

    [RelayCommand]
    private void ShowInfoPage(string index) => Info.SelectedTabIndex = int.Parse(index);

    [RelayCommand]
    private void SetObjectView(string mode) => Objects.DetailView = mode != "list";

    /// <summary>导航窗格底部「全部折叠」。</summary>
    [RelayCommand]
    private void CollapseAll()
    {
        void Collapse(IEnumerable<ObjectNode> nodes)
        {
            foreach (var n in nodes) { Collapse(n.Children); n.IsExpanded = false; }
        }
        Collapse(Tree);
    }

    [RelayCommand]
    public void About() =>
        _ = Alert?.Invoke("关于 Oarloom", "Oarloom 0.9.0 · 桌面数据库工作区\noscear · Apache-2.0\nSQLite / MySQL / PostgreSQL / Redis / 达梦 / 金仓（可选驱动）");

    [RelayCommand]
    public void Exit() => ExitAction?.Invoke();

    /// <summary>弹框报错；弹框本身出问题时至少保证状态栏和日志里有记录。</summary>
    private async Task ShowErrorAsync(string title, string message)
    {
        try
        {
            if (Alert is not null) await Alert(title, message);
        }
        catch (Exception ex)
        {
            AppLog.Error("显示错误对话框", ex);
        }
    }

    private async Task<bool> AskAsync(string title, string message) =>
        Confirm is null || await Confirm(title, message);
}
