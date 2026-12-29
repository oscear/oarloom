using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Data.Common;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oarloom.App.Models;
using Oarloom.App.Services;
using Oarloom.Core.Abstractions;
using Oarloom.Core.Design;
using Oarloom.Core.Drivers;

namespace Oarloom.App.ViewModels.Tabs;

/// <summary>字段网格的一行。改属性直接写进草稿里的 ColumnDesign，并通知设计页重新判断有无修改。</summary>
public partial class ColumnRow : ObservableObject
{
    private readonly DesignTableTab _owner;
    public ColumnDesign Model { get; }

    public ColumnRow(DesignTableTab owner, ColumnDesign model)
    {
        _owner = owner;
        Model = model;
    }

    private void Set<T>(T current, T value, Action<T> assign, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(current, value)) return;
        assign(value);
        OnPropertyChanged(name);
        _owner.OnDraftChanged();
    }

    public string Name { get => Model.Name; set { Set(Model.Name, value, v => Model.Name = v); _owner.RefreshColumnReferences(); } }

    /// <summary>改类型时联动：不带长度的类型清空长度，必须带长度的补默认长度，不支持的属性清掉（照 HeidiSQL 的规则）。</summary>
    public string Type
    {
        get => Model.Type;
        set
        {
            if (Model.Type == value) return;
            Model.Type = value;
            var spec = DataTypeSpec.Find(_owner.DataTypes, value);
            if (spec is not null)
            {
                if (!spec.HasLength) { Model.Length = ""; Model.Scale = ""; }
                else if (Model.Length.Length == 0) Model.Length = spec.DefaultLength;
                if (!spec.HasScale) Model.Scale = "";
                if (!spec.CanUnsigned) { Model.Unsigned = false; Model.Zerofill = false; }
                if (!spec.HasCharset) { Model.Charset = ""; Model.Collation = ""; }
                if (spec.Category != TypeCategory.Integer) Model.AutoIncrement = false;
            }
            OnPropertyChanged(string.Empty);
            _owner.OnDraftChanged();
        }
    }

    public string Length { get => Model.Length; set => Set(Model.Length, value, v => Model.Length = v); }
    public string Scale { get => Model.Scale; set => Set(Model.Scale, value, v => Model.Scale = v); }

    public bool NotNull
    {
        get => Model.NotNull;
        set => Set(Model.NotNull, value || IsPrimaryKey, v => Model.NotNull = v);   // 主键列强制非空
    }

    public string Comment { get => Model.Comment; set => Set(Model.Comment, value, v => Model.Comment = v); }

    public IReadOnlyList<string> DefaultKinds { get; } = new[] { "无", "NULL", "文本", "表达式" };

    public string DefaultKindText
    {
        get => DefaultKinds[(int)Model.DefaultKind];
        set
        {
            var kind = (DefaultKind)Math.Max(0, Array.IndexOf(DefaultKinds.ToArray(), value));
            Set(Model.DefaultKind, kind, v => Model.DefaultKind = v);
            OnPropertyChanged(nameof(HasDefaultValue));
        }
    }

    public bool HasDefaultValue => Model.DefaultKind is DefaultKind.Text or DefaultKind.Expression;
    public string DefaultValue { get => Model.DefaultValue; set => Set(Model.DefaultValue, value, v => Model.DefaultValue = v); }

    public bool AutoIncrement
    {
        get => Model.AutoIncrement;
        set
        {
            Set(Model.AutoIncrement, value, v => Model.AutoIncrement = v);
            if (value) _owner.OnAutoIncrementSet(this);
        }
    }

    public bool Unsigned { get => Model.Unsigned; set => Set(Model.Unsigned, value, v => Model.Unsigned = v); }
    public bool Zerofill { get => Model.Zerofill; set => Set(Model.Zerofill, value, v => Model.Zerofill = v); }
    public string Charset { get => Model.Charset; set { Set(Model.Charset, value ?? "", v => Model.Charset = v); _ = _owner.LoadCollationsAsync(value ?? ""); } }
    public string Collation { get => Model.Collation; set => Set(Model.Collation, value ?? "", v => Model.Collation = v); }
    public bool OnUpdate { get => Model.OnUpdateCurrentTimestamp; set => Set(Model.OnUpdateCurrentTimestamp, value, v => Model.OnUpdateCurrentTimestamp = v); }
    public string UsingExpression { get => Model.UsingExpression; set => Set(Model.UsingExpression, value, v => Model.UsingExpression = v); }

    public bool IsPrimaryKey => _owner.Draft.PrimaryKey.Contains(Model.Id);

    /// <summary>「键」列：单主键显示钥匙，联合主键显示钥匙加序号。</summary>
    public string KeyText => !IsPrimaryKey ? "" : _owner.Draft.PrimaryKey.Count == 1 ? "🔑" : $"🔑{_owner.Draft.PrimaryKey.IndexOf(Model.Id) + 1}";

    private DataTypeSpec? Spec => DataTypeSpec.Find(_owner.DataTypes, Model.Type);
    public bool CanUnsigned => _owner.Features.Unsigned && Spec?.CanUnsigned == true;
    public bool CanCharset => _owner.Features.Charset && (Spec?.HasCharset ?? false);
    public bool CanOnUpdate => _owner.Features.OnUpdate && Model.Type.Trim().ToLowerInvariant() is "timestamp" or "datetime";
    public bool IsExisting => Model.OriginalName is not null;

    public void RaiseAll() => OnPropertyChanged(string.Empty);
}

