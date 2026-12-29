using System.Data.Common;

namespace Oarloom.Core.Abstractions;

/// <summary>
/// 每种数据库实现一个。适配层只暴露「对象树要什么」「网格要什么」，
/// 各引擎方言差异（引号、分页语法、系统表位置）全部收敛在实现内部，UI 层一律不感知。
/// </summary>
public interface IDbDriver
{
    DbEngine Engine { get; }

    /// <summary>把连接配置拼成该引擎的连接串。</summary>
    string BuildConnectionString(ConnectionProfile profile);

    /// <summary>创建一个未打开的连接对象。</summary>
    DbConnection CreateConnection(ConnectionProfile profile);

    // ---- 对象树数据源 ----
    Task<IReadOnlyList<DatabaseInfo>> ListDatabasesAsync(DbConnection conn, CancellationToken ct = default);
    Task<IReadOnlyList<SchemaInfo>> ListSchemasAsync(DbConnection conn, string database, CancellationToken ct = default);
    Task<IReadOnlyList<TableInfo>> ListTablesAsync(DbConnection conn, string database, string? schema, CancellationToken ct = default);
    Task<IReadOnlyList<RoutineInfo>> ListRoutinesAsync(DbConnection conn, string database, string? schema, CancellationToken ct = default);
    Task<TableDefinition> DescribeTableAsync(DbConnection conn, string database, string? schema, string table, CancellationToken ct = default);

    // ---- SQL 方言 ----
    /// <summary>用该引擎的规则给标识符加引号，防止关键字/大小写/特殊字符出问题。</summary>
    string QuoteIdentifier(string name);

    /// <summary>生成带分页的「浏览表数据」语句。offset/limit 语法各引擎不同。</summary>
    string BuildBrowseQuery(string? schema, string table, string? whereClause, string? orderBy, long offset, int limit);

    /// <summary>不分页的整表查询（导出用），条件和排序同浏览。</summary>
    string BuildSelectQuery(string? schema, string table, string? whereClause, string? orderBy);

    // ---- 字面量（筛选条件、导出 SQL 用） ----
    /// <summary>字符串字面量，按引擎规则转义。</summary>
    string QuoteLiteral(string value);
    /// <summary>把读出来的值写成可回灌的 SQL 字面量（INSERT 导出用）。</summary>
    string FormatLiteral(object? value);
    /// <summary>把列表达式转成文本再做 LIKE。PG 系整数列不能直接 LIKE。</summary>
    string AsText(string columnExpression);

    /// <summary>生成建表 DDL，供「查看 DDL」标签页使用。</summary>
    Task<string> GetCreateTableDdlAsync(DbConnection conn, string database, string? schema, string table, CancellationToken ct = default);

    /// <summary>视图定义，供信息窗格的 DDL 页。</summary>
    Task<string> GetViewDdlAsync(DbConnection conn, string database, string? schema, string view, CancellationToken ct = default);

    /// <summary>函数/过程定义。</summary>
    Task<string> GetRoutineDdlAsync(DbConnection conn, string database, string? schema, RoutineInfo routine, CancellationToken ct = default);

    /// <summary>带模式前缀并加好引号的表名。</summary>
    string QualifiedName(string? schema, string table);

    // ---- 参数化语句（表数据编辑用） ----
    /// <summary>SQL 里第 i 个参数的占位写法，如 @p0 / :p0。</summary>
    string ParameterMarker(int index);
    /// <summary>DbParameter.ParameterName 的写法。</summary>
    string ParameterName(int index);
    /// <summary>
    /// 新值一律以文本参数传入，由数据库按列类型转换。PG 系不做文本到其他类型的隐式转换，
    /// 需要显式 CAST；其余引擎原样返回占位符。
    /// </summary>
    string CastParameter(string marker, string columnDataType);
    /// <summary>该类型的列能否用 = 比较（JSON、大对象等不行），无主键时决定哪些列参与定位。</summary>
    bool IsComparableType(string columnDataType);

    // ---- 对象维护语句（右键菜单用） ----
    string BuildDropObject(string? schema, string name, bool isView);
    string BuildEmptyTable(string? schema, string table);
    string BuildTruncateTable(string? schema, string table);
    string BuildRenameObject(string? schema, string oldName, string newName, bool isView);

    /// <summary>
    /// 连接是否绑定在某个库上（MySQL/PG/金仓 是：切库要换连接；达梦/SQLite 否：一条连接看全部）。
    /// 连接管理据此决定按「连接」还是按「连接+库」开会话。
    /// </summary>
    bool SessionPerDatabase { get; }

    /// <summary>切换当前库（MySQL 的 USE / PG 系需要重连，各实现自理）。</summary>
    Task UseDatabaseAsync(DbConnection conn, string database, CancellationToken ct = default);
}
