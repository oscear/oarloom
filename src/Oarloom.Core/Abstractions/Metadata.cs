namespace Oarloom.Core.Abstractions;

/// <summary>对象树上的节点种类，决定图标和右键菜单。</summary>
public enum DbObjectKind
{
    Connection, Database, Schema,
    TableFolder, ViewFolder, FunctionFolder, ProcedureFolder, SequenceFolder, QueryFolder,
    Table, View, Function, Procedure, Sequence, Query,
    Column, Index, ForeignKey
}

public sealed record DatabaseInfo(string Name);

public sealed record SchemaInfo(string Name);

public sealed record TableInfo(
    string Name,
    string? Schema,
    string Kind,          // BASE TABLE / VIEW
    long? RowCountEstimate,
    string? Comment)
{
    // 对象列表「详细信息」视图的附加列，引擎给不出的留空
    public long? DataLength { get; init; }
    public string? StorageEngine { get; init; }
    public DateTime? Created { get; init; }
    public DateTime? Modified { get; init; }
    public long? AutoIncrement { get; init; }
    public string? Collation { get; init; }
}

/// <summary>函数或存储过程。Identity 是引擎内部定位用的标识（PG 的 oid），取 DDL 时用。</summary>
public sealed record RoutineInfo(
    string Name,
    string? Schema,
    string Kind,          // FUNCTION / PROCEDURE
    string? Identity);

public sealed record ColumnInfo(
    string Name,
    string DataType,      // 已按各引擎格式化好的完整类型，如 varchar(64)
    bool Nullable,
    string? DefaultValue,
    bool IsPrimaryKey,
    bool IsAutoIncrement,
    string? Comment,
    int OrdinalPosition);

public sealed record IndexInfo(
    string Name,
    IReadOnlyList<string> Columns,
    bool IsUnique,
    bool IsPrimary);

public sealed record ForeignKeyInfo(
    string Name,
    IReadOnlyList<string> Columns,
    string ReferencedTable,
    IReadOnlyList<string> ReferencedColumns,
    string? OnDelete,
    string? OnUpdate);

/// <summary>表结构全貌，供「设计表」标签页和 DDL 生成使用。</summary>
public sealed record TableDefinition(
    TableInfo Table,
    IReadOnlyList<ColumnInfo> Columns,
    IReadOnlyList<IndexInfo> Indexes,
    IReadOnlyList<ForeignKeyInfo> ForeignKeys);