/// <summary>索引 / 外键 / 检查三种子页的行共用这个基类：改属性后通知设计页。</summary>
public abstract partial class DesignRow : ObservableObject
{
    protected DesignTableTab Owner { get; }
    protected DesignRow(DesignTableTab owner) => Owner = owner;

    protected void Changed([System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        OnPropertyChanged(name);
        Owner.OnDraftChanged();
    }

    public void RaiseAll() => OnPropertyChanged(string.Empty);
}

public partial class IndexRow(DesignTableTab owner, IndexDesign model) : DesignRow(owner)
{
    public IndexDesign Model { get; } = model;
    public bool IsEditable => Model.ReadOnlyDefinition is null;

    public string Name { get => Model.Name; set { Model.Name = value; Changed(); } }
    public string Comment { get => Model.Comment; set { Model.Comment = value; Changed(); } }
    public string Method { get => Model.Method; set { Model.Method = value ?? ""; Changed(); } }

    public static readonly IReadOnlyList<string> KindNames = new[] { "Normal", "Unique", "Full Text" };
    public IReadOnlyList<string> Kinds => Owner.Features.IndexKinds.Select(k => KindNames[(int)k]).ToList();
    public string KindText
    {
        get => KindNames[(int)Model.Kind];
        set { Model.Kind = (IndexKind)Math.Max(0, Array.IndexOf(KindNames.ToArray(), value)); Changed(); }
    }

    public string ColumnsText => Model.ReadOnlyDefinition ??
        string.Join(", ", Model.Columns.Select(c => Owner.Draft.ColumnName(c.ColumnId)
                                                     + (c.Prefix.Trim().Length > 0 ? $"({c.Prefix.Trim()})" : "")
                                                     + (c.Descending ? " DESC" : "")));
}

public partial class ForeignKeyRow(DesignTableTab owner, ForeignKeyDesign model) : DesignRow(owner)
{
    public ForeignKeyDesign Model { get; } = model;

    public string Name { get => Model.Name; set { Model.Name = value; Changed(); } }
    public string RefSchema { get => Model.RefSchema; set { Model.RefSchema = value; Changed(); } }
    public string OnDelete { get => Model.OnDelete; set { Model.OnDelete = value ?? ""; Changed(); } }
    public string OnUpdate { get => Model.OnUpdate; set { Model.OnUpdate = value ?? ""; Changed(); } }

    public string RefTable
    {
        get => Model.RefTable;
        set
        {
            if (Model.RefTable == value) return;
            Model.RefTable = value ?? "";
            // 换了被引用的表，原来选的被引用字段就作废了
            Model.RefColumns.Clear();
            OnPropertyChanged(nameof(RefColumnsText));
            Changed();
        }
    }

