using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Oarloom.Core.Abstractions;

namespace Oarloom.App.Models;

/// <summary>
/// 对象树上的一个节点，也是对象列表页里的一行（两处共用同一种模型，右键菜单和动作才能通用）。
///
/// 懒加载纪律：子节点不在建树时拉取，只有节点真正被展开时才去查数据库，
/// 且每个节点只查一次。一个有几百个库、每库上千张表的实例，
/// 展开到哪查到哪，客户端不会为看不见的对象付出内存和等待。
/// </summary>
public partial class ObjectNode : ObservableObject
{
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isVisible = true;     // 导航窗格搜索过滤

    /// <summary>连接/库是否已打开。未打开的连接和库图标显示为灰色。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IconBrushKey), nameof(ImageKey))]
    private bool _isConnected;

    public DbObjectKind Kind { get; init; }
    public ObservableCollection<ObjectNode> Children { get; } = new();
    public ObjectNode? Parent { get; init; }

    /// <summary>该节点归属的连接、库、模式，供子节点查询时定位。</summary>
    public ConnectionProfile? Profile { get; set; }
    public string? Database { get; init; }
    public string? Schema { get; init; }

    // 对象本身的属性，信息窗格和对象列表显示用
    public long? RowCount { get; init; }
    public string? Comment { get; init; }
    public RoutineInfo? Routine { get; init; }
    public TableInfo? TableInfo { get; init; }
    /// <summary>保存的查询节点对应的 .sql 文件。</summary>
    public string? FilePath { get; init; }

    /// <summary>展开时调用的加载函数，由 MainViewModel 在建节点时注入。</summary>
    public Func<ObjectNode, Task>? Loader { get; init; }

    /// <summary>加载失败时的回报通道（弹错误框），由 MainViewModel 设置。</summary>
    public static Action<ObjectNode, Exception>? ErrorReporter { get; set; }

    public bool IsPlaceholder { get; private init; }
    /// <summary>加载失败时挂在节点下的错误说明。</summary>
    public bool IsError { get; private init; }

    private bool _loaded;

    partial void OnIsExpandedChanged(bool value)
    {
        if (value && !_loaded && Loader is not null && !IsLoading)
            _ = LoadAsync();
    }

    /// <summary>正在进行的加载。双击连接和点展开箭头会同时触发加载，必须共用同一次，否则子节点会被加两遍。</summary>
    private Task? _loading;

    public Task LoadAsync(bool force = false)
    {
        if (Loader is null) return Task.CompletedTask;
        if (_loading is { IsCompleted: false }) return force ? Reload() : _loading;
        if (_loaded && !force) return Task.CompletedTask;
        return _loading = LoadCoreAsync(Loader);

        async Task Reload()
        {
            try { await _loading!; } catch { /* 上一次的错误已经处理过 */ }
            await LoadAsync(force: true);
        }
    }

    private async Task LoadCoreAsync(Func<ObjectNode, Task> loader)
    {
        IsLoading = true;
        // 加载期间保留一个「正在载入…」占位：既让展开箭头不消失，也让用户知道在连库而不是卡住了
        var placeholder = new ObjectNode { Name = "正在载入…", Kind = DbObjectKind.Column, IsPlaceholder = true };
        try
        {
            Children.Clear();
            Children.Add(placeholder);
            await loader(this);
            Children.Remove(placeholder);
            _loaded = true;
        }
        catch (Exception ex)
        {
            // 失败时在节点下挂一条错误说明，不让用户面对一个「展开了但什么都没有」的节点；
            // 未标记为已加载，收起再展开或刷新会重试
            Children.Clear();
            Children.Add(new ObjectNode { Name = $"打开失败：{ex.GetBaseException().Message}", Kind = DbObjectKind.Column, IsPlaceholder = true, IsError = true });
            Services.AppLog.Error($"展开节点「{Name}」", ex);
            ErrorReporter?.Invoke(this, ex);
        }
        finally
        {
            IsLoading = false;
            _loading = null;
        }
    }

    /// <summary>刷新：丢弃已缓存的子节点重新拉取，对应右键「刷新」。</summary>
    public Task RefreshAsync() => LoadAsync(force: true);

    /// <summary>关闭连接/库：清空子节点，回到未打开状态。</summary>
    public void Unload()
    {
        IsExpanded = false;
        Children.Clear();
        _loaded = false;
        _loading = null;
        MarkExpandable();
        IsConnected = false;
    }

    /// <summary>给未加载的节点挂一个占位子项，这样树上才会显示展开箭头。</summary>
    public void MarkExpandable()
    {
        if (Children.Count == 0)
            Children.Add(new ObjectNode { Name = "正在载入…", Kind = DbObjectKind.Column, IsPlaceholder = true });
    }

    public bool IsTableLike => Kind is DbObjectKind.Table or DbObjectKind.View;
    public bool IsRoutine => Kind is DbObjectKind.Function or DbObjectKind.Procedure;
    public bool IsFolder => Kind is DbObjectKind.TableFolder or DbObjectKind.ViewFolder or DbObjectKind.FunctionFolder or DbObjectKind.QueryFolder;

    /// <summary>往上找到装着表的容器：有 schema 层的引擎是模式节点，否则是库节点。</summary>
    public ObjectNode? Container
    {
        get
        {
            for (var n = this; n is not null; n = n.Parent)
                if (n.Kind is DbObjectKind.Schema) return n;
                else if (n.Kind is DbObjectKind.Database && !(n.Profile?.Engine.HasSchemaLayer() ?? false)) return n;
            return null;
        }
    }

