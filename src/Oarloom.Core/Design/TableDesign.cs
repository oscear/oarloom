namespace Oarloom.Core.Design;

/// <summary>
/// 默认值的四种状态。只用一个字符串表示默认值分不清「空字符串」和「没有默认值」，
/// 也分不清文本和表达式（CURRENT_TIMESTAMP 不能加引号）——参考 HeidiSQL 的 cdtNothing/cdtText/cdtNull/cdtExpression。
/// </summary>
public enum DefaultKind { None, Null, Text, Expression }

public enum IndexKind { Normal, Unique, Fulltext }

/// <summary>
/// 设计器里的一个字段。
/// Id 在整个编辑过程中不变，OriginalName 记录库里的原名（新字段为 null）——
/// 保存时靠 Id 配对原快照和草稿，才能区分「改名」和「删掉再加一个」。
/// </summary>
public sealed class ColumnDesign
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string? OriginalName { get; set; }
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    /// <summary>长度；enum / set 里存值列表，如 'a','b'。</summary>
    public string Length { get; set; } = "";
    public string Scale { get; set; } = "";
    public bool NotNull { get; set; }
    public DefaultKind DefaultKind { get; set; }
    public string DefaultValue { get; set; } = "";
    public bool AutoIncrement { get; set; }
    public bool Unsigned { get; set; }
    public bool Zerofill { get; set; }
    public string Charset { get; set; } = "";
    public string Collation { get; set; } = "";
    /// <summary>MySQL：根据当前时间戳更新。</summary>
    public bool OnUpdateCurrentTimestamp { get; set; }
    public string Comment { get; set; } = "";
    /// <summary>PG：改类型时的 USING 表达式，留空则用 "列"::新类型。</summary>
    public string UsingExpression { get; set; } = "";
    /// <summary>PG：serial 列默认值里的序列名。关掉自增时据此 DROP DEFAULT，而不是 DROP IDENTITY。</summary>
    public string? SerialSequence { get; set; }

    public ColumnDesign Clone() => (ColumnDesign)MemberwiseClone();
}

public sealed class IndexColumn
{
    public Guid ColumnId { get; set; }
    /// <summary>MySQL 前缀索引长度。</summary>
    public string Prefix { get; set; } = "";
    public bool Descending { get; set; }

    public IndexColumn Clone() => (IndexColumn)MemberwiseClone();
}

public sealed class IndexDesign
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string? OriginalName { get; set; }
    public string Name { get; set; } = "";
    public IndexKind Kind { get; set; }
    /// <summary>BTREE / HASH（MySQL）；btree / hash / gin / gist（PG）。</summary>
    public string Method { get; set; } = "";
    public List<IndexColumn> Columns { get; set; } = new();
    public string Comment { get; set; } = "";
    /// <summary>
    /// 唯一约束（而不是唯一索引）。PG 要用 DROP CONSTRAINT 删，SQLite 的列级 UNIQUE 只能重建表才能改。
    /// </summary>
    public bool IsConstraint { get; set; }
    /// <summary>表达式索引等设计器无法表达的索引：只展示，不允许修改。</summary>
    public string? ReadOnlyDefinition { get; set; }

    public IndexDesign Clone()
    {
        var c = (IndexDesign)MemberwiseClone();
        c.Columns = Columns.Select(x => x.Clone()).ToList();
        return c;
    }
}

public sealed class ForeignKeyDesign
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string? OriginalName { get; set; }
    public string Name { get; set; } = "";
    public List<Guid> Columns { get; set; } = new();
    public string RefSchema { get; set; } = "";
    public string RefTable { get; set; } = "";
    public List<string> RefColumns { get; set; } = new();
    public string OnDelete { get; set; } = "";
    public string OnUpdate { get; set; } = "";

    public ForeignKeyDesign Clone()
    {
        var c = (ForeignKeyDesign)MemberwiseClone();
        c.Columns = Columns.ToList();
        c.RefColumns = RefColumns.ToList();
        return c;
    }
}

