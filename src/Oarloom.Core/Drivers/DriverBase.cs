using System.Data.Common;
using Oarloom.Core.Abstractions;

namespace Oarloom.Core.Drivers;

public abstract class DriverBase : IDbDriver
{
    public abstract DbEngine Engine { get; }
    public abstract string BuildConnectionString(ConnectionProfile profile);
    public abstract DbConnection CreateConnection(ConnectionProfile profile);

    public abstract Task<IReadOnlyList<DatabaseInfo>> ListDatabasesAsync(DbConnection conn, CancellationToken ct = default);
    public abstract Task<IReadOnlyList<SchemaInfo>> ListSchemasAsync(DbConnection conn, string database, CancellationToken ct = default);
    public abstract Task<IReadOnlyList<TableInfo>> ListTablesAsync(DbConnection conn, string database, string? schema, CancellationToken ct = default);
    public virtual Task<IReadOnlyList<RoutineInfo>> ListRoutinesAsync(DbConnection conn, string database, string? schema, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<RoutineInfo>>(Array.Empty<RoutineInfo>());
    public abstract Task<string> GetViewDdlAsync(DbConnection conn, string database, string? schema, string view, CancellationToken ct = default);
    public virtual Task<string> GetRoutineDdlAsync(DbConnection conn, string database, string? schema, RoutineInfo routine, CancellationToken ct = default)
        => Task.FromResult("");
    public virtual bool SessionPerDatabase => true;

    public virtual string BuildDropObject(string? schema, string name, bool isView)
        => $"DROP {(isView ? "VIEW" : "TABLE")} {QualifiedName(schema, name)}";
    public virtual string BuildEmptyTable(string? schema, string table)
        => $"DELETE FROM {QualifiedName(schema, table)}";
    public virtual string BuildTruncateTable(string? schema, string table)
        => $"TRUNCATE TABLE {QualifiedName(schema, table)}";
    public virtual string BuildRenameObject(string? schema, string oldName, string newName, bool isView)
        => $"ALTER {(isView ? "VIEW" : "TABLE")} {QualifiedName(schema, oldName)} RENAME TO {QuoteIdentifier(newName)}";

    public abstract Task<TableDefinition> DescribeTableAsync(DbConnection conn, string database, string? schema, string table, CancellationToken ct = default);
    public abstract string QuoteIdentifier(string name);
    public abstract Task<string> GetCreateTableDdlAsync(DbConnection conn, string database, string? schema, string table, CancellationToken ct = default);

    public virtual Task UseDatabaseAsync(DbConnection conn, string database, CancellationToken ct = default)
        => Task.CompletedTask;

    /// <summary>默认走 SQL 标准的 OFFSET/FETCH 之外最通用的 LIMIT/OFFSET，需要的引擎自行覆盖。</summary>
    public virtual string BuildBrowseQuery(string? schema, string table, string? whereClause, string? orderBy, long offset, int limit)
    {
        var target = QualifiedName(schema, table);
        var where = string.IsNullOrWhiteSpace(whereClause) ? "" : $" WHERE {whereClause}";
        var order = string.IsNullOrWhiteSpace(orderBy) ? "" : $" ORDER BY {orderBy}";
        return $"SELECT * FROM {target}{where}{order} LIMIT {limit} OFFSET {offset}";
    }

    public virtual string BuildSelectQuery(string? schema, string table, string? whereClause, string? orderBy)
    {
        var where = string.IsNullOrWhiteSpace(whereClause) ? "" : $" WHERE {whereClause}";
        var order = string.IsNullOrWhiteSpace(orderBy) ? "" : $" ORDER BY {orderBy}";
        return $"SELECT * FROM {QualifiedName(schema, table)}{where}{order}";
    }

    public virtual string QuoteLiteral(string value) => "'" + value.Replace("'", "''") + "'";

    public virtual string AsText(string columnExpression) => columnExpression;

    public virtual string FormatLiteral(object? value) => value switch
    {
        null or DBNull => "NULL",
        bool b => b ? "1" : "0",
        byte or sbyte or short or ushort or int or uint or long or ulong =>
            Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!,
        decimal d => d.ToString(System.Globalization.CultureInfo.InvariantCulture),
        double db => double.IsFinite(db) ? db.ToString("R", System.Globalization.CultureInfo.InvariantCulture) : "NULL",
        float f => float.IsFinite(f) ? f.ToString("R", System.Globalization.CultureInfo.InvariantCulture) : "NULL",
        DateTime dt => QuoteLiteral(dt.ToString(dt.Ticks % TimeSpan.TicksPerSecond == 0 ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd HH:mm:ss.ffffff",
            System.Globalization.CultureInfo.InvariantCulture)),
        DateTimeOffset dto => QuoteLiteral(dto.ToString("yyyy-MM-dd HH:mm:ss.ffffffzzz", System.Globalization.CultureInfo.InvariantCulture)),
        DateOnly d => QuoteLiteral(d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)),
        TimeOnly t => QuoteLiteral(t.ToString("HH:mm:ss.FFFFFF", System.Globalization.CultureInfo.InvariantCulture)),
        TimeSpan ts => QuoteLiteral(ts.ToString("c", System.Globalization.CultureInfo.InvariantCulture)),
        byte[] bytes => FormatBinary(bytes),
        _ => QuoteLiteral(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "")
    };

    protected virtual string FormatBinary(byte[] bytes) => $"X'{Convert.ToHexString(bytes)}'";

    public virtual string ParameterMarker(int index) => $"@p{index}";
    public virtual string ParameterName(int index) => $"@p{index}";
    public virtual string CastParameter(string marker, string columnDataType) => marker;

    public virtual bool IsComparableType(string columnDataType)
    {
        var t = columnDataType.ToLowerInvariant();
        return !(t.Contains("json") || t.Contains("blob") || t.Contains("clob") || t.Contains("geometry")
                 || t.Contains("xml") || t is "text" or "image" or "longtext" or "mediumtext" or "tinytext");
    }

    public string QualifiedName(string? schema, string table) =>
        string.IsNullOrEmpty(schema)
            ? QuoteIdentifier(table)
            : $"{QuoteIdentifier(schema)}.{QuoteIdentifier(table)}";

    // ---- 供子类复用的小工具 ----

    protected static DbCommand Cmd(DbConnection conn, string sql)
    {
        var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd;
    }

    protected static async Task<List<T>> QueryAsync<T>(
        DbConnection conn, string sql, Func<DbDataReader, T> map, CancellationToken ct)
    {
        var list = new List<T>();
        await using var cmd = Cmd(conn, sql);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(map(reader));
        return list;
    }

    protected static async Task<object?> ScalarAsync(DbConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = Cmd(conn, sql);
        return await cmd.ExecuteScalarAsync(ct);
    }

    protected static string? Str(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetValue(i)?.ToString();

    /// <summary>字符串字面量转义，只用于拼系统表查询里的对象名，不用于用户数据。</summary>
    protected static string Lit(string s) => "'" + s.Replace("'", "''") + "'";
}