    /// <summary>往上找到库节点，判断库是否已打开。</summary>
    public ObjectNode? DatabaseNode
    {
        get
        {
            for (var n = this; n is not null; n = n.Parent)
                if (n.Kind is DbObjectKind.Database) return n;
            return null;
        }
    }

    public string KindName => Kind switch
    {
        DbObjectKind.Connection => "连接",
        DbObjectKind.Database   => "数据库",
        DbObjectKind.Schema     => "模式",
        DbObjectKind.Table      => "表",
        DbObjectKind.View       => "视图",
        DbObjectKind.Function   => "函数",
        DbObjectKind.Procedure  => "过程",
        DbObjectKind.Query      => "查询",
        DbObjectKind.QueryFolder => "查询",
        DbObjectKind.TableFolder    => "表",
        DbObjectKind.ViewFolder     => "视图",
        DbObjectKind.FunctionFolder => "函数",
        _ => ""
    };

    /// <summary>对象列表里的「自动递增值」列（详细信息视图的第二列）。</summary>
    public string AutoIncrementText => TableInfo?.AutoIncrement is { } v ? v.ToString("N0") : "";

    public string RowCountText => RowCount is >= 0 && Kind == DbObjectKind.Table ? RowCount.Value.ToString("N0") : "";

    // 对象列表「详细信息」视图的附加列
    public string DataLengthText => TableInfo?.DataLength is { } n ? FormatSize(n) : "";
    public string EngineText => TableInfo?.StorageEngine ?? "";
    public string ModifiedText => TableInfo?.Modified?.ToString("yyyy-MM-dd HH:mm:ss") ?? "";
    public string CreatedText => TableInfo?.Created?.ToString("yyyy-MM-dd HH:mm:ss") ?? "";

    /// <summary>字节数写成易读样式：16 KB、1.52 MB。</summary>
    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.##} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024:0.##} MB",
        _ => $"{bytes / 1024.0 / 1024 / 1024:0.##} GB"
    };

    /// <summary>扁平多彩图标的资源名（FlatIcons.axaml）。连接节点用引擎徽标，不走这里。</summary>
    public string ImageKey => IsError ? "ImgError" : Kind switch
    {
        DbObjectKind.Database        => IsConnected ? "ImgDatabase" : "ImgDatabaseClosed",
        DbObjectKind.Schema          => "ImgSchema",
        DbObjectKind.Table or DbObjectKind.TableFolder       => "ImgTable",
        DbObjectKind.View or DbObjectKind.ViewFolder         => "ImgView",
        DbObjectKind.Function or DbObjectKind.FunctionFolder => "ImgFunction",
        DbObjectKind.Procedure       => "ImgProcedure",
        DbObjectKind.Query or DbObjectKind.QueryFolder       => "ImgQuery",
        _                            => "ImgObjects"
    };

    public bool IsConnectionNode => Kind == DbObjectKind.Connection;

    /// <summary>连接节点的引擎徽标：品牌色圆角方块 + 首字，已连接时右下角带绿勾。</summary>
    public string EngineBadge => Profile?.Engine switch
    {
        DbEngine.MySql => "M",
        DbEngine.PostgreSql => "P",
        DbEngine.Dameng => "达",
        DbEngine.Kingbase => "金",
        DbEngine.Sqlite => "S",
        DbEngine.Redis => "R",
        _ => "?"
    };

    public string EngineColor => Profile?.Engine switch
    {
        DbEngine.MySql => "#00758F",
        DbEngine.PostgreSql => "#336791",
        DbEngine.Dameng => "#C8282E",
        DbEngine.Kingbase => "#0A5BB0",
        DbEngine.Sqlite => "#0F80CC",
        DbEngine.Redis => "#D82C20",
        _ => "#6B7785"
    };

    public string IconKey => Kind switch
    {
        DbObjectKind.Connection      => "IcoConnection",
        DbObjectKind.Database        => "IcoDatabase",
        DbObjectKind.Schema          => "IcoSchema",
        DbObjectKind.Table or DbObjectKind.TableFolder       => "IcoTable",
        DbObjectKind.View or DbObjectKind.ViewFolder         => "IcoView",
        DbObjectKind.Function or DbObjectKind.FunctionFolder => "IcoFunction",
        DbObjectKind.Query or DbObjectKind.QueryFolder       => "IcoQuery",
        DbObjectKind.Procedure       => "IcoFunction",
        DbObjectKind.Sequence        => "IcoIndex",
        _                            => "IcoFolder"
    };

    public string IconBrushKey => Kind switch
    {
        DbObjectKind.Connection      => IsConnected ? "IconConnectionBrush" : "IconClosedBrush",
        DbObjectKind.Database        => IsConnected ? "IconDatabaseBrush" : "IconClosedBrush",
        DbObjectKind.Schema          => "IconSchemaBrush",
        DbObjectKind.Table or DbObjectKind.TableFolder       => "IconTableBrush",
        DbObjectKind.View or DbObjectKind.ViewFolder         => "IconViewBrush",
        DbObjectKind.Function or DbObjectKind.FunctionFolder => "IconFunctionBrush",
        DbObjectKind.Procedure       => "IconFunctionBrush",
        DbObjectKind.Query or DbObjectKind.QueryFolder       => "IconQueryBrush",
        _                            => "IconFolderBrush"
    };
}
