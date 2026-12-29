using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Data.Common;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oarloom.App.Models;
using Oarloom.App.Services;
using Oarloom.Core.Abstractions;
using Oarloom.Core.Drivers;
using Oarloom.Core.Query;

namespace Oarloom.App.ViewModels.Tabs;

/// <summary>「列」下拉里的一项：字段名 + 显示与否。</summary>
public partial class ColumnToggle : ObservableObject
{
    public required string Name { get; init; }
    [ObservableProperty] private bool _visible = true;
}

/// <summary>
/// 表数据标签页，双击表后打开的数据窗口：浏览、筛选、排序、翻页，以及增删改。
///
/// 内存纪律：永远只持有当前这一页。翻页是重新发一条带 LIMIT/OFFSET 的查询，
/// 而不是把整表拉到本地再在内存里翻——后者正是不少客户端打开大表就卡死的原因。
/// 每个数据页用自己的独占连接，关页签即释放。
///
/// 编辑模型：改动先记在行上（修改 / 新增 / 待删除），点「应用」时一次性在事务里提交。
/// </summary>
public partial class TableDataTab : TabBase
{
    private readonly ConnectionProfile _profile;
    private readonly IDbDriver _driver;
    private readonly string _database;
    private readonly string? _schema;
    private readonly string _table;
    private readonly bool _isView;
    private readonly QueryExecutor _executor = new();
    private DbConnection? _conn;
    private TableDefinition? _definition;
    /// <summary>同一时刻只让一条查询用这条连接：连点排序、应用、翻页时排队，不会互相抢连接而静默失败。</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);
    /// <summary>当前这次载入，用于底部的「停止」。</summary>
    private CancellationTokenSource? _loadCts;

    /// <summary>最近一次载入 / 保存的错误，显示在表格上方的红色提示条里，直到下次成功。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string _errorMessage = "";

    public bool HasError => ErrorMessage.Length > 0;

    private void ReportError(string message, Exception? ex = null)
    {
        ErrorMessage = message;
        StatusText = message;
        Services.AppLog.Error($"表数据页「{_table}」", ex?.ToString() ?? message);
    }

    public TableDataTab(ObjectNode node)
    {
        _profile = node.Profile!;
        _driver = DriverRegistry.Get(_profile.Engine);
        _database = node.Database!;
        _schema = node.Schema;
        _table = node.Name;
        _isView = node.Kind == DbObjectKind.View;
        Title = $"{_table} @{(_schema ?? _database)} ({_profile.Name})";
        _executor.Dialect = SqlDialect.For(_profile.Engine);
        _executor.StatementExecuted = (sql, elapsed, error) => HistoryLog.Add(_profile, _database, sql, elapsed, error);
    }

    public IDbDriver Driver => _driver;
    public ConnectionProfile Profile => _profile;
    public string Database => _database;
    public string? Schema => _schema;
    public string TableName => _table;
    public bool IsView => _isView;
    public TableDefinition? Definition => _definition;

    public override string Key => $"data|{_profile.Id}|{_database}|{_schema}|{_table}";
    public override string IconKey => _isView ? "IcoView" : "IcoTable";
    public override string IconBrushKey => _isView ? "IconViewBrush" : "IconTableBrush";

    /// <summary>由 MainViewModel 注入：有未保存修改时询问是否放弃，以及报错弹框。</summary>
    public Func<string, string, Task<bool>>? Confirm { get; set; }
    public Func<string, string, Task>? Alert { get; set; }

    public IReadOnlyList<ResultColumn> Columns { get; private set; } = Array.Empty<ResultColumn>();

    /// <summary>列头第二行的类型和主键标记：读到表结构后用库里的完整类型（varchar(64)），读不到就用驱动给的类型名。</summary>
    public IReadOnlyList<Controls.ColumnHeaderInfo>? HeaderInfo { get; private set; }

    private void UpdateHeaderInfo()
    {
        // 「查看 → 显示列类型」关着时列头只有字段名，类型仍留在鼠标提示里
        var showTypes = Services.AppSettings.Current.ShowColumnTypes;
        HeaderInfo = Columns.Select(c =>
        {
            var def = _definition?.Columns.FirstOrDefault(d => string.Equals(d.Name, c.Name, StringComparison.OrdinalIgnoreCase));
            var type = def?.DataType ?? c.DbTypeName.ToLowerInvariant();
            return new Controls.ColumnHeaderInfo(showTypes ? type : "", def?.IsPrimaryKey ?? false, SortDirectionOf(c.Name), def?.Comment ?? type);
        }).ToList();
        OnPropertyChanged(nameof(HeaderInfo));
    }

    /// <summary>「显示列类型」改过之后重画列头。</summary>
    public void RefreshHeaders() => UpdateHeaderInfo();
    public ObservableCollection<GridRow> Rows { get; } = new();

    [ObservableProperty] private int _pageSize = 1000;

    /// <summary>底部「限制记录」设置：勾选时每页 PageSizeInput 条，不勾选一次显示全部记录。</summary>
    [ObservableProperty] private bool _limitRecords = true;
    [ObservableProperty] private int _pageSizeInput = 1000;

