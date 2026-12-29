using System.Data.Common;
using Oarloom.Core.Abstractions;
using MySqlConnector;

namespace Oarloom.Core.Drivers;

public sealed class MySqlDriver : DriverBase
{
    public override DbEngine Engine => DbEngine.MySql;

    public override string BuildConnectionString(ConnectionProfile p)
    {
        var b = new MySqlConnectionStringBuilder
        {
            Server = p.Host,
            Port = (uint)(p.Port > 0 ? p.Port : 3306),
            UserID = p.User,
            Password = p.Password,
            // 不在连接串里指定库，让用户能在树上看到实例下所有库
            AllowUserVariables = true,
            ConnectionTimeout = 10
        };
        if (!string.IsNullOrEmpty(p.Database)) b.Database = p.Database;
        foreach (var kv in p.Extra) b[kv.Key] = kv.Value;
        return b.ToString();
    }

    public override DbConnection CreateConnection(ConnectionProfile p) => new MySqlConnection(BuildConnectionString(p));

    public override string QuoteIdentifier(string name) => "`" + name.Replace("`", "``") + "`";

    /// <summary>MySQL 默认把反斜杠当转义符，字面量里的反斜杠要成对写。</summary>
    public override string QuoteLiteral(string value) => "'" + value.Replace("\\", "\\\\").Replace("'", "''") + "'";

    public override async Task<IReadOnlyList<DatabaseInfo>> ListDatabasesAsync(DbConnection conn, CancellationToken ct = default)
        => await QueryAsync(conn,
            @"SELECT schema_name FROM information_schema.schemata
              WHERE schema_name NOT IN ('information_schema','performance_schema','mysql','sys')
              ORDER BY schema_name",
            r => new DatabaseInfo(r.GetString(0)), ct);

