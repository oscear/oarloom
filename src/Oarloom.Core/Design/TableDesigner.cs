using System.Data.Common;
using System.Text.RegularExpressions;
using Oarloom.Core.Abstractions;
using Oarloom.Core.Drivers;

namespace Oarloom.Core.Design;

/// <summary>设计器界面按引擎显示/隐藏的部分。</summary>
public sealed record DesignerFeatures(
    bool Unsigned,
    bool Charset,
    bool OnUpdate,
    bool Comments,
    bool TableOptions,
    bool ReorderColumns,
    bool Checks,
    bool IndexComment,
    bool IndexPrefix,
    IReadOnlyList<IndexKind> IndexKinds,
    IReadOnlyList<string> IndexMethods,
    IReadOnlyList<string> ForeignKeyActions);

/// <summary>
/// 表设计器：读取表结构成可编辑的设计，再把「原快照 → 草稿」的差异生成建表 / 改表脚本。
///
/// 变更计算照成熟客户端的做法（HeidiSQL table_editor、DbGate alterPlan、Beekeeper ChangeBuilder）：
///   1. 字段、索引、外键、检查约束都按固定 Id 配对，分出 新增 / 删除 / 修改；
///   2. 语句顺序：先删外键和检查 → 删索引、主键 → 删列 → 改名 → 改列 → 加列 → 加主键、索引、检查 → 加外键 → 注释 → 改表名；
///   3. 各引擎的语法和限制在子类里处理。
/// </summary>
public abstract class TableDesigner
{
    protected TableDesigner(IDbDriver driver) => Driver = driver;

    protected IDbDriver Driver { get; }
    public DbEngine Engine => Driver.Engine;
    public abstract IReadOnlyList<DataTypeSpec> DataTypes { get; }
    public abstract DesignerFeatures Features { get; }

    public abstract Task<TableDesign> LoadAsync(DbConnection conn, string database, string? schema, string table, CancellationToken ct = default);

    /// <summary>生成脚本。original 为 null 表示新建表。</summary>
    public abstract DesignScript BuildScript(TableDesign? original, TableDesign draft);

    /// <summary>MySQL 的字符集、排序规则、引擎下拉用；其余引擎返回空。</summary>
    public virtual Task<IReadOnlyList<string>> ListCharsetsAsync(DbConnection conn, CancellationToken ct = default) => Empty();
    public virtual Task<IReadOnlyList<string>> ListCollationsAsync(DbConnection conn, string charset, CancellationToken ct = default) => Empty();
    public virtual Task<IReadOnlyList<string>> ListEnginesAsync(DbConnection conn, CancellationToken ct = default) => Empty();
    private static Task<IReadOnlyList<string>> Empty() => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

    public virtual TableDesign NewTable(string database, string? schema) => new() { Database = database, Schema = schema };

    /// <summary>新字段的初始值（添加字段时用）。</summary>
    public virtual ColumnDesign NewColumn() => new() { Type = DataTypes.FirstOrDefault(t => t.Category == TypeCategory.Text && t.HasLength)?.Name ?? "varchar", Length = "255" };

    /// <summary>保存前校验，返回错误说明；通过返回 null。</summary>
    public virtual string? Validate(TableDesign draft)
    {
        if (string.IsNullOrWhiteSpace(draft.Name)) return "表名不能为空。";
        if (draft.Columns.Count == 0) return "表至少要有一个字段。";
        foreach (var c in draft.Columns)
        {
            if (string.IsNullOrWhiteSpace(c.Name)) return "有字段没有填写名称。";
            if (string.IsNullOrWhiteSpace(c.Type)) return $"字段「{c.Name}」没有填写类型。";
        }
        var dup = draft.Columns.GroupBy(c => c.Name.Trim(), StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (dup is not null) return $"字段名「{dup.Key}」重复。";
        foreach (var i in draft.Indexes.Where(i => i.ReadOnlyDefinition is null))
        {
            if (i.Columns.Count == 0) return $"索引「{i.Name}」至少要包含一个字段。";
            if (string.IsNullOrWhiteSpace(i.Name) && Engine != DbEngine.MySql) return "有索引没有填写名称。";
        }
        foreach (var f in draft.ForeignKeys)
        {
            if (f.Columns.Count == 0 || string.IsNullOrWhiteSpace(f.RefTable) || f.RefColumns.Count == 0)
                return $"外键「{f.Name}」需要填写字段、被引用的表和被引用的字段。";
            if (f.Columns.Count != f.RefColumns.Count)
                return $"外键「{f.Name}」的字段数和被引用字段数不一致。";
        }
        foreach (var c in draft.Checks)
            if (string.IsNullOrWhiteSpace(c.Expression)) return $"检查约束「{c.Name}」没有填写表达式。";
        return null;
    }

    /// <summary>
    /// 执行脚本。支持事务性 DDL 的引擎整批在一个事务里，失败回滚；
    /// 否则逐条执行，失败即停，并报告停在第几条（前面的已经生效）。
    /// </summary>
    public virtual async Task ExecuteAsync(DbConnection conn, DesignScript script, CancellationToken ct = default)
    {
        DbTransaction? tx = script.Transactional ? await conn.BeginTransactionAsync(ct) : null;
        for (var i = 0; i < script.Statements.Count; i++)
        {
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = script.Statements[i];
                await cmd.ExecuteNonQueryAsync(ct);
            }
            catch (Exception ex)
            {
                if (tx is not null)
                {
                    try { await tx.RollbackAsync(CancellationToken.None); } catch { /* 连接断了回滚也会失败 */ }
                    await tx.DisposeAsync();
                }
                throw new DesignExecutionException(i, script.Statements[i], tx is not null, ex);
            }
        }
        if (tx is not null)
        {
            await tx.CommitAsync(ct);
            await tx.DisposeAsync();
        }
    }