    public string ColumnsText => string.Join(", ", Model.Columns.Select(Owner.Draft.ColumnName));
    public string RefColumnsText => string.Join(", ", Model.RefColumns);
}

public partial class CheckRow(DesignTableTab owner, CheckDesign model) : DesignRow(owner)
{
    public CheckDesign Model { get; } = model;
    public string Name { get => Model.Name; set { Model.Name = value; Changed(); } }
    public string Expression { get => Model.Expression; set { Model.Expression = value; Changed(); } }
}

/// <summary>
/// 设计表 / 新建表页，包含字段、索引、外键、检查、选项、注释、SQL 预览。
/// 打开时读一份原结构作快照，编辑都落在草稿上；保存时由表设计器对比两者生成脚本执行，成功后重新从库里读回。
/// </summary>
public partial class DesignTableTab : TabBase
{
    private readonly ConnectionProfile _profile;
    private readonly ObjectNode _container;
    private readonly TableDesigner _designer;
    private readonly IDbDriver _driver;
    private TableDesign? _original;
    private DbConnection? _conn;
    private bool _loading;

    public DesignTableTab(ObjectNode container, string? table)
    {
        _container = container;
        _profile = container.Profile!;
        _driver = DriverRegistry.Get(_profile.Engine);
        _designer = DesignerRegistry.Get(_profile.Engine);
        Draft = _designer.NewTable(container.Database!, container.Schema);
        _tableName = table;
        UpdateTitle();
    }

    private string? _tableName;

    public override string Key => _tableName is null ? $"newtable|{GetHashCode()}" : $"design|{_profile.Id}|{_container.Database}|{_container.Schema}|{_tableName}";
    public override string IconKey => "IcoDesignTable";
    public override string IconBrushKey => "IconTableBrush";

    public TableDesign Draft { get; private set; }
    public IReadOnlyList<DataTypeSpec> DataTypes => _designer.DataTypes;
    public IReadOnlyList<string> TypeNames => _designer.DataTypes.Select(t => t.Name).ToList();
    public DesignerFeatures Features => _designer.Features;
    public bool IsNew => _original is null;
    public bool IsMySql => _profile.Engine == DbEngine.MySql;
    public bool IsPostgres => _profile.Engine is DbEngine.PostgreSql or DbEngine.Kingbase;
    public bool HasSchemas => _profile.Engine.HasSchemaLayer();
    public Guid ProfileId => _profile.Id;
    public string? Database => _container.Database;
    public string? Schema => _container.Schema;

    /// <summary>由 MainViewModel 注入的对话框和保存后回调。</summary>
    public Func<string, string, Task<bool>>? Confirm { get; set; }
    public Func<string, string, Task>? Alert { get; set; }
    public Func<string, string, string, Task<string?>>? Prompt { get; set; }
    /// <summary>编辑索引 / 外键字段列表的对话框：(标题, 可选字段, 已选字段, 是否显示前缀和降序) → 新的已选字段；取消返回 null。</summary>
    public Func<string, IReadOnlyList<string>, IReadOnlyList<IndexColumnChoice>, bool, Task<IReadOnlyList<IndexColumnChoice>?>>? PickColumns { get; set; }
    /// <summary>保存成功：(原表名或 null, 新表名)。</summary>
    public Action<string?, string>? Saved { get; set; }

    public ObservableCollection<ColumnRow> Columns { get; } = new();
    public ObservableCollection<IndexRow> Indexes { get; } = new();
    public ObservableCollection<ForeignKeyRow> ForeignKeys { get; } = new();
    public ObservableCollection<CheckRow> Checks { get; } = new();