    /// <summary>MySQL 没有独立的 schema 层，库即容器。</summary>
    public override Task<IReadOnlyList<SchemaInfo>> ListSchemasAsync(DbConnection conn, string database, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<SchemaInfo>>(Array.Empty<SchemaInfo>());

    public override async Task<IReadOnlyList<TableInfo>> ListTablesAsync(DbConnection conn, string database, string? schema, CancellationToken ct = default)
        => await QueryAsync(conn,
            $@"SELECT table_name, table_type, table_rows, table_comment, data_length + index_length, engine,
                      create_time, update_time, auto_increment, table_collation
               FROM information_schema.tables
               WHERE table_schema = {Lit(database)}
               ORDER BY table_type, table_name",
            r => new TableInfo(
                r.GetString(0),
                database,
                r.GetString(1) == "VIEW" ? "VIEW" : "BASE TABLE",
                r.IsDBNull(2) ? null : Convert.ToInt64(r.GetValue(2)),
                Str(r, 3))
            {
                DataLength = r.IsDBNull(4) ? null : Convert.ToInt64(r.GetValue(4)),
                StorageEngine = Str(r, 5),
                Created = r.IsDBNull(6) ? null : Convert.ToDateTime(r.GetValue(6)),
                Modified = r.IsDBNull(7) ? null : Convert.ToDateTime(r.GetValue(7)),
                AutoIncrement = r.IsDBNull(8) ? null : Convert.ToInt64(r.GetValue(8)),
                Collation = Str(r, 9)
            }, ct);

    /// <summary>
    /// 读单表结构。全部用 SHOW 命令：它们只打开这一张表的元数据。
    /// 不用 information_schema.statistics / key_column_usage / referential_constraints ——
    /// 在 MySQL 5.7 上这几张视图（尤其外键那组关联）会扫描整个实例的所有表，表多的库上几十秒都查不完。
    /// </summary>
    public override async Task<TableDefinition> DescribeTableAsync(DbConnection conn, string database, string? schema, string table, CancellationToken ct = default)
    {
        var target = $"{QuoteIdentifier(database)}.{QuoteIdentifier(table)}";

        var cols = new List<ColumnInfo>();
        await using (var cmd = Cmd(conn, $"SHOW FULL COLUMNS FROM {target}"))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            int F(string name) => r.GetOrdinal(name);
            while (await r.ReadAsync(ct))
                cols.Add(new ColumnInfo(
                    Name: r.GetString(F("Field")),
                    DataType: Convert.ToString(r.GetValue(F("Type")))!,
                    Nullable: r.GetString(F("Null")) == "YES",
                    DefaultValue: Str(r, F("Default")),
                    IsPrimaryKey: Str(r, F("Key")) == "PRI",
                    IsAutoIncrement: (Str(r, F("Extra")) ?? "").Contains("auto_increment", StringComparison.OrdinalIgnoreCase),
                    Comment: Str(r, F("Comment")) is { Length: > 0 } c ? c : null,
                    OrdinalPosition: cols.Count + 1));
        }

        var idxRows = new List<(string Name, string Col, bool Unique)>();
        await using (var cmd = Cmd(conn, $"SHOW INDEX FROM {target}"))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                // MySQL 8 的函数索引没有列名，定位记录用不上，跳过
                var col = Str(r, r.GetOrdinal("Column_name"));
                if (col is null) continue;
                idxRows.Add((r.GetString(r.GetOrdinal("Key_name")), col, Convert.ToInt32(r.GetValue(r.GetOrdinal("Non_unique"))) == 0));
            }
        }
        var indexes = idxRows.GroupBy(x => x.Name)
            .Select(g => new IndexInfo(g.Key, g.Select(x => x.Col).ToList(), g.First().Unique, g.Key == "PRIMARY"))
            .ToList();

        var fks = ParseForeignKeys(await GetCreateTableDdlAsync(conn, database, schema, table, ct));

        var meta = (await QueryAsync(conn,
                       $@"SELECT table_type, table_rows, table_comment FROM information_schema.tables
                          WHERE table_schema = {Lit(database)} AND table_name = {Lit(table)}",
                       r => new TableInfo(table, database, r.GetString(0) == "VIEW" ? "VIEW" : "BASE TABLE",
                           r.IsDBNull(1) ? null : Convert.ToInt64(r.GetValue(1)), Str(r, 2)), ct)).FirstOrDefault()
                   ?? new TableInfo(table, database, "BASE TABLE", null, null);
        return new TableDefinition(meta, cols, indexes, fks);
    }

    private static readonly System.Text.RegularExpressions.Regex ForeignKeyPattern = new(
        @"CONSTRAINT `(?<name>(?:[^`]|``)+)` FOREIGN KEY \((?<cols>[^)]*)\) REFERENCES (?:`(?:[^`]|``)+`\.)?`(?<ref>(?:[^`]|``)+)` \((?<refcols>[^)]*)\)" +
        @"(?: ON DELETE (?<del>RESTRICT|CASCADE|SET NULL|NO ACTION|SET DEFAULT))?(?: ON UPDATE (?<upd>RESTRICT|CASCADE|SET NULL|NO ACTION|SET DEFAULT))?");

    /// <summary>从 SHOW CREATE TABLE 的输出里解析外键，代替慢的 information_schema 关联查询。</summary>
    internal static List<ForeignKeyInfo> ParseForeignKeys(string ddl)
    {
        static List<string> Names(string list) =>
            System.Text.RegularExpressions.Regex.Matches(list, "`((?:[^`]|``)+)`").Select(m => m.Groups[1].Value.Replace("``", "`")).ToList();

        return ForeignKeyPattern.Matches(ddl).Select(m => new ForeignKeyInfo(
            m.Groups["name"].Value.Replace("``", "`"),
            Names(m.Groups["cols"].Value),
            m.Groups["ref"].Value.Replace("``", "`"),
            Names(m.Groups["refcols"].Value),
            m.Groups["del"].Success ? m.Groups["del"].Value : null,
            m.Groups["upd"].Success ? m.Groups["upd"].Value : null)).ToList();
    }

    public override async Task<IReadOnlyList<RoutineInfo>> ListRoutinesAsync(DbConnection conn, string database, string? schema, CancellationToken ct = default)
        => await QueryAsync(conn,
            $@"SELECT routine_name, routine_type FROM information_schema.routines
               WHERE routine_schema = {Lit(database)}
               ORDER BY routine_name",
            r => new RoutineInfo(r.GetString(0), database, r.GetString(1), null), ct);

    public override async Task<string> GetViewDdlAsync(DbConnection conn, string database, string? schema, string view, CancellationToken ct = default)
    {
        await using var cmd = Cmd(conn, $"SHOW CREATE VIEW {QuoteIdentifier(database)}.{QuoteIdentifier(view)}");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) && r.FieldCount > 1 ? r.GetString(1) + ";" : "";
    }

    public override async Task<string> GetRoutineDdlAsync(DbConnection conn, string database, string? schema, RoutineInfo routine, CancellationToken ct = default)
    {
        var kind = routine.Kind == "PROCEDURE" ? "PROCEDURE" : "FUNCTION";
        await using var cmd = Cmd(conn, $"SHOW CREATE {kind} {QuoteIdentifier(database)}.{QuoteIdentifier(routine.Name)}");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        // 结果第 3 列是 Create Function / Create Procedure；无权限时该列为 NULL
        return await r.ReadAsync(ct) && r.FieldCount > 2 && !r.IsDBNull(2) ? r.GetString(2) : "";
    }

    /// <summary>MySQL 重命名表和视图都用 RENAME TABLE。</summary>
    public override string BuildRenameObject(string? schema, string oldName, string newName, bool isView)
        => $"RENAME TABLE {QualifiedName(schema, oldName)} TO {QualifiedName(schema, newName)}";

    public override async Task<string> GetCreateTableDdlAsync(DbConnection conn, string database, string? schema, string table, CancellationToken ct = default)
    {
        await using var cmd = Cmd(conn, $"SHOW CREATE TABLE {QuoteIdentifier(database)}.{QuoteIdentifier(table)}");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) && r.FieldCount > 1 ? r.GetString(1) + ";" : "";
    }

    public override async Task UseDatabaseAsync(DbConnection conn, string database, CancellationToken ct = default)
    {
        await using var cmd = Cmd(conn, $"USE {QuoteIdentifier(database)}");
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
