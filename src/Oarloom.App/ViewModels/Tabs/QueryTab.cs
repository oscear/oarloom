using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oarloom.App.Services;
using Oarloom.Core.Abstractions;
using Oarloom.Core.Drivers;
using Oarloom.Core.Query;

namespace Oarloom.App.ViewModels.Tabs;

/// <summary>结果区的一个子页。结果区是「信息」页 + 每条查询语句一个「结果 N」页。</summary>
public abstract partial class OutputPane : ObservableObject
{
    [ObservableProperty] private string _title = "";
}

public sealed partial class MessagePane : OutputPane
{
    [ObservableProperty] private string _text = "";
    public MessagePane() => Title = "信息";
}

public enum CompletionItemKind { Column, Alias, Table, View, Schema, Keyword }

/// <summary>补全候选：Text 是插入的文本（必要时带引号），Display 是列表里显示的名字。</summary>
public sealed record CompletionItem(string Text, string Display, string Detail, CompletionItemKind Kind);

public sealed record CompletionResult(int Start, string Prefix, IReadOnlyList<CompletionItem> Items);

public sealed partial class ResultPane : OutputPane
{
    /// <summary>产生这个结果的语句，导出结果时重新执行它。</summary>
    public string Sql { get; init; } = "";
    public IReadOnlyList<ResultColumn> Columns { get; init; } = Array.Empty<ResultColumn>();
    public ObservableCollection<GridRow> Rows { get; } = new();
    [ObservableProperty] private bool _hasMore;
    [ObservableProperty] private string _summary = "";
}

/// <summary>
/// SQL 查询标签页：上半编辑器、下半结果区，即「查询编辑器」。
/// 顶部可以切换在哪个库上执行；每个查询页有自己的独占连接。
/// </summary>
public partial class QueryTab : TabBase
{
    private readonly ConnectionProfile _profile;
    private readonly IDbDriver _driver;
    private readonly Func<Task<IReadOnlyList<string>>> _listDatabases;
    private readonly QueryExecutor _executor = new();
    private DbConnection? _conn;
    private string? _connDb;
    private CancellationTokenSource? _cts;

    public QueryTab(string title, ConnectionProfile profile, string? database,
        Func<Task<IReadOnlyList<string>>> listDatabases, ConnectionManager? metadata = null)
    {
        Title = title;
        _baseTitle = title;
        _profile = profile;
        _driver = DriverRegistry.Get(profile.Engine);
        _listDatabases = listDatabases;
        _executor.Dialect = SqlDialect.For(profile.Engine);
        _executor.StatementExecuted = (sql, elapsed, error) => HistoryLog.Add(_profile, SelectedDatabase, sql, elapsed, error);
        if (metadata is not null) Completion = new CompletionSource(metadata, profile);
        StatusText = "就绪";
        if (database is not null)
        {
            Databases.Add(database);
            _selectedDatabase = database;
        }
        Outputs.Add(Messages);
        SelectedOutput = Messages;
    }

    public override string Key => $"query|{GetHashCode()}";
    public override string IconKey => "IcoQuery";
    public override string IconBrushKey => "IconQueryBrush";

    public Guid ProfileId => _profile.Id;
    public string ConnectionName => _profile.Name;

    /// <summary>达梦的「库」只有一个，真正切换的是模式，下拉框标签跟着变。</summary>
    public string DatabaseLabel => _driver.SessionPerDatabase || _profile.Engine == DbEngine.Sqlite ? "数据库" : "模式";

    public ObservableCollection<string> Databases { get; } = new();
    [ObservableProperty] private string? _selectedDatabase;

    partial void OnSelectedDatabaseChanged(string? value)
    {
        if (FilePath is not null) UpdateTitle();
    }