    public ObservableCollection<string> Charsets { get; } = new();
    public ObservableCollection<string> Collations { get; } = new();
    public ObservableCollection<string> TableCollations { get; } = new();
    public ObservableCollection<string> Engines { get; } = new();
    public ObservableCollection<string> RefTables { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasColumnSelected))]
    [NotifyCanExecuteChangedFor(nameof(DeleteColumnCommand), nameof(InsertColumnCommand), nameof(TogglePrimaryKeyCommand), nameof(MoveUpCommand), nameof(MoveDownCommand))]
    private ColumnRow? _selectedColumn;

    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(DeleteIndexCommand), nameof(EditIndexColumnsCommand))] private IndexRow? _selectedIndex;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(DeleteForeignKeyCommand), nameof(EditForeignKeyColumnsCommand), nameof(EditRefColumnsCommand))] private ForeignKeyRow? _selectedForeignKey;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(DeleteCheckCommand))] private CheckRow? _selectedCheck;

    /// <summary>当前子页：0 字段 1 索引 2 外键 3 检查 4 选项 5 注释 6 SQL 预览。工具栏按它切换按钮。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OnFieldsPage), nameof(OnIndexesPage), nameof(OnForeignKeysPage), nameof(OnChecksPage))]
    private int _subTab;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private bool _hasChanges;

    [ObservableProperty] private string _sqlPreview = "";

    public bool HasColumnSelected => SelectedColumn is not null;
    public bool OnFieldsPage => SubTab == 0;
    public bool OnIndexesPage => SubTab == 1;
    public bool OnForeignKeysPage => SubTab == 2;
    public bool OnChecksPage => SubTab == 3;

    // 表级属性（选项 / 注释页）
    public string TableComment { get => Draft.Comment; set { Draft.Comment = value; OnPropertyChanged(); OnDraftChanged(); } }
    public string TableEngine { get => Draft.Engine; set { Draft.Engine = value ?? ""; OnPropertyChanged(); OnDraftChanged(); } }
    public string TableCharset { get => Draft.Charset; set { Draft.Charset = value ?? ""; OnPropertyChanged(); OnDraftChanged(); _ = LoadTableCollationsAsync(value ?? ""); } }
    public string TableCollation { get => Draft.Collation; set { Draft.Collation = value ?? ""; OnPropertyChanged(); OnDraftChanged(); } }
    public string TableAutoIncrement { get => Draft.AutoIncrementValue; set { Draft.AutoIncrementValue = value; OnPropertyChanged(); OnDraftChanged(); } }

    partial void OnSubTabChanged(int value)
    {
        if (value == 6) RefreshPreview();
    }

    private void UpdateTitle() =>
        Title = _tableName is null
            ? $"无标题 @{_container.Schema ?? _container.Database} ({_profile.Name}) - 表"
            : $"{_tableName} @{_container.Schema ?? _container.Database} ({_profile.Name}) - 表";

    // ================= 载入 =================

    public async Task LoadAsync()
    {
        IsBusy = true;
        _loading = true;
        try
        {
            _conn ??= await ConnectionManager.OpenDedicatedAsync(_profile, _container.Database);
            if (_tableName is not null)
            {
                _original = await _designer.LoadAsync(_conn, _container.Database!, _container.Schema, _tableName);
                Draft = _original.Clone();
            }
            RebuildRows();
            StatusText = IsNew ? "新建表：添加字段后保存" : $"字段 {Columns.Count} 个，索引 {Indexes.Count} 个，外键 {ForeignKeys.Count} 个";

            var tables = await _driver.ListTablesAsync(_conn, _container.Database!, _container.Schema);
            RefTables.Clear();
            foreach (var t in tables.Where(t => t.Kind != "VIEW")) RefTables.Add(t.Name);

            if (IsMySql)
            {
                foreach (var e in await _designer.ListEnginesAsync(_conn)) Engines.Add(e);
                foreach (var c in await _designer.ListCharsetsAsync(_conn)) Charsets.Add(c);
                await LoadTableCollationsAsync(Draft.Charset);
            }
            if (IsNew && Columns.Count == 0) AddColumn();
        }
        catch (Exception ex)
        {
            StatusText = $"载入失败：{ex.Message}";
        }
        finally
        {
            _loading = false;
            IsBusy = false;
            OnDraftChanged();
        }
    }

    private void RebuildRows()
    {
        Columns.Clear();
        foreach (var c in Draft.Columns) Columns.Add(new ColumnRow(this, c));
        Indexes.Clear();
        foreach (var i in Draft.Indexes) Indexes.Add(new IndexRow(this, i));
        ForeignKeys.Clear();
        foreach (var f in Draft.ForeignKeys) ForeignKeys.Add(new ForeignKeyRow(this, f));
        Checks.Clear();
        foreach (var c in Draft.Checks) Checks.Add(new CheckRow(this, c));
        SelectedColumn = Columns.FirstOrDefault();
        OnPropertyChanged(nameof(TableComment));
        OnPropertyChanged(nameof(TableEngine));
        OnPropertyChanged(nameof(TableCharset));
        OnPropertyChanged(nameof(TableCollation));
        OnPropertyChanged(nameof(TableAutoIncrement));
        OnPropertyChanged(nameof(IsNew));
    }

    public async Task LoadCollationsAsync(string charset)
    {
        if (!IsMySql || _conn is null) return;
        Collations.Clear();
        foreach (var c in await _designer.ListCollationsAsync(_conn, charset)) Collations.Add(c);
    }

    private async Task LoadTableCollationsAsync(string charset)
    {
        if (!IsMySql || _conn is null) return;
        TableCollations.Clear();
        foreach (var c in await _designer.ListCollationsAsync(_conn, charset)) TableCollations.Add(c);
    }

    partial void OnSelectedColumnChanged(ColumnRow? value)
    {
        if (value?.CanCharset == true) _ = LoadCollationsAsync(value.Charset);
    }

    /// <summary>草稿任何一处变化都重新判断有无修改（生成脚本很便宜，只是字符串拼接）。</summary>
    public void OnDraftChanged()
    {
        if (_loading) return;
        HasChanges = IsNew ? Draft.Columns.Count > 0 : !_designer.BuildScript(_original, Draft).IsEmpty;
        if (SubTab == 6) RefreshPreview();
    }

    /// <summary>字段改名后，索引、外键、主键列表里显示的字段名跟着刷新（它们引用的是字段 Id，数据本身不用改）。</summary>
    public void RefreshColumnReferences()
    {
        foreach (var i in Indexes) i.RaiseAll();
        foreach (var f in ForeignKeys) f.RaiseAll();
    }

    [RelayCommand]
    public void RefreshPreview()
    {
        try
        {
            var script = _designer.BuildScript(_original, Draft);
            var head = string.Join("\n", script.Notes.Select(n => $"-- {n}"));
            SqlPreview = script.IsEmpty ? "-- 没有修改" : (head.Length > 0 ? head + "\n\n" : "") + script.ToText();
        }
        catch (Exception ex)
        {
            SqlPreview = $"-- 无法生成脚本：{ex.Message}";
        }
    }

    // ================= 字段 =================

    [RelayCommand]
    public void AddColumn()
    {
        // 添加到当前行之后，并沿用当前行的类型（照 HeidiSQL），但不沿用自增
        var at = SelectedColumn is null ? Draft.Columns.Count : Draft.Columns.IndexOf(SelectedColumn.Model) + 1;
        InsertColumnAt(at, SelectedColumn?.Model);
    }

    private bool HasSelection() => SelectedColumn is not null;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    public void InsertColumn() => InsertColumnAt(Draft.Columns.IndexOf(SelectedColumn!.Model), SelectedColumn.Model);

    private void InsertColumnAt(int index, ColumnDesign? template)
    {
        var c = _designer.NewColumn();
        if (template is not null)
        {
            c.Type = template.Type;
            c.Length = template.Length;
            c.Scale = template.Scale;
            c.Unsigned = template.Unsigned;
        }
        var n = 1;
        while (Draft.Columns.Any(x => x.Name == $"column{n}")) n++;
        c.Name = Draft.Columns.Count == 0 && IsNew ? "id" : $"column{n}";
        Draft.Columns.Insert(index, c);
        var row = new ColumnRow(this, c);
        Columns.Insert(index, row);
        SelectedColumn = row;
        OnDraftChanged();
    }

    /// <summary>删字段时，同步把它从主键、索引、外键里拿掉；拿空了的索引和外键一起删。</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    public void DeleteColumn()
    {
        var row = SelectedColumn!;
        var index = Columns.IndexOf(row);
        var id = row.Model.Id;
        Draft.Columns.Remove(row.Model);
        Columns.Remove(row);
        Draft.PrimaryKey.Remove(id);
        foreach (var ix in Indexes.ToList())
        {
            ix.Model.Columns.RemoveAll(c => c.ColumnId == id);
            if (ix.Model.Columns.Count == 0 && ix.IsEditable) { Draft.Indexes.Remove(ix.Model); Indexes.Remove(ix); }
        }
        foreach (var fk in ForeignKeys.Where(f => f.Model.Columns.Contains(id)).ToList())
        {
            Draft.ForeignKeys.Remove(fk.Model);
            ForeignKeys.Remove(fk);
        }
        SelectedColumn = Columns.Count == 0 ? null : Columns[Math.Min(index, Columns.Count - 1)];
        RefreshKeys();
        RefreshColumnReferences();
        OnDraftChanged();
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    public void TogglePrimaryKey()
    {
        var row = SelectedColumn!;
        if (!Draft.PrimaryKey.Remove(row.Model.Id))
        {
            Draft.PrimaryKey.Add(row.Model.Id);
            row.Model.NotNull = true;
        }
        RefreshKeys();
        OnDraftChanged();
    }

    private void RefreshKeys()
    {
        foreach (var c in Columns) c.RaiseAll();
    }

    /// <summary>MySQL 一张表只能有一个自增列，勾上一个就去掉其他的。</summary>
    public void OnAutoIncrementSet(ColumnRow row)
    {
        foreach (var other in Columns.Where(c => c != row && c.Model.AutoIncrement))
        {
            other.Model.AutoIncrement = false;
            other.RaiseAll();
        }
        OnDraftChanged();
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    public void MoveUp() => Move(-1);

    [RelayCommand(CanExecute = nameof(HasSelection))]
    public void MoveDown() => Move(1);

    private void Move(int delta)
    {
        var row = SelectedColumn!;
        var from = Columns.IndexOf(row);
        var to = from + delta;
        if (to < 0 || to >= Columns.Count) return;
        if (!Features.ReorderColumns && row.IsExisting)
        {
            StatusText = $"{_profile.Engine.DisplayName()} 不支持调整已有字段的顺序";
            return;
        }
        Draft.Columns.RemoveAt(from);
        Draft.Columns.Insert(to, row.Model);
        Columns.Move(from, to);
        SelectedColumn = row;
        OnDraftChanged();
    }

    // ================= 索引 =================

    /// <summary>添加索引：先建一行，马上弹出字段选择框（不预填字段）。</summary>
    [RelayCommand]
    public async Task AddIndexAsync()
    {
        var ix = new IndexDesign { Name = $"idx_{Draft.Name.Trim()}_{Draft.Indexes.Count + 1}".Replace("idx__", "idx_") };
        Draft.Indexes.Add(ix);
        var row = new IndexRow(this, ix);
        Indexes.Add(row);
        SelectedIndex = row;
        OnDraftChanged();
        await EditIndexColumnsAsync();
    }

    private bool HasIndex() => SelectedIndex is not null;
    private bool HasEditableIndex() => SelectedIndex?.IsEditable == true;

    [RelayCommand(CanExecute = nameof(HasIndex))]
    public void DeleteIndex()
    {
        var row = SelectedIndex!;
        Draft.Indexes.Remove(row.Model);
        Indexes.Remove(row);
        SelectedIndex = Indexes.LastOrDefault();
        OnDraftChanged();
    }

    [RelayCommand(CanExecute = nameof(HasEditableIndex))]
    public async Task EditIndexColumnsAsync()
    {
        if (SelectedIndex is not { IsEditable: true } row || PickColumns is null) return;
        var current = row.Model.Columns.Select(c => new IndexColumnChoice(Draft.ColumnName(c.ColumnId), c.Prefix, c.Descending)).ToList();
        var picked = await PickColumns("索引字段", Draft.Columns.Select(c => c.Name).ToList(), current, true);
        if (picked is null) return;
        row.Model.Columns = picked
            .Select(p => Draft.Columns.FirstOrDefault(c => c.Name == p.Name) is { } col ? new IndexColumn { ColumnId = col.Id, Prefix = p.Prefix, Descending = p.Descending } : null)
            .Where(c => c is not null).Cast<IndexColumn>().ToList();
        row.RaiseAll();
        OnDraftChanged();
    }

    // ================= 外键 =================

    /// <summary>添加外键：先建一行，马上弹出字段选择框；被引用的表和字段在网格里继续填。</summary>
    [RelayCommand]
    public async Task AddForeignKeyAsync()
    {
        var fk = new ForeignKeyDesign { Name = $"fk_{Draft.Name.Trim()}_{Draft.ForeignKeys.Count + 1}".Replace("fk__", "fk_") };
        Draft.ForeignKeys.Add(fk);
        var row = new ForeignKeyRow(this, fk);
        ForeignKeys.Add(row);
        SelectedForeignKey = row;
        OnDraftChanged();
        await EditForeignKeyColumnsAsync();
    }

    private bool HasForeignKey() => SelectedForeignKey is not null;

    [RelayCommand(CanExecute = nameof(HasForeignKey))]
    public void DeleteForeignKey()
    {
        var row = SelectedForeignKey!;
        Draft.ForeignKeys.Remove(row.Model);
        ForeignKeys.Remove(row);
        SelectedForeignKey = ForeignKeys.LastOrDefault();
        OnDraftChanged();
    }

    [RelayCommand(CanExecute = nameof(HasForeignKey))]
    public async Task EditForeignKeyColumnsAsync()
    {
        if (SelectedForeignKey is not { } row || PickColumns is null) return;
        var current = row.Model.Columns.Select(id => new IndexColumnChoice(Draft.ColumnName(id), "", false)).ToList();
        var picked = await PickColumns("外键字段", Draft.Columns.Select(c => c.Name).ToList(), current, false);
        if (picked is null) return;
        row.Model.Columns = picked.Select(p => Draft.Columns.FirstOrDefault(c => c.Name == p.Name)?.Id).Where(id => id is not null).Select(id => id!.Value).ToList();
        row.RaiseAll();
        OnDraftChanged();
    }

    /// <summary>被引用的字段：从被引用表的真实结构里选。</summary>
    [RelayCommand(CanExecute = nameof(HasForeignKey))]
    public async Task EditRefColumnsAsync()
    {
        if (SelectedForeignKey is not { } row || PickColumns is null || _conn is null) return;
        if (string.IsNullOrWhiteSpace(row.RefTable)) { StatusText = "请先选择被引用的表"; return; }
        try
        {
            var schema = row.RefSchema.Trim().Length > 0 ? row.RefSchema.Trim() : _container.Schema;
            var def = await _driver.DescribeTableAsync(_conn, _container.Database!, schema, row.RefTable);
            var current = row.Model.RefColumns.Select(n => new IndexColumnChoice(n, "", false)).ToList();
            // 默认预选被引用表的主键，这是绝大多数外键的写法
            if (current.Count == 0) current = def.Columns.Where(c => c.IsPrimaryKey).Select(c => new IndexColumnChoice(c.Name, "", false)).ToList();
            var picked = await PickColumns("被引用的字段", def.Columns.Select(c => c.Name).ToList(), current, false);
            if (picked is null) return;
            row.Model.RefColumns = picked.Select(p => p.Name).ToList();
            row.RaiseAll();
            OnDraftChanged();
        }
        catch (Exception ex)
        {
            StatusText = $"读取表 {row.RefTable} 的字段失败：{ex.Message}";
        }
    }

    // ================= 检查 =================

    [RelayCommand]
    public void AddCheck()
    {
        var ck = new CheckDesign { Name = $"ck_{Draft.Name.Trim()}_{Draft.Checks.Count + 1}".Replace("ck__", "ck_") };
        Draft.Checks.Add(ck);
        var row = new CheckRow(this, ck);
        Checks.Add(row);
        SelectedCheck = row;
        OnDraftChanged();
    }

    private bool HasCheck() => SelectedCheck is not null;

    [RelayCommand(CanExecute = nameof(HasCheck))]
    public void DeleteCheck()
    {
        var row = SelectedCheck!;
        Draft.Checks.Remove(row.Model);
        Checks.Remove(row);
        SelectedCheck = Checks.LastOrDefault();
        OnDraftChanged();
    }

    // ================= 保存 =================

    private bool CanSave() => HasChanges && !IsBusy;

    /// <summary>保存：校验 → 新表先问表名 → 生成并执行脚本 → 从库里重新读回结构，刷新树和对象页。</summary>
    [RelayCommand(CanExecute = nameof(CanSave))]
    public async Task SaveAsync()
    {
        if (_conn is null) return;
        if (IsNew && string.IsNullOrWhiteSpace(Draft.Name))
        {
            var name = Prompt is null ? null : await Prompt("表名", "输入表名：", "");
            if (string.IsNullOrWhiteSpace(name)) return;
            Draft.Name = name.Trim();
        }

        var error = _designer.Validate(Draft);
        if (error is not null)
        {
            StatusText = error;
            if (Alert is not null) await Alert("无法保存", error);
            return;
        }

        var script = _designer.BuildScript(_original, Draft);
        if (script.IsEmpty) { HasChanges = false; return; }

        IsBusy = true;
        SaveCommand.NotifyCanExecuteChanged();
        var oldName = _original?.OriginalName;
        try
        {
            var started = DateTime.Now;
            try
            {
                await _designer.ExecuteAsync(_conn, script);
                Services.HistoryLog.Add(_container.Profile!, _container.Schema ?? _container.Database, script.ToText(), DateTime.Now - started);
            }
            catch (Exception ex)
            {
                Services.HistoryLog.Add(_container.Profile!, _container.Schema ?? _container.Database, script.ToText(), DateTime.Now - started, ex.GetBaseException().Message);
                throw;
            }
            _tableName = Draft.Name.Trim();
            _original = await _designer.LoadAsync(_conn, _container.Database!, _container.Schema, _tableName);
            Draft = _original.Clone();
            _loading = true;
            RebuildRows();
            _loading = false;
            HasChanges = false;
            UpdateTitle();
            OnPropertyChanged(nameof(Key));
            StatusText = $"已保存（{DateTime.Now:HH:mm:ss}）";
            if (SubTab == 6) RefreshPreview();
            Saved?.Invoke(oldName, _tableName);
        }
        catch (DesignExecutionException ex)
        {
            var where = script.Statements.Count > 1 ? $"第 {ex.Index + 1} 条语句（共 {script.Statements.Count} 条）执行失败" : "执行失败";
            var state = ex.RolledBack ? "全部修改已回滚，表没有变化。"
                : ex.Index == 0 ? "表没有变化。" : $"前 {ex.Index} 条已经生效（该数据库的结构修改不能回滚），请刷新后检查。";
            StatusText = $"保存失败：{ex.Message}";
            if (Alert is not null) await Alert("保存失败", $"{where}：\n{ex.Message}\n\n{state}\n\n{ex.Statement}");
            if (!ex.RolledBack && ex.Index > 0) await ReloadAfterPartialFailureAsync();
        }
        catch (Exception ex)
        {
            StatusText = $"保存失败：{ex.Message}";
            if (Alert is not null) await Alert("保存失败", ex.Message);
        }
        finally
        {
            IsBusy = false;
            SaveCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>MySQL / 达梦部分语句已生效时，以库里的真实结构为新的原快照，保留用户草稿继续改。</summary>
    private async Task ReloadAfterPartialFailureAsync()
    {
        if (_conn is null || _original?.OriginalName is null) return;
        try
        {
            var name = _original.OriginalName;
            _original = await _designer.LoadAsync(_conn, _container.Database!, _container.Schema, name);
        }
        catch
        {
            // 表名已经改掉等情况读不回来，保持原快照，由用户刷新
        }
        OnDraftChanged();
    }

    public async Task<bool> ConfirmCloseAsync() =>
        !HasChanges || Confirm is null || await Confirm("未保存的修改", $"「{(Draft.Name.Length > 0 ? Draft.Name : "新表")}」的结构修改还没有保存，要放弃吗？");

    public override async ValueTask DisposeAsync()
    {
        if (_conn is not null) await _conn.DisposeAsync();
        _conn = null;
    }
}

/// <summary>字段选择对话框的一项。</summary>
public sealed record IndexColumnChoice(string Name, string Prefix, bool Descending);