    public string PageSettingText => LimitRecords ? $"每页 {PageSize} 条" : "全部记录";
    [ObservableProperty] private long _offset;
    [ObservableProperty] private bool _hasMore;
    [ObservableProperty] private string _whereClause = "";
    /// <summary>筛选与排序面板（筛选和排序合成一个面板、一个「应用」按钮）。</summary>
    [ObservableProperty] private bool _showFilter;
    [ObservableProperty] private bool _showSort;

    /// <summary>筛选面板：可视化条件，或切到 SQL 模式手写 WHERE。</summary>
    public ObservableCollection<FilterRow> Filters { get; } = new();
    public ObservableCollection<SortRow> Sorts { get; } = new();
    [ObservableProperty] private bool _filterSqlMode;

    /// <summary>当前生效的 WHERE / ORDER BY（点「应用」时才更新），翻页、末页、导出都用它。</summary>
    [ObservableProperty] private string _activeWhere = "";
    [ObservableProperty] private string _activeOrder = "";

    public IReadOnlyList<string> ColumnNames => Columns.Select(c => c.Name).ToList();

    /// <summary>工具栏「列」按钮的下拉面板：每一列一个勾，去掉勾就不在网格里显示。</summary>
    [ObservableProperty] private bool _showColumnPicker;

    public ObservableCollection<ColumnToggle> ColumnToggles { get; } = new();

    /// <summary>有列被勾上/取消时通知视图刷新网格列的可见性。</summary>
    public event Action? ColumnVisibilityChanged;