    /// <summary>补全时默认在哪个库 / 模式下找表：MySQL、SQLite 是当前库；PG 系是当前库的 public；达梦是当前模式。</summary>
    public (string? Database, string? Schema) CompletionScope => _profile.Engine switch
    {
        DbEngine.PostgreSql or DbEngine.Kingbase => (SelectedDatabase, "public"),
        DbEngine.Dameng => (_profile.Database, SelectedDatabase),
        DbEngine.Sqlite => ("main", null),
        _ => (SelectedDatabase, null)
    };

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunCommand), nameof(ExplainCommand))]
    private string _sql = "";

    public IDbDriver Driver => _driver;
    public ConnectionProfile Profile => _profile;
    public SqlDialect Dialect => _executor.Dialect;

    /// <summary>补全元数据；没有注入连接管理（无头测试直接 new 的页）时为 null。</summary>
    public CompletionSource? Completion { get; }

    // ================= 文件（Ctrl+S / Ctrl+O） =================

    private readonly string _baseTitle;
    private string _savedSql = "";

    /// <summary>当前查询对应的 .sql 文件；新建的查询为 null。</summary>
    [ObservableProperty] private string? _filePath;
    /// <summary>打开 / 保存文件用的编码，默认 UTF-8；打开 GBK 文件后保存仍写回 GBK。</summary>
    [ObservableProperty] private string _fileEncoding = "UTF-8";

    public bool IsDirty => Sql != _savedSql;

    partial void OnSqlChanged(string value) => UpdateTitle();

    private void UpdateTitle()
    {
        var name = FilePath is null ? _baseTitle : $"{Path.GetFileName(FilePath)} @{SelectedDatabase ?? _profile.Name} ({_profile.Name})";
        Title = IsDirty && (FilePath is not null || Sql.Length > 0) ? name + " *" : name;
        OnPropertyChanged(nameof(IsDirty));
    }

    /// <summary>由视图注入：选择保存路径（建议文件名）、选择要打开的文件。</summary>
    public Func<string, Task<string?>>? PickSavePath { get; set; }
    /// <summary>保存到树上「查询」分组里：输入名称，返回存放路径（Ctrl+S 就是存到这里）。</summary>
    public Func<string, Task<string?>>? PickStorePath { get; set; }
    /// <summary>保存成功后回调（刷新树上的「查询」分组）。</summary>
    public Func<string, Task>? Saved { get; set; }
    public Func<Task<string?>>? PickOpenPath { get; set; }
    public Func<string, string, Task<bool>>? Confirm { get; set; }

    public async Task<bool> SaveAsync(bool saveAs = false)
    {
        var path = FilePath;
        if (path is null && !saveAs && PickStorePath is not null)
        {
            // 新查询按 Ctrl+S：起个名字存到树上的「查询」里
            path = await PickStorePath(SafeName(_baseTitle));
            if (string.IsNullOrEmpty(path)) return false;
        }
        else if (path is null || saveAs)
        {
            if (PickSavePath is null) return false;
            path = await PickSavePath(FilePath is null ? SafeName(_baseTitle) + ".sql" : Path.GetFileName(FilePath));
            if (string.IsNullOrEmpty(path)) return false;
        }
        if (!SaveTo(path)) return false;
        if (Saved is not null) await Saved(path);
        return true;
    }

    public bool SaveTo(string path)
    {
        try
        {
            var encoding = Oarloom.Core.Import.TextEncodings.Get(FileEncoding);
            File.WriteAllText(path, Sql, encoding);
            FilePath = path;
            _savedSql = Sql;
            UpdateTitle();
            StatusText = $"已保存到 {path}";
            return true;
        }
        catch (Exception ex)
        {
            StatusText = $"保存失败：{ex.Message}";
            AppLog.Error("保存查询", ex);
            return false;
        }
    }

    public async Task OpenAsync()
    {
        if (PickOpenPath is null) return;
        if (IsDirty && Sql.Length > 0 && Confirm is not null && !await Confirm("打开文件", "当前查询有未保存的修改，打开文件会替换编辑器内容，继续吗？"))
            return;
        var path = await PickOpenPath();
        if (!string.IsNullOrEmpty(path)) OpenFrom(path);
    }

    public void OpenFrom(string path, string encodingName = Oarloom.Core.Import.TextEncodings.Auto)
    {
        try
        {
            using var reader = Oarloom.Core.Import.TextEncodings.OpenReader(path, encodingName);
            var text = reader.ReadToEnd();
            FileEncoding = Oarloom.Core.Import.TextEncodings.DisplayName(reader.CurrentEncoding);
            FilePath = path;
            _savedSql = text;
            Sql = text;
            UpdateTitle();
            StatusText = $"已打开 {path}（{FileEncoding}）";
        }
        catch (Exception ex)
        {
            StatusText = $"打开失败：{ex.Message}";
            AppLog.Error("打开查询文件", ex);
        }
    }

    /// <summary>关页签前：有未保存的修改时询问保存。返回 false 表示取消关闭。</summary>
    public async Task<bool> ConfirmCloseAsync()
    {
        if (!IsDirty || Sql.Trim().Length == 0 && FilePath is null || Confirm is null) return true;
        if (!await Confirm("保存查询", $"「{Title.TrimEnd('*', ' ')}」有未保存的修改，要保存吗？（选「否」直接关闭，不保存）"))
            return true;
        return await SaveAsync();
    }

    private static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
    }

    // ================= 编辑器辅助 =================

    /// <summary>光标所在的那条语句（Ctrl+Shift+R 运行当前语句）。光标在两条语句之间时取前一条。</summary>
    public SqlStatement? StatementAt(int caret)
    {
        SqlStatement? best = null;
        foreach (var st in SqlScriptReader.Split(Sql, Dialect))
        {
            if (st.Start > caret) { best ??= st; break; }
            best = st;
            if (caret <= st.End + 1) break;
        }
        return best;
    }

    public Task RunStatementAtAsync(int caret) =>
        StatementAt(caret) is { } st ? ExecuteAsync(st.Text) : Task.CompletedTask;

    /// <summary>
    /// 光标处的补全候选。manual 为 Ctrl+Space 手动触发（前缀为空也给）；自动触发时语句开头之外没有前缀不弹。
    /// 返回 null 表示不弹。候选已按「字段 → 表 → 关键字」排好序。
    /// </summary>
    public async Task<CompletionResult?> GetCompletionsAsync(string text, int caret, bool manual)
    {
        var ctx = SqlCompletionAnalyzer.Analyze(text, caret, Dialect);
        if (ctx.Kind == CompletionKind.None) return null;
        if (!manual && ctx.Prefix.Length == 0 && ctx.Kind is not (CompletionKind.Qualified)) return null;

        var items = new List<CompletionItem>();
        var (db, schema) = CompletionScope;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        async Task<T?> Try<T>(Func<Task<T>> load) where T : class
        {
            try { return await load().WaitAsync(timeout.Token); }
            catch { return null; }
        }

        async Task AddColumns(string? tableSchema, string table, string? owner)
        {
            if (Completion is null) return;
            var cols = await Try(() => Completion.ColumnsAsync(db, tableSchema ?? schema, table));
            if (cols is null) return;
            foreach (var c in cols)
                items.Add(new CompletionItem(InsertName(c.Name), c.Name, owner is null ? c.DataType : $"{owner}.{c.Name}  {c.DataType}", CompletionItemKind.Column));
        }

        async Task AddTables(string? database, string? tableSchema)
        {
            if (Completion is null) return;
            var tables = await Try(() => Completion.TablesAsync(database, tableSchema));
            if (tables is null) return;
            foreach (var t in tables)
            {
                var isView = t.Kind.Contains("VIEW", StringComparison.OrdinalIgnoreCase);
                items.Add(new CompletionItem(InsertName(t.Name), t.Name, isView ? "视图" : string.IsNullOrEmpty(t.Comment) ? "表" : $"表  {t.Comment}",
                    isView ? CompletionItemKind.View : CompletionItemKind.Table));
            }
        }

        TableReference? Resolve(string name) =>
            ctx.Tables.FirstOrDefault(t => string.Equals(t.Alias, name, StringComparison.OrdinalIgnoreCase))
            ?? ctx.Tables.FirstOrDefault(t => t.Alias is null && string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));

        switch (ctx.Kind)
        {
            case CompletionKind.Keywords:
                AddKeywords(items);
                break;

            case CompletionKind.Tables:
                await AddTables(db, schema);
                if (Completion is not null && await Try(() => Completion.ContainersAsync(db)) is { } containers)
                    foreach (var c in containers)
                        items.Add(new CompletionItem(InsertName(c), c, _profile.Engine == DbEngine.MySql ? "数据库" : "模式", CompletionItemKind.Schema));
                break;

            case CompletionKind.Qualified:
            {
                var q = ctx.Qualifier!;
                if (Resolve(q) is { } reference)
                {
                    await AddColumns(reference.Schema, reference.Name, null);
                    break;
                }
                // 不是语句里的别名：先当表名，再当库 / 模式名
                var tables = Completion is null ? null : await Try(() => Completion.TablesAsync(db, schema));
                if (tables?.FirstOrDefault(t => string.Equals(t.Name, q, StringComparison.OrdinalIgnoreCase)) is { } table)
                {
                    await AddColumns(null, table.Name, null);
                    break;
                }
                if (Completion is not null && await Try(() => Completion.ContainersAsync(db)) is { } names
                    && names.FirstOrDefault(c => string.Equals(c, q, StringComparison.OrdinalIgnoreCase)) is { } container)
                {
                    if (_profile.Engine == DbEngine.MySql) await AddTables(container, null);
                    else await AddTables(db, container);
                }
                break;
            }

            case CompletionKind.InsertColumns:
                await AddColumns(ctx.Tables.FirstOrDefault(t => string.Equals(t.Name, ctx.Qualifier, StringComparison.OrdinalIgnoreCase))?.Schema, ctx.Qualifier!, null);
                break;

            default:
                var multi = ctx.Tables.Count > 1;
                foreach (var t in ctx.Tables.DistinctBy(t => (t.Schema, t.Name, t.Alias)))
                    await AddColumns(t.Schema, t.Name, multi ? t.Alias ?? t.Name : null);
                foreach (var t in ctx.Tables.Where(t => t.Alias is not null))
                    items.Add(new CompletionItem(InsertName(t.Alias!), t.Alias!, $"{t.Name} 的别名", CompletionItemKind.Alias));
                await AddTables(db, schema);
                AddKeywords(items);
                break;
        }

        var prefix = ctx.Prefix;
        var result = items
            .Where(i => prefix.Length == 0 || i.Display.Contains(prefix, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(i => (i.Display, i.Kind))
            .OrderBy(i => i.Kind)
            .ThenBy(i => i.Display.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(i => i.Display, StringComparer.OrdinalIgnoreCase)
            .Take(500)
            .ToList();
        return result.Count == 0 ? null : new CompletionResult(ctx.PrefixStart, prefix, result);
    }

    private static void AddKeywords(List<CompletionItem> items)
    {
        foreach (var k in SqlKeywords.Common)
            items.Add(new CompletionItem(k, k, "关键字", CompletionItemKind.Keyword));
    }

    /// <summary>名字需要引号时（含特殊字符、PG 里有大写、达梦里有小写）插入带引号的写法。</summary>
    private string InsertName(string name)
    {
        var plain = System.Text.RegularExpressions.Regex.IsMatch(name, "^[A-Za-z_][A-Za-z0-9_]*$");
        var caseSensitive = _profile.Engine switch
        {
            DbEngine.PostgreSql or DbEngine.Kingbase => name.Any(char.IsUpper),
            DbEngine.Dameng => name.Any(char.IsLower),
            _ => false
        };
        return plain && !caseSensitive ? name : _driver.QuoteIdentifier(name);
    }

    /// <summary>美化 SQL：返回美化后的文本（选中部分或全文由视图决定）。</summary>
    public string Beautify(string text) => new SqlFormatter(Dialect).Format(text);

    /// <summary>编辑器当前选中的文本，由视图同步过来。有选中时「运行」只执行选中部分。</summary>
    public string SelectedSql { get; set; } = "";

    public MessagePane Messages { get; } = new();
    public ObservableCollection<OutputPane> Outputs { get; } = new();
    [ObservableProperty] private OutputPane? _selectedOutput;

    public async Task LoadDatabasesAsync()
    {
        try
        {
            var list = await _listDatabases();
            var keep = SelectedDatabase;
            Databases.Clear();
            foreach (var d in list) Databases.Add(d);
            SelectedDatabase = keep is not null && list.Contains(keep) ? keep : list.FirstOrDefault();
        }
        catch (Exception ex)
        {
            StatusText = $"读取数据库列表失败：{ex.Message}";
        }
    }

    private bool CanRun() => !string.IsNullOrWhiteSpace(Sql);

    [RelayCommand(CanExecute = nameof(CanRun))]
    public Task RunAsync() => ExecuteAsync(string.IsNullOrWhiteSpace(SelectedSql) ? Sql : SelectedSql);

    /// <summary>解释：对（选中的或第一条）语句加 EXPLAIN 前缀执行。</summary>
    [RelayCommand(CanExecute = nameof(CanRun))]
    public Task ExplainAsync()
    {
        var text = string.IsNullOrWhiteSpace(SelectedSql) ? Sql : SelectedSql;
        var first = SqlSplitter.Split(text).FirstOrDefault();
        if (first is null) return Task.CompletedTask;
        var prefix = _profile.Engine == DbEngine.Sqlite ? "EXPLAIN QUERY PLAN " : "EXPLAIN ";
        return ExecuteAsync(prefix + first);
    }

    [RelayCommand]
    public void Stop() => _cts?.Cancel();

    /// <summary>当前结果页对应的导出项；没有结果页时返回 null。</summary>
    public ViewModels.ExportItem? ExportItem()
    {
        var pane = SelectedOutput as ResultPane ?? Outputs.OfType<ResultPane>().FirstOrDefault();
        if (pane is null || string.IsNullOrWhiteSpace(pane.Sql)) return null;
        // 达梦的「库」只有一个，下拉框里选的是模式，导出连接不切模式，语句里需要写全名
        var database = _driver.SessionPerDatabase ? SelectedDatabase ?? _profile.Database : _profile.Database;
        return new ViewModels.ExportItem
        {
            Profile = _profile, Database = database ?? "", Name = $"{Title}-{pane.Title}", Sql = pane.Sql
        };
    }

    private async Task ExecuteAsync(string script)
    {
        if (IsBusy || string.IsNullOrWhiteSpace(script)) return;
        IsBusy = true;
        _cts = new CancellationTokenSource();

        foreach (var o in Outputs.Where(o => o is ResultPane).ToList()) Outputs.Remove(o);
        Messages.Text = "";
        StatusText = "正在执行…";

        try
        {
            var conn = await EnsureConnectionAsync(_cts.Token);
            var outcome = await _executor.ExecuteScriptAsync(conn, script, _cts.Token);

            // 连接被服务器超时断开时重连再试一次（只在整段脚本都没成功执行时重试）
            if (!outcome.Success && outcome.ResultSets.Count == 0 && TableDataTab.IsConnectionError(outcome.Error))
            {
                StatusText = "连接已断开，正在重连…";
                await DropConnectionAsync();
                conn = await EnsureConnectionAsync(_cts.Token);
                outcome = await _executor.ExecuteScriptAsync(conn, script, _cts.Token);
            }
            if (System.Text.RegularExpressions.Regex.IsMatch(script, @"\b(CREATE|ALTER|DROP|RENAME)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                Completion?.Invalidate();

            var n = 1;
            var log = new List<string>();
            foreach (var rs in outcome.ResultSets)
            {
                log.Add(rs.Sql.Trim());
                if (rs.Columns.Count == 0)
                {
                    log.Add($"> 受影响的行: {rs.AffectedRows}");
                }
                else
                {
                    var pane = new ResultPane
                    {
                        Title = $"结果 {n++}",
                        Sql = rs.Sql,
                        Columns = rs.Columns,
                        HasMore = rs.HasMore,
                        Summary = rs.HasMore
                            ? $"已装载前 {rs.Rows.Count} 条记录（服务端还有更多）"
                            : $"共 {rs.Rows.Count} 条记录"
                    };
                    foreach (var row in rs.Rows) pane.Rows.Add(new GridRow(row));
                    Outputs.Add(pane);
                    log.Add("> OK");
                }
                log.Add($"> 时间: {rs.Elapsed.TotalSeconds:F3}s");
                log.Add("");
            }

            if (!outcome.Success)
            {
                log.Add($"> {outcome.Error}");
                log.Add($"> 时间: {outcome.TotalElapsed.TotalSeconds:F3}s");
            }
            Messages.Text = string.Join(Environment.NewLine, log);

            // 出错时停在「信息」页让人看到错误；成功且有结果集时切到第一个结果
            SelectedOutput = outcome.Success ? Outputs.OfType<ResultPane>().FirstOrDefault() ?? (OutputPane)Messages : Messages;
            StatusText = outcome.Success
                ? $"查询时间: {outcome.TotalElapsed.TotalSeconds:F3}s"
                : "执行出错";
        }
        catch (OperationCanceledException)
        {
            StatusText = "已停止";
        }
        catch (Exception ex)
        {
            StatusText = "执行出错";
            Messages.Text = ex.Message;
            SelectedOutput = Messages;
            await DropConnectionAsync();
        }
        finally
        {
            IsBusy = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    /// <summary>
    /// 按当前选择的库拿连接：MySQL/PG/金仓 切库要换连接；达梦切模式用 SET SCHEMA。
    /// </summary>
    private async Task<DbConnection> EnsureConnectionAsync(CancellationToken ct)
    {
        var db = SelectedDatabase;
        if (_conn is not null && _conn.State == System.Data.ConnectionState.Open && _connDb == db)
            return _conn;

        if (_driver.SessionPerDatabase || _conn is null || _conn.State != System.Data.ConnectionState.Open)
        {
            await DropConnectionAsync();
            _conn = await ConnectionManager.OpenDedicatedAsync(_profile, db, ct);
        }

        if (!_driver.SessionPerDatabase && db is not null && _profile.Engine == DbEngine.Dameng)
        {
            await using var cmd = _conn.CreateCommand();
            cmd.CommandText = $"SET SCHEMA {_driver.QuoteIdentifier(db)}";
            await cmd.ExecuteNonQueryAsync(ct);
        }

        _connDb = db;
        return _conn;
    }

    private async Task DropConnectionAsync()
    {
        if (_conn is not null) await _conn.DisposeAsync();
        _conn = null;
        _connDb = null;
    }

    public override async ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        await DropConnectionAsync();
    }
}