    // ================= 对比工具 =================

    protected sealed record Diff<T>(List<T> Removed, List<T> Added, List<(T Old, T New)> Common);

    protected static Diff<T> Pair<T>(IEnumerable<T> original, IEnumerable<T> draft, Func<T, Guid> id)
    {
        var o = original.ToList();
        var d = draft.ToList();
        var dIds = d.Select(id).ToHashSet();
        var oById = o.ToDictionary(id);
        return new Diff<T>(
            o.Where(x => !dIds.Contains(id(x))).ToList(),
            d.Where(x => !oById.ContainsKey(id(x))).ToList(),
            d.Where(x => oById.ContainsKey(id(x))).Select(x => (oById[id(x)], x)).ToList());
    }

    /// <summary>字段除名字外的定义是否相同。默认值、类型名按引擎归一化后再比，避免「没改也生成语句」。</summary>
    protected virtual bool SameDefinition(ColumnDesign a, ColumnDesign b) =>
        SameText(NormalizeType(a.Type), NormalizeType(b.Type))
        && SameText(a.Length.Replace(" ", ""), b.Length.Replace(" ", ""))
        && SameText(a.Scale, b.Scale)
        && a.NotNull == b.NotNull
        && SameDefault(a, b)
        && a.AutoIncrement == b.AutoIncrement
        && a.Unsigned == b.Unsigned
        && a.Zerofill == b.Zerofill
        && SameText(a.Charset, b.Charset)
        && SameText(a.Collation, b.Collation)
        && a.OnUpdateCurrentTimestamp == b.OnUpdateCurrentTimestamp;

    protected virtual bool SameDefault(ColumnDesign a, ColumnDesign b)
    {
        var (ka, va) = EffectiveDefault(a);
        var (kb, vb) = EffectiveDefault(b);
        if (ka != kb) return false;
        return ka switch
        {
            // 数值列读回来会带小数位（0 → 0.00），两边都是数字时按数值比
            DefaultKind.Text => va == vb || (decimal.TryParse(va, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var na)
                                             && decimal.TryParse(vb, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var nb) && na == nb),
            DefaultKind.Expression => string.Equals(Regex.Replace(va, @"\s+", ""), Regex.Replace(vb, @"\s+", ""), StringComparison.OrdinalIgnoreCase),
            _ => true
        };
    }

    /// <summary>可空列上「无默认」和「默认 NULL」等价；自增列的默认值无意义。</summary>
    protected virtual (DefaultKind, string) EffectiveDefault(ColumnDesign c)
    {
        if (c.AutoIncrement) return (DefaultKind.None, "");
        if (c.DefaultKind == DefaultKind.None && !c.NotNull) return (DefaultKind.Null, "");
        return (c.DefaultKind, c.DefaultValue);
    }

    protected virtual string NormalizeType(string type) => type.Trim().ToLowerInvariant();

