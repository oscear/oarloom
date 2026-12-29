using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Oarloom.App.Models;
using Oarloom.Core.Abstractions;

namespace Oarloom.App.ViewModels.Tabs;

/// <summary>对象页当前列的是哪类对象，对应主工具栏「表 / 视图 / 函数」三个按钮。</summary>
public enum ObjectCategory { Tables, Views, Functions }

/// <summary>
/// 「对象」页：右侧常驻的第一个标签。
/// 在左侧树上点库、点表、点分组，这里都跟着切到对应容器的对象清单，并选中点到的那个对象。
/// </summary>
public partial class ObjectsTab : TabBase
{
    private readonly Func<ObjectNode, ObjectCategory, Task<IReadOnlyList<ObjectNode>>> _loader;
    private List<ObjectNode> _all = new();
    private int _version;   // 快速连点时丢弃过期的加载结果

    public ObjectsTab(Func<ObjectNode, ObjectCategory, Task<IReadOnlyList<ObjectNode>>> loader)
    {
        _loader = loader;
        Title = "对象";
        Hint = "在左侧双击打开连接，再选择数据库。";
    }

    public override bool CanClose => false;
    public override string Key => "::objects";
    public override string IconKey => "IcoObjects";
    public override string IconBrushKey => "IconQueryBrush";

    public ObservableCollection<ObjectNode> Items { get; } = new();