public sealed class CheckDesign
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string? OriginalName { get; set; }
    public string Name { get; set; } = "";
    public string Expression { get; set; } = "";

    public CheckDesign Clone() => (CheckDesign)MemberwiseClone();
}

/// <summary>整张表的设计。打开设计表时读一份作为原快照，再 Clone 一份给界面编辑。</summary>
public sealed class TableDesign
{
    public string Database { get; set; } = "";
    public string? Schema { get; set; }
    /// <summary>库里的表名，新建表为 null。</summary>
    public string? OriginalName { get; set; }
    public string Name { get; set; } = "";
    public string Comment { get; set; } = "";

    // MySQL 表选项
    public string Engine { get; set; } = "";
    public string Charset { get; set; } = "";
    public string Collation { get; set; } = "";
    public string AutoIncrementValue { get; set; } = "";

    public List<ColumnDesign> Columns { get; set; } = new();
    /// <summary>主键列，按主键中的顺序排列。</summary>
    public List<Guid> PrimaryKey { get; set; } = new();
    /// <summary>主键约束名（PG / 达梦删主键时要用）。</summary>
    public string PrimaryKeyName { get; set; } = "";
    public List<IndexDesign> Indexes { get; set; } = new();
    public List<ForeignKeyDesign> ForeignKeys { get; set; } = new();
    public List<CheckDesign> Checks { get; set; } = new();

    public bool IsNew => OriginalName is null;

    public ColumnDesign? Column(Guid id) => Columns.FirstOrDefault(c => c.Id == id);
    public string ColumnName(Guid id) => Column(id)?.Name ?? "";

    public TableDesign Clone()
    {
        var t = (TableDesign)MemberwiseClone();
        t.Columns = Columns.Select(c => c.Clone()).ToList();
        t.PrimaryKey = PrimaryKey.ToList();
        t.Indexes = Indexes.Select(i => i.Clone()).ToList();
        t.ForeignKeys = ForeignKeys.Select(f => f.Clone()).ToList();
        t.Checks = Checks.Select(c => c.Clone()).ToList();
        return t;
    }

    /// <summary>保存成功后，把草稿本身变成新的原快照（名字都记为原名）。</summary>
    public void MarkSaved()
    {
        OriginalName = Name;
        foreach (var c in Columns) c.OriginalName = c.Name;
        foreach (var i in Indexes) i.OriginalName = i.Name;
        foreach (var f in ForeignKeys) f.OriginalName = f.Name;
        foreach (var c in Checks) c.OriginalName = c.Name;
    }
}

/// <summary>一次保存要执行的脚本。</summary>
public sealed class DesignScript
{
    public List<string> Statements { get; } = new();
    /// <summary>整批放进一个事务（PG / 金仓 / SQLite 支持事务性 DDL）。</summary>
    public bool Transactional { get; set; }
    /// <summary>SQLite 重建表：外键开关要在事务外切换，执行器特殊处理。</summary>
    public bool SqliteRebuild { get; set; }
    /// <summary>给用户看的提示，如「MySQL 的结构修改不能回滚」。</summary>
    public List<string> Notes { get; } = new();

    public bool IsEmpty => Statements.Count == 0;

    public string ToText() => string.Join("\n\n", Statements.Select(s => s.TrimEnd().EndsWith(';') ? s.TrimEnd() : s.TrimEnd() + ";"));
}

/// <summary>保存时第几条语句失败。MySQL / 达梦的 DDL 不能回滚，要告诉用户前面几条已经生效。</summary>
public sealed class DesignExecutionException(int index, string statement, bool rolledBack, Exception inner)
    : Exception(inner.Message, inner)
{
    public int Index { get; } = index;
    public string Statement { get; } = statement;
    public bool RolledBack { get; } = rolledBack;
}