    protected static bool SameText(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    protected static bool SameIndex(TableDesign ot, IndexDesign a, TableDesign dt, IndexDesign b) =>
        a.Name == b.Name && a.Kind == b.Kind && SameText(a.Method, b.Method) && a.Comment == b.Comment
        && a.Columns.Count == b.Columns.Count
        && a.Columns.Zip(b.Columns).All(p => p.First.ColumnId == p.Second.ColumnId && p.First.Prefix.Trim() == p.Second.Prefix.Trim()
                                             && p.First.Descending == p.Second.Descending)
        // 索引里的字段被改名不算索引变化（改名会自动带过去），但字段被删会让索引跟着删
        && a.Columns.All(c => dt.Column(c.ColumnId) is not null);

    protected static bool SameForeignKey(TableDesign ot, ForeignKeyDesign a, TableDesign dt, ForeignKeyDesign b) =>
        a.Name == b.Name && a.Columns.SequenceEqual(b.Columns) && SameText(a.RefSchema, b.RefSchema) && a.RefTable == b.RefTable
        && a.RefColumns.SequenceEqual(b.RefColumns) && SameText(Action(a.OnDelete), Action(b.OnDelete)) && SameText(Action(a.OnUpdate), Action(b.OnUpdate))
        && a.Columns.All(c => dt.Column(c) is not null);

    /// <summary>空和 NO ACTION / RESTRICT 在大多数库里都是默认行为，比较时视为相同。</summary>
    private static string Action(string a) => a.Trim().ToUpperInvariant() is "" or "NO ACTION" or "RESTRICT" ? "" : a.Trim();

    protected static bool SameCheck(CheckDesign a, CheckDesign b) =>
        a.Name == b.Name && string.Equals(Regex.Replace(a.Expression, @"[\s()]", ""), Regex.Replace(b.Expression, @"[\s()]", ""), StringComparison.OrdinalIgnoreCase);

    // ================= 生成工具 =================

    protected string Q(string identifier) => Driver.QuoteIdentifier(identifier);
    protected string Lit(string value) => Driver.QuoteLiteral(value);

    protected string TableRef(TableDesign t, string name) => Driver.QualifiedName(t.Schema, name);

    protected string Cols(TableDesign t, IEnumerable<Guid> ids) => string.Join(", ", ids.Select(id => Q(t.ColumnName(id))));

    /// <summary>类型文本：类型名 + (长度[, 小数位])。数组类型的长度加在 [] 前面。</summary>
    protected static string TypeText(ColumnDesign c)
    {
        var type = c.Type.Trim();
        if (string.IsNullOrWhiteSpace(c.Length)) return type;
        var args = string.IsNullOrWhiteSpace(c.Scale) ? c.Length.Trim() : $"{c.Length.Trim()},{c.Scale.Trim()}";
        return type.EndsWith("[]") ? $"{type[..^2]}({args})[]" : $"{type}({args})";
    }

    /// <summary>把 varchar(64)、decimal(10,2)、int(11) unsigned zerofill 这类类型文本拆开。</summary>
    protected static (string Type, string Length, string Scale, string Modifiers) ParseType(string text)
    {
        var m = Regex.Match(text.Trim(), @"^(?<type>[^(]+?)\s*(\((?<args>.*)\))?(?<rest>(\s+[a-z ]+|\[\])?)$", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (!m.Success) return (text.Trim(), "", "", "");
        var type = m.Groups["type"].Value.Trim();
        var args = m.Groups["args"].Value;
        var rest = m.Groups["rest"].Value.Trim();
        if (args.Length == 0) return (type, "", "", rest);
        // enum('a','b') 的值列表里可能有逗号，不能按逗号拆
        if (args.Contains('\'')) return (type, args, "", rest);
        var parts = args.Split(',', StringSplitOptions.TrimEntries);
        return (type, parts[0], parts.Length > 1 ? parts[1] : "", rest);
    }

    /// <summary>自增列只用于整数；给默认值、非整数列设自增前的统一判断。</summary>
    protected bool IsIntegerType(string type) =>
        DataTypeSpec.Find(DataTypes, type)?.Category == TypeCategory.Integer
        || Regex.IsMatch(type, @"int|serial", RegexOptions.IgnoreCase);
}

public static class DesignerRegistry
{
    public static TableDesigner Get(DbEngine engine) => engine switch
    {
        DbEngine.MySql => new MySqlTableDesigner(DriverRegistry.Get(engine)),
        DbEngine.PostgreSql or DbEngine.Kingbase => new PostgresTableDesigner(DriverRegistry.Get(engine)),
        DbEngine.Dameng => new DamengTableDesigner(DriverRegistry.Get(engine)),
        DbEngine.Sqlite => new SqliteTableDesigner(DriverRegistry.Get(engine)),
        _ => throw new NotSupportedException(engine.ToString())
    };
}