    private void RebuildColumnToggles()
    {
        var kept = ColumnToggles.Where(t => !t.Visible).Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var t in ColumnToggles) t.PropertyChanged -= OnColumnToggleChanged;
        ColumnToggles.Clear();
        foreach (var c in Columns)
        {
            var toggle = new ColumnToggle { Name = c.Name, Visible = !kept.Contains(c.Name) };
            toggle.PropertyChanged += OnColumnToggleChanged;
            ColumnToggles.Add(toggle);
        }
        ColumnVisibilityChanged?.Invoke();
    }

    private void OnColumnToggleChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ColumnToggle.Visible)) ColumnVisibilityChanged?.Invoke();
    }

    /// <summary>「全部显示」：把所有列勾回来。</summary>
    [RelayCommand]
    private void ShowAllColumns()
    {
        foreach (var t in ColumnToggles) t.Visible = true;
    }
    [ObservableProperty] private string _sqlText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecordText))]
    private int _selectedIndex = -1;

    /// <summary>视图不可编辑；表在读到表结构后才可编辑（要靠它定位记录、决定参数类型）。</summary>
    [ObservableProperty] private bool _isEditable;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyChangesCommand), nameof(DiscardChangesCommand))]
    private bool _hasChanges;

    /// <summary>定位记录用的是什么（主键 / 唯一索引 / 全部字段），显示在底部提示里。</summary>
    [ObservableProperty] private string _locatorNote = "";

    public bool CanPrev => Offset > 0;
    public long PageNumber => Offset / Math.Max(1, PageSize) + 1;

    /// <summary>底部右侧的记录位置，格式：「第 1 条记录 (共 1000 条) 于第 1 页」。</summary>
    public string RecordText => Rows.Count == 0
        ? "没有记录"
        : $"第 {(SelectedIndex < 0 ? 0 : Offset + SelectedIndex + 1)} 条记录 (共 {Rows.Count} 条) 于第 {PageNumber} 页";

    // ================= 浏览 =================

    [RelayCommand]
    public async Task LoadAsync()
    {
        if (!await ConfirmDiscardAsync()) return;
        await ReloadAsync();
    }

    private async Task ReloadAsync()
    {
        await _gate.WaitAsync();
        IsBusy = true;
        try
        {
            var conn = await EnsureConnectionAsync();
            await EnsureDefinitionAsync();

            // 没指定排序时按主键排：PG 等引擎不排序时记录一被修改位置就会变，LIMIT/OFFSET 翻页还可能重复或漏行；
            // 主键上有索引，排序不增加大表的负担
            var order = string.IsNullOrWhiteSpace(ActiveOrder) ? DefaultOrder() : ActiveOrder;

            // 多取一行用来判断「还有没有下一页」，不用额外发 COUNT(*)（大表上 COUNT 本身就很慢）
            string Browse(int limit) => _driver.BuildBrowseQuery(_schema, _table,
                string.IsNullOrWhiteSpace(ActiveWhere) ? null : ActiveWhere,
                order, Offset, limit);
            SqlText = Browse(PageSize);

            _executor.FetchSize = PageSize + 1;
            _executor.Transaction = _tx;
            _loadCts?.Dispose();
            _loadCts = new CancellationTokenSource();
            var outcome = await _executor.ExecuteScriptAsync(conn, Browse(PageSize + 1), _loadCts.Token);

            // 连接在空闲期间被断开时，第一条语句才会发现；重连后原样重试一次
            if (!outcome.Success && IsConnectionError(outcome.Error) && _tx is null)
            {
                StatusText = "连接已断开，正在重连…";
                conn = await EnsureConnectionAsync();
                outcome = await _executor.ExecuteScriptAsync(conn, Browse(PageSize + 1), _loadCts.Token);
            }

            if (!outcome.Success)
            {
                ReportError($"载入失败：{outcome.Error}\n{Browse(PageSize + 1)}");
                return;
            }
            ErrorMessage = "";

            var rs = outcome.ResultSets.Count > 0 ? outcome.ResultSets[0] : null;
            if (rs is null) { StatusText = "无结果"; return; }

            if (!Columns.Select(c => c.Name).SequenceEqual(rs.Columns.Select(c => c.Name)))
            {
                Columns = rs.Columns;
                OnPropertyChanged(nameof(Columns));
                RebuildColumnToggles();
                OnPropertyChanged(nameof(ColumnNames));
            }
            ClearRows();

            HasMore = rs.Rows.Count > PageSize;
            var take = Math.Min(rs.Rows.Count, PageSize);
            for (var i = 0; i < take; i++) AddRow(new GridRow(rs.Rows[i]));

            SelectedIndex = Rows.Count > 0 ? 0 : -1;
            _currentRow = -1;
            SetCurrentCell(SelectedIndex, Math.Max(0, _currentCol));
            if (IsFormView) RebuildForm();
            OnPropertyChanged(nameof(CanPrev));
            OnPropertyChanged(nameof(PageNumber));
            OnPropertyChanged(nameof(RecordText));
            StatusText = $"耗时 {rs.Elapsed.TotalMilliseconds:F0} ms";
            UpdateEditability();
            UpdateHeaderInfo();
        }
        catch (OperationCanceledException)
        {
            StatusText = "已停止载入";
        }
        catch (Exception ex)
        {
            ReportError($"载入失败：{ex.GetBaseException().Message}", ex);
            await DropBrokenConnectionAsync();
        }
        finally
        {
            IsBusy = false;
            _gate.Release();
        }
    }

    /// <summary>底部「停止」：中断正在进行的载入（大表翻页时有用）。</summary>
    [RelayCommand]
    private void StopLoad() => _loadCts?.Cancel();

    /// <summary>首次载入前读一次表结构：用于默认排序、判断能否编辑、决定用哪些列定位记录。</summary>
    private async Task EnsureDefinitionAsync()
    {
        if (_isView || _definition is not null || _conn is null) return;
        // 表结构只是锦上添花（默认排序、编辑），最多等几秒；读不到就先把数据显示出来，暂时只读
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            _definition = await _driver.DescribeTableAsync(_conn, _database, _schema, _table, timeout.Token);
            LocatorNote = "";
        }
        catch (OperationCanceledException)
        {
            LocatorNote = "读取表结构超时，暂时只读（点刷新重试）";
        }
        catch (Exception ex)
        {
            LocatorNote = $"读取表结构失败，暂时只读：{ex.Message}";
        }
    }

    private string? DefaultOrder()
    {
        var pk = _definition?.Columns.Where(c => c.IsPrimaryKey).Select(c => _driver.QuoteIdentifier(c.Name)).ToList();
        return pk is { Count: > 0 } ? string.Join(", ", pk) : null;
    }

    private void UpdateEditability()
    {
        if (_definition is null || Columns.Count == 0) return;
        var (cols, basis) = RowChangeWriter.ResolveLocatorColumns(_driver, Columns, _definition);
        IsEditable = cols.Length > 0;
        LocatorNote = IsEditable ? $"按{basis}定位记录" : "该表无法定位记录，只读";
    }

    [RelayCommand]
    public async Task NextPageAsync()
    {
        if (!HasMore || !await ConfirmDiscardAsync()) return;
        Offset += PageSize;
        await ReloadAsync();
    }

    [RelayCommand]
    public async Task PrevPageAsync()
    {
        if (Offset == 0 || !await ConfirmDiscardAsync()) return;
        Offset = Math.Max(0, Offset - PageSize);
        await ReloadAsync();
    }

    [RelayCommand]
    public async Task FirstPageAsync()
    {
        if (!await ConfirmDiscardAsync()) return;
        Offset = 0;
        await ReloadAsync();
    }

    /// <summary>末页需要知道总行数，只有用户点了才发 COUNT(*)。</summary>
    [RelayCommand]
    public async Task LastPageAsync()
    {
        if (!await ConfirmDiscardAsync()) return;
        await _gate.WaitAsync();
        IsBusy = true;
        try
        {
            var conn = await EnsureConnectionAsync();
            var where = string.IsNullOrWhiteSpace(ActiveWhere) ? "" : $" WHERE {ActiveWhere}";
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = _tx;
            cmd.CommandText = $"SELECT COUNT(*) FROM {_driver.QualifiedName(_schema, _table)}{where}";
            var total = Convert.ToInt64(await cmd.ExecuteScalarAsync());
            Offset = total == 0 ? 0 : (total - 1) / PageSize * PageSize;
        }
        catch (Exception ex)
        {
            ReportError($"统计行数失败：{ex.GetBaseException().Message}", ex);
            return;
        }
        finally
        {
            IsBusy = false;
            _gate.Release();
        }
        await ReloadAsync();
    }

    /// <summary>「限制记录」设置的确定：换每页条数后回到第一页。</summary>
    [RelayCommand]
    public async Task ApplyPageSettingsAsync()
    {
        if (!await ConfirmDiscardAsync()) return;
        // 不限制时用一个足够大的数当每页条数，分页语句照常拼，各引擎都能接受
        PageSize = LimitRecords ? Math.Clamp(PageSizeInput, 1, 1_000_000) : int.MaxValue - 1;
        PageSizeInput = LimitRecords ? PageSize : PageSizeInput;
        Offset = 0;
        OnPropertyChanged(nameof(PageSettingText));
        await ReloadAsync();
    }

    /// <summary>筛选、排序面板上的「应用」：把面板内容变成生效条件，回到第一页重新查询。</summary>
    [RelayCommand]
    private async Task ApplyFilterAsync()
    {
        if (!await ConfirmDiscardAsync()) return;
        ActiveWhere = FilterSqlMode
            ? WhereClause.Trim()
            : FilterBuilder.BuildWhere(_driver, Columns, Filters.Select(f => f.ToCondition()));
        ActiveOrder = FilterBuilder.BuildOrderBy(_driver, Sorts.Select(s => s.ToSortItem()));
        OnPropertyChanged(nameof(ActiveConditionText));
        OnPropertyChanged(nameof(HasSorts));
        Offset = 0;
        UpdateHeaderInfo();
        await ReloadAsync();
    }

    /// <summary>
    /// 筛选和排序是工具栏上两个独立按钮，各自开一条编辑栏，
    /// 但底下的「清除 / 应用」是同一排（之前两栏各带一套按钮，用户反馈是重复的）。
    /// 所以这里两个开关各管自己那一段，面板本身只要有一个开着就显示。
    /// </summary>
    public bool ShowFilterSort
    {
        get => ShowFilter || ShowSort;
        set { ShowFilter = value; ShowSort = value; }
    }

    /// <summary>筛选段里显示的是条件行还是手写 SQL。</summary>
    public bool ShowFilterRows => ShowFilter && !FilterSqlMode;
    public bool ShowFilterSql => ShowFilter && FilterSqlMode;
    public bool ShowSortHeader => ShowSort && ShowFilter;

    partial void OnShowFilterChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowFilterSort));
        OnPropertyChanged(nameof(ShowFilterRows));
        OnPropertyChanged(nameof(ShowFilterSql));
        OnPropertyChanged(nameof(ShowSortHeader));
        if (value && Filters.Count == 0) AddFilter();
    }

    partial void OnShowSortChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowFilterSort));
        OnPropertyChanged(nameof(ShowSortHeader));
        if (value && Sorts.Count == 0) AddSort();
    }

    public bool HasSorts => Sorts.Count > 0;

    /// <summary>面板底部显示的当前生效条件，筛选和排序合在一起。</summary>
    public string ActiveConditionText =>
        (ActiveWhere.Length > 0 ? $"WHERE {ActiveWhere}" : "") +
        (ActiveWhere.Length > 0 && ActiveOrder.Length > 0 ? "   " : "") +
        (ActiveOrder.Length > 0 ? $"ORDER BY {ActiveOrder}" : "");

    /// <summary>清除：筛选条件和排序一起清掉，回到全表。</summary>
    [RelayCommand]
    private async Task ClearFilterSortAsync()
    {
        Filters.Clear();
        Sorts.Clear();
        WhereClause = "";
        OnPropertyChanged(nameof(HasSorts));
        if (ActiveWhere.Length > 0 || ActiveOrder.Length > 0) await ApplyFilterAsync();
    }

    /// <summary>从可视化条件切到 SQL 模式时，把已有条件翻成 SQL 带过去，接着改。</summary>
    partial void OnFilterSqlModeChanged(bool value)
    {
        if (value && string.IsNullOrWhiteSpace(WhereClause))
            WhereClause = FilterBuilder.BuildWhere(_driver, Columns, Filters.Select(f => f.ToCondition()));
        OnPropertyChanged(nameof(ShowFilterRows));
        OnPropertyChanged(nameof(ShowFilterSql));
    }

    [RelayCommand]
    public void AddFilter()
    {
        var row = new FilterRow { ColumnNames = ColumnNames, Column = ColumnNames.FirstOrDefault() ?? "", IsFirst = Filters.Count == 0 };
        Filters.Add(row);
    }

    [RelayCommand]
    private void RemoveFilter(FilterRow row)
    {
        Filters.Remove(row);
        if (Filters.Count > 0) Filters[0].IsFirst = true;
    }

    [RelayCommand]
    public void AddSort()
    {
        Sorts.Add(new SortRow { ColumnNames = ColumnNames, Column = ColumnNames.FirstOrDefault(n => Sorts.All(s => s.Column != n)) ?? "" });
        OnPropertyChanged(nameof(HasSorts));
    }

    [RelayCommand]
    private void RemoveSort(SortRow row)
    {
        Sorts.Remove(row);
        OnPropertyChanged(nameof(HasSorts));
    }

    /// <summary>
    /// 点列头：没按它排 → 升序 → 降序 → 取消。只保留这一列的排序，在数据库端重查，不是只排当前页。
    /// </summary>
    public Task ToggleSortByColumnAsync(string column)
    {
        var current = Sorts.Count == 1 && Sorts[0].Column == column ? Sorts[0].Direction : null;
        return SortByColumnAsync(column, current switch { null => false, "升序" => true, _ => null });
    }

    /// <summary>只按这一列排序：descending 为 null 表示取消排序。</summary>
    public async Task SortByColumnAsync(string column, bool? descending)
    {
        Sorts.Clear();
        OnPropertyChanged(nameof(HasSorts));
        if (descending is not null)
            Sorts.Add(new SortRow { ColumnNames = ColumnNames, Column = column, Direction = descending.Value ? "降序" : "升序" });
        await ApplyFilterAsync();
    }

    /// <summary>某列当前的排序方向（列头箭头用）：null 表示没按它排。</summary>
    public bool? SortDirectionOf(string column) =>
        string.IsNullOrEmpty(ActiveOrder) ? null
        : Sorts.FirstOrDefault(s => s.Column == column) is { } s ? s.Direction == "降序" : null;

    /// <summary>单元格右键「筛选 → 等于此值」等快捷筛选：追加一条条件并立即应用。</summary>
    public async Task QuickFilterAsync(int column, FilterOperator op)
    {
        if (column < 0 || column >= Columns.Count || SelectedIndex < 0 || SelectedIndex >= Rows.Count) return;
        var row = Rows[SelectedIndex];
        FilterSqlMode = false;
        // 面板上只有一条还没填值的默认条件时直接复用
        if (Filters.Count == 1 && Filters[0].Value == "" && Filters[0].Operator == FilterOperator.Equal && ActiveWhere == "")
            Filters.Clear();
        Filters.Add(new FilterRow
        {
            ColumnNames = ColumnNames, IsFirst = Filters.Count == 0, Column = Columns[column].Name,
            Operator = row.IsNull(column) ? (op == FilterOperator.NotEqual ? FilterOperator.IsNotNull : FilterOperator.IsNull) : op,
            Value = row[column]
        });
        ShowFilter = true;
        await ApplyFilterAsync();
    }

    /// <summary>列头右键「筛选」：打开筛选面板并添加一条以该列为字段的条件，等用户填值。</summary>
    public FilterRow AddFilterForColumn(string column)
    {
        FilterSqlMode = false;
        if (Filters.Count == 1 && Filters[0].Value == "" && ActiveWhere == "") Filters.Clear();
        var row = new FilterRow { ColumnNames = ColumnNames, Column = column, IsFirst = Filters.Count == 0 };
        Filters.Add(row);
        ShowFilter = true;
        return row;
    }

    /// <summary>导出时带上当前生效的条件和排序。</summary>
    public (ConnectionProfile Profile, string Database, string? Schema, string Table, string Where, string Order) ExportSource =>
        (_profile, _database, _schema, _table, ActiveWhere, string.IsNullOrWhiteSpace(ActiveOrder) ? DefaultOrder() ?? "" : ActiveOrder);

    // ================= 编辑 =================

    /// <summary>「+」：在末尾追加一条新记录，返回它供视图滚动过去并开始编辑。</summary>
    public GridRow? AddRecord()
    {
        if (!IsEditable || Columns.Count == 0) return null;
        var row = new GridRow(new object?[Columns.Count], RowState.New);
        AddRow(row);
        SelectedIndex = Rows.Count - 1;
        OnPropertyChanged(nameof(RecordText));
        RefreshHasChanges();
        return row;
    }

    /// <summary>「−」：新增还没提交的行直接移除，已有记录标记为待删除，应用时才真正删。</summary>
    public void DeleteRecords(IEnumerable<GridRow> rows)
    {
        if (!IsEditable) return;
        foreach (var row in rows.ToList())
        {
            if (row.State == RowState.New) RemoveRow(row);
            else row.MarkDeleted();
        }
        OnPropertyChanged(nameof(RecordText));
        RefreshHasChanges();
    }

    public void SetCell(GridRow row, int column, string? value)
    {
        if (!IsEditable || column < 0 || column >= Columns.Count || Columns[column].ClrType == typeof(byte[])) return;
        row.SetValue(column, value);
    }

    private bool CanApply() => HasChanges && !IsBusy;

    /// <summary>「✓」：把全部修改放进一个事务提交，成功后重新载入当前页（拿到自增值、默认值等）。</summary>
    [RelayCommand(CanExecute = nameof(CanApply))]
    public async Task ApplyChangesAsync()
    {
        if (_definition is null || _conn is null) return;

        var changes = new List<RowChange>();
        foreach (var row in Rows)
        {
            switch (row.State)
            {
                case RowState.New when row.Edits.Count > 0:
                    changes.Add(new RowChange(RowChangeKind.Insert, null, row.Edits));
                    break;
                case RowState.Modified:
                    changes.Add(new RowChange(RowChangeKind.Update, row.Cells, row.Edits));
                    break;
                case RowState.Deleted:
                    changes.Add(new RowChange(RowChangeKind.Delete, row.Cells, row.Edits));
                    break;
            }
        }

        if (changes.Count == 0)
        {
            // 只加了空行、什么都没填：等同放弃
            await DiscardChangesAsync();
            return;
        }

        IsBusy = true;
        try
        {
            var (ins, upd, del) = await RowChangeWriter.ApplyAsync(_driver, _conn, _schema, _table, Columns, _definition, changes,
                outer: _tx, log: (sql, elapsed, error) => HistoryLog.Add(_profile, _database, sql, elapsed, error));
            HasChanges = false;
            await ReloadAsync();
            StatusText = InTransaction
                ? $"已应用到事务（未提交）：插入 {ins} 条，更新 {upd} 条，删除 {del} 条"
                : $"已保存：插入 {ins} 条，更新 {upd} 条，删除 {del} 条";
        }
        catch (Exception ex)
        {
            ReportError($"保存失败：{ex.GetBaseException().Message}", ex);
            if (Alert is not null) await Alert("保存失败", ex.GetBaseException().Message);
            await DropBrokenConnectionAsync();
        }
        finally { IsBusy = false; }
    }

    /// <summary>「✗」：放弃全部未保存的修改，恢复成载入时的样子。</summary>
    [RelayCommand(CanExecute = nameof(HasChanges))]
    public async Task DiscardChangesAsync()
    {
        DiscardEdits();
        await ReloadAsync();
    }

    private void DiscardEdits() => HasChanges = false;

    /// <summary>翻页/刷新/关页签前调用：有未保存修改时问一下，用户取消则中止操作。</summary>
    public async Task<bool> ConfirmDiscardAsync()
    {
        if (!HasChanges) return true;
        if (Confirm is null || await Confirm("未保存的修改", $"「{_table}」有未保存的修改，要放弃这些修改吗？"))
        {
            DiscardEdits();
            return true;
        }
        return false;
    }

    // ================= 行集合维护 =================

    private void AddRow(GridRow row)
    {
        row.PropertyChanged += OnRowChanged;
        Rows.Add(row);
    }

    private void RemoveRow(GridRow row)
    {
        row.PropertyChanged -= OnRowChanged;
        Rows.Remove(row);
    }

    private void ClearRows()
    {
        foreach (var r in Rows) r.PropertyChanged -= OnRowChanged;
        Rows.Clear();
    }

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(GridRow.State)) RefreshHasChanges();
        if (sender is not GridRow row || _loadingCell) return;
        var index = _currentRow >= 0 && _currentRow < Rows.Count ? Rows[_currentRow] : null;
        if (row == index) LoadEditor();
        if (IsFormView && SelectedIndex >= 0 && SelectedIndex < Rows.Count && Rows[SelectedIndex] == row)
            foreach (var f in FormFields) f.Refresh();
    }

    private void RefreshHasChanges() => HasChanges = Rows.Any(r => r.State != RowState.Unchanged);

    /// <summary>
    /// 取本页的独占连接。连接被服务器超时断开、网络抖动后状态会变成 Broken / Closed，
    /// 这里直接丢掉重开，不让用户看到「Connection must be Open」。事务期间不重连（重连等于事务丢了，要让用户知道）。
    /// </summary>
    private async Task<DbConnection> EnsureConnectionAsync(CancellationToken ct = default)
    {
        if (_conn is not null && _conn.State != System.Data.ConnectionState.Open && _tx is null)
        {
            try { await _conn.DisposeAsync(); } catch { /* 已经坏掉的连接，释放失败也无所谓 */ }
            _conn = null;
        }
        return _conn ??= await ConnectionManager.OpenDedicatedAsync(_profile, _database, ct);
    }

    /// <summary>是不是「连接掉了」这类错误：这类错误重连后重试一次通常就好了。</summary>
    public static bool IsConnectionError(string? message) =>
        message is not null && new[]
        {
            "Connection must be Open", "current state is Broken", "Failed to read the result set", "Fatal error encountered",
            "server has gone away", "Broken pipe", "reset by peer", "connection is closed", "Connection is closed",
            "Unable to read data from the transport connection", "connection was forcibly closed"
        }.Any(k => message.Contains(k, StringComparison.OrdinalIgnoreCase));

    private async Task DropBrokenConnectionAsync()
    {
        if (_conn is not null && _conn.State != System.Data.ConnectionState.Open)
        {
            if (_tx is not null) { ReportError("连接已断开，未提交的事务已丢失"); _tx = null; InTransaction = false; }
            await _conn.DisposeAsync();
            _conn = null;
        }
    }

    [RelayCommand]
    private void ToggleFilterSort() => ShowFilterSort = !ShowFilterSort;   // Ctrl+F 那类快捷键：两段一起开关

    public override async ValueTask DisposeAsync()
    {
        // 关页签时主动放掉数据：页签对象可能还被复用的视图引用一会儿，不清掉的话这一页的数据也跟着留在内存里
        ClearRows();
        FormFields.Clear();
        Columns = Array.Empty<ResultColumn>();
        HeaderInfo = null;
        if (_tx is not null)
        {
            try { await _tx.RollbackAsync(); } catch { /* 连接已断 */ }
            _tx = null;
        }
        if (_conn is not null) await _conn.DisposeAsync();
        _conn = null;
    }

    // ================= 事务 =================

    private DbTransaction? _tx;

    /// <summary>手动事务：开始后「应用」只写进事务，点「提交」才真正生效，「回滚」撤销事务里的全部修改。</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(BeginTransactionCommand), nameof(CommitTransactionCommand), nameof(RollbackTransactionCommand))]
    private bool _inTransaction;

    private bool CanBeginTransaction() => !InTransaction && !_isView;

    [RelayCommand(CanExecute = nameof(CanBeginTransaction))]
    public async Task BeginTransactionAsync()
    {
        if (InTransaction) return;
        await _gate.WaitAsync();
        try
        {
            await EnsureConnectionAsync();
            await EnsureDefinitionAsync();
            _tx = await _conn!.BeginTransactionAsync();
            InTransaction = true;
            StatusText = "事务已开始：应用的修改在提交前不会生效";
            HistoryLog.Add(_profile, _database, "BEGIN", TimeSpan.Zero);
        }
        catch (Exception ex)
        {
            ReportError($"开始事务失败：{ex.GetBaseException().Message}", ex);
        }
        finally { _gate.Release(); }
    }

    /// <summary>提交：还有没应用的修改时先应用进事务，再提交。</summary>
    [RelayCommand(CanExecute = nameof(InTransaction))]
    public async Task CommitTransactionAsync()
    {
        if (_tx is null) return;
        if (HasChanges)
        {
            await ApplyChangesAsync();
            if (HasChanges) return;       // 应用失败，事务保持打开，让用户决定
        }
        try
        {
            await _tx.CommitAsync();
            HistoryLog.Add(_profile, _database, "COMMIT", TimeSpan.Zero);
            StatusText = "事务已提交";
        }
        catch (Exception ex)
        {
            ReportError($"提交失败：{ex.GetBaseException().Message}", ex);
        }
        finally
        {
            await EndTransactionAsync();
        }
        await ReloadAsync();
    }

    [RelayCommand(CanExecute = nameof(InTransaction))]
    public async Task RollbackTransactionAsync()
    {
        if (_tx is null) return;
        try
        {
            await _tx.RollbackAsync();
            HistoryLog.Add(_profile, _database, "ROLLBACK", TimeSpan.Zero);
            StatusText = "事务已回滚";
        }
        catch (Exception ex)
        {
            ReportError($"回滚失败：{ex.GetBaseException().Message}", ex);
        }
        finally
        {
            await EndTransactionAsync();
        }
        DiscardEdits();
        await ReloadAsync();
    }

    private async Task EndTransactionAsync()
    {
        if (_tx is not null) await _tx.DisposeAsync();
        _tx = null;
        _executor.Transaction = null;
        InTransaction = false;
    }

    // ================= 查找 / 替换（Ctrl+F，只在当前页已载入的记录里找） =================

    [ObservableProperty] private bool _showFind;
    [ObservableProperty] private bool _showReplace;
    [ObservableProperty] private string _findText = "";
    [ObservableProperty] private string _replaceText = "";
    [ObservableProperty] private bool _findMatchCase;
    /// <summary>「全部高亮」：匹配到的单元格底色标黄（Highlight All）。</summary>
    [ObservableProperty] private bool _highlightAll = true;
    /// <summary>底部齿轮点开后就地编辑「限制记录」。</summary>
    [ObservableProperty] private bool _showLimitEditor;
    [ObservableProperty] private string _findStatus = "";

    private StringComparison FindComparison => FindMatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    public bool CellMatches(GridRow row, int col) =>
        FindText.Length > 0 && row.State != RowState.Deleted && !row.IsNull(col)
        && Columns[col].ClrType != typeof(byte[])
        && row[col].Contains(FindText, FindComparison);

    /// <summary>从 (row, col) 之后（不含它本身）找下一个包含查找文本的单元格，到头后从另一端绕回。</summary>
    public (int Row, int Col)? FindNext(int row, int col, bool backward, IReadOnlyList<int>? searchColumns = null)
    {
        if (FindText.Length == 0 || Rows.Count == 0 || Columns.Count == 0) { FindStatus = ""; return null; }
        var cols = (searchColumns ?? Enumerable.Range(0, Columns.Count)).ToList();
        if (cols.Count == 0) return null;
        var total = Rows.Count * cols.Count;
        var pos = Math.Max(0, row) * cols.Count + Math.Max(0, cols.IndexOf(col));
        if (row < 0) pos = backward ? 0 : -1;
        for (var step = 1; step <= total; step++)
        {
            var p = ((pos + (backward ? -step : step)) % total + total) % total;
            var (r, c) = (p / cols.Count, cols[p % cols.Count]);
            if (CellMatches(Rows[r], c))
            {
                FindStatus = "";
                return (r, c);
            }
        }
        FindStatus = $"找不到「{FindText}」";
        return null;
    }

    private string ReplaceIn(string text) => text.Replace(FindText, ReplaceText, FindComparison);

    /// <summary>替换这一格里的匹配文本（作为待应用的修改），返回是否替换了。</summary>
    public bool ReplaceAt(int row, int col)
    {
        if (!IsEditable || row < 0 || row >= Rows.Count || col < 0 || col >= Columns.Count || !CellMatches(Rows[row], col)) return false;
        SetCell(Rows[row], col, ReplaceIn(Rows[row][col]));
        return true;
    }

    /// <summary>全部替换：当前页里所有匹配的单元格，返回替换的格数。</summary>
    public int ReplaceAll(IReadOnlyList<int>? searchColumns = null)
    {
        if (!IsEditable || FindText.Length == 0) return 0;
        var cols = searchColumns ?? Enumerable.Range(0, Columns.Count).ToList();
        var n = 0;
        foreach (var row in Rows)
            foreach (var c in cols)
                if (CellMatches(row, c))
                {
                    SetCell(row, c, ReplaceIn(row[c]));
                    n++;
                }
        FindStatus = n == 0 ? $"找不到「{FindText}」" : $"已替换 {n} 处（未应用）";
        return n;
    }

    // ================= 当前单元格：文本编辑面板 / 表单视图 =================

    private int _currentRow = -1, _currentCol = -1;
    private bool _loadingCell;

    /// <summary>工具栏「文本」：右侧的大文本编辑面板，编辑长文本 / JSON。</summary>
    [ObservableProperty] private bool _showTextEditor;
    [ObservableProperty] private string _editorText = "";
    [ObservableProperty] private string _editorTitle = "";
    [ObservableProperty] private bool _editorReadOnly = true;
    [ObservableProperty] private bool _editorIsNull;

    /// <summary>视图告知当前单元格（行序号、列序号），文本面板和表单视图跟着它走。</summary>
    public void SetCurrentCell(int row, int col)
    {
        if (row == _currentRow && col == _currentCol) return;
        _currentRow = row;
        _currentCol = col;
        LoadEditor();
    }

    private void LoadEditor()
    {
        _loadingCell = true;
        try
        {
            var ok = _currentRow >= 0 && _currentRow < Rows.Count && _currentCol >= 0 && _currentCol < Columns.Count;
            if (!ok)
            {
                EditorTitle = "";
                EditorText = "";
                EditorIsNull = false;
                EditorReadOnly = true;
                return;
            }
            var row = Rows[_currentRow];
            var column = Columns[_currentCol];
            EditorTitle = column.Name;
            EditorIsNull = row.IsNull(_currentCol);
            EditorText = EditorIsNull ? "" : RawText(row, _currentCol);
            EditorReadOnly = !IsEditable || column.ClrType == typeof(byte[]) || row.State == RowState.Deleted;
        }
        finally { _loadingCell = false; }
    }

    /// <summary>编辑面板里显示完整值（网格里二进制只显示前 16 字节）。</summary>
    private static string RawText(GridRow row, int col) =>
        !row.IsEdited(col) && col < row.Cells.Length && row.Cells[col] is byte[] bytes ? "0x" + Convert.ToHexString(bytes) : row[col];

    partial void OnEditorTextChanged(string value)
    {
        if (_loadingCell || EditorReadOnly || _currentRow < 0 || _currentRow >= Rows.Count) return;
        var row = Rows[_currentRow];
        if (!EditorIsNull && value == row[_currentCol]) return;
        SetCell(row, _currentCol, value);
        _loadingCell = true;
        EditorIsNull = false;
        _loadingCell = false;
    }

    [RelayCommand]
    private void SetEditorNull()
    {
        if (EditorReadOnly || _currentRow < 0 || _currentRow >= Rows.Count) return;
        SetCell(Rows[_currentRow], _currentCol, null);
        LoadEditor();
    }

    /// <summary>格式化 / 压缩 JSON：不是合法 JSON 时给出提示，不改内容。</summary>
    [RelayCommand]
    private void FormatJson(string? mode)
    {
        try
        {
            using var doc = JsonDocument.Parse(EditorText);
            var options = new JsonSerializerOptions
            {
                WriteIndented = mode != "compact",
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            };
            EditorText = JsonSerializer.Serialize(doc.RootElement, options);
            StatusText = mode == "compact" ? "已压缩 JSON" : "已格式化 JSON";
        }
        catch (JsonException ex)
        {
            StatusText = $"不是合法的 JSON：{ex.Message}";
        }
    }

    /// <summary>底部「表单视图」：一次看一条记录，字段竖排。</summary>
    [ObservableProperty] private bool _isFormView;
    public ObservableCollection<FormField> FormFields { get; } = new();

    partial void OnIsFormViewChanged(bool value) => RebuildForm();

    partial void OnSelectedIndexChanged(int value)
    {
        if (IsFormView) RebuildForm();
        if (value >= 0 && value != _currentRow) SetCurrentCell(value, Math.Max(0, _currentCol));
    }

    private void RebuildForm()
    {
        FormFields.Clear();
        if (!IsFormView || SelectedIndex < 0 || SelectedIndex >= Rows.Count) return;
        var row = Rows[SelectedIndex];
        for (var i = 0; i < Columns.Count; i++)
        {
            var def = _definition?.Columns.FirstOrDefault(d => string.Equals(d.Name, Columns[i].Name, StringComparison.OrdinalIgnoreCase));
            FormFields.Add(new FormField(this, row, i, Columns[i].Name, def?.DataType ?? Columns[i].DbTypeName.ToLowerInvariant(),
                def?.IsPrimaryKey ?? false, !IsEditable || Columns[i].ClrType == typeof(byte[])));
        }
    }

    [RelayCommand]
    private void PrevRecord()
    {
        if (SelectedIndex > 0) SelectedIndex--;
    }

    [RelayCommand]
    private void NextRecord()
    {
        if (SelectedIndex < Rows.Count - 1) SelectedIndex++;
    }
}