    /// <summary>
    /// 列表视图用的集合。平铺列表是 WrapPanel，控件不虚拟化：几千个对象会实打实生成几千个控件，
    /// 内存和首次渲染都吃不消，所以超过上限就只铺前 ListLimit 个，其余提示改用详细信息视图或搜索。
    /// </summary>
    public const int ListLimit = 1000;
    public ObservableCollection<ObjectNode> ListItems { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasListOverflow))]
    private string _listOverflowHint = "";

    public bool HasListOverflow => ListOverflowHint.Length > 0;

    private void RebuildListItems()
    {
        ListItems.Clear();
        foreach (var n in Items.Take(ListLimit)) ListItems.Add(n);
        ListOverflowHint = Items.Count > ListLimit
            ? $"共 {Items.Count:N0} 个对象，列表视图只显示前 {ListLimit:N0} 个；用上面的搜索过滤，或切换到详细信息视图。"
            : "";
    }

    [ObservableProperty] private ObjectNode? _container;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    private ObjectNode? _selected;

    /// <summary>「列表」（图标 + 名称平铺）或「详细信息」（带列的表格），对应状态栏右下的视图切换。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsListView), nameof(IsDetailView))]
    private bool _detailView = true;

    public bool IsListView => !DetailView;
    public bool IsDetailView => DetailView;
    public bool HasSelection => Selected is not null;

    /// <summary>工具栏右侧放大镜：点开才显示搜索框。</summary>
    [ObservableProperty] private bool _searchOpen;

    partial void OnSearchOpenChanged(bool value)
    {
        if (!value) Filter = "";
    }

    // 详细信息视图里各引擎能给出的列不同，给不出的列不显示
    public bool ShowRows => Container?.Profile?.Engine is not DbEngine.Sqlite && IsTables;
    public bool ShowDataLength => Container?.Profile?.Engine is DbEngine.MySql or DbEngine.PostgreSql or DbEngine.Kingbase && IsTables;
    public bool ShowEngine => Container?.Profile?.Engine is DbEngine.MySql && IsTables;
    public bool ShowModified => Container?.Profile?.Engine is DbEngine.MySql && !IsFunctions;
    public bool ShowKind => IsFunctions;

    partial void OnSelectedChanged(ObjectNode? value) => UpdateStatus();
    partial void OnContainerChanged(ObjectNode? value) => RaiseColumnFlags();
    partial void OnCategoryChanged(ObjectCategory value) => RaiseColumnFlags();

    private void RaiseColumnFlags()
    {
        OnPropertyChanged(nameof(ShowRows));
        OnPropertyChanged(nameof(ShowDataLength));
        OnPropertyChanged(nameof(ShowEngine));
        OnPropertyChanged(nameof(ShowModified));
        OnPropertyChanged(nameof(ShowKind));
    }

    /// <summary>状态栏左下角：选中时「已选择 1 个对象」，否则「N 个表」。</summary>
    private void UpdateStatus()
    {
        var noun = Category switch { ObjectCategory.Views => "视图", ObjectCategory.Functions => "函数", _ => "表" };
        StatusText = Selected is not null ? "已选择 1 个对象"
            : Filter.Trim().Length > 0 ? $"{Items.Count} / {_all.Count} {noun}"
            : $"{_all.Count} {noun}";
    }
    [ObservableProperty] private string _filter = "";
    [ObservableProperty] private string _hint = "";
    [ObservableProperty] private string _location = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OpenLabel), nameof(DesignLabel), nameof(NewLabel), nameof(DeleteLabel),
        nameof(IsTables), nameof(IsViews), nameof(IsFunctions))]
    private ObjectCategory _category = ObjectCategory.Tables;

    public bool IsTables => Category == ObjectCategory.Tables;
    public bool IsViews => Category == ObjectCategory.Views;
    public bool IsFunctions => Category == ObjectCategory.Functions;
    public bool HasItems => Items.Count > 0;

    // 工具栏文字随对象类型变
    public string OpenLabel => Category switch { ObjectCategory.Views => "打开视图", ObjectCategory.Functions => "查看定义", _ => "打开表" };
    public string DesignLabel => Category switch { ObjectCategory.Views => "设计视图", ObjectCategory.Functions => "设计函数", _ => "设计表" };
    public string NewLabel => Category switch { ObjectCategory.Views => "新建视图", ObjectCategory.Functions => "新建函数", _ => "新建表" };
    public string DeleteLabel => Category switch { ObjectCategory.Views => "删除视图", ObjectCategory.Functions => "删除函数", _ => "删除表" };

    partial void OnFilterChanged(string value) => ApplyFilter();

    /// <summary>切到某个容器的某类对象；selectName 用于「在树上点了表，这里选中它」。</summary>
    public async Task ShowAsync(ObjectNode? container, ObjectCategory category, string? selectName = null)
    {
        var sameList = container is not null && container == Container && category == Category && _all.Count > 0;
        Container = container;
        Category = category;

        if (sameList)
        {
            SelectByName(selectName);
            return;
        }

        var version = ++_version;
        _all = new();
        Items.Clear();
        OnPropertyChanged(nameof(HasItems));

        if (container is null)
        {
            Location = "";
            Hint = "在左侧双击打开连接，再选择数据库。";
            StatusText = "";
            return;
        }

        Location = container.Schema is null
            ? $"{container.Profile?.Name}  ›  {container.Database}"
            : $"{container.Profile?.Name}  ›  {container.Database}  ›  {container.Schema}";

        if (!(container.DatabaseNode?.IsConnected ?? false))
        {
            Hint = "数据库尚未打开，双击左侧数据库打开。";
            StatusText = "";
            return;
        }

        IsBusy = true;
        Hint = "正在载入…";
        try
        {
            var list = await _loader(container, category);
            if (version != _version) return;
            _all = list.ToList();
            ApplyFilter();
            Hint = _all.Count == 0 ? "没有对象。" : "";
            SelectByName(selectName);
        }
        catch (Exception ex)
        {
            if (version != _version) return;
            Hint = $"载入失败：{ex.Message}";
        }
        finally
        {
            if (version == _version) IsBusy = false;
        }
    }

    public Task RefreshAsync() => ReloadAsync(Selected?.Name);

    private async Task ReloadAsync(string? selectName)
    {
        _all.Clear();
        await ShowAsync(Container, Category, selectName);
    }

    public void Clear()
    {
        _version++;
        Container = null;
        _all = new();
        Items.Clear();
        RebuildListItems();
        Location = "";
        Hint = "在左侧双击打开连接，再选择数据库。";
        StatusText = "";
        OnPropertyChanged(nameof(HasItems));
    }

    private void ApplyFilter()
    {
        Items.Clear();
        var f = Filter.Trim();
        foreach (var n in _all)
            if (f.Length == 0 || n.Name.Contains(f, StringComparison.OrdinalIgnoreCase))
                Items.Add(n);
        RebuildListItems();
        OnPropertyChanged(nameof(HasItems));
        UpdateStatus();
    }

    private void SelectByName(string? name)
    {
        if (name is null) return;
        Selected = Items.FirstOrDefault(n => n.Name == name);
    }
}
