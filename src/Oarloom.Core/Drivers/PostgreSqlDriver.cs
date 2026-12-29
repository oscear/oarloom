using System.Data.Common;
using Oarloom.Core.Abstractions;
using Npgsql;

namespace Oarloom.Core.Drivers;

/// <summary>
/// PostgreSQL 驱动。人大金仓 KingbaseES V8 是 PG 内核，元数据查询与本类完全一致，
/// 故 KingbaseDriver 直接继承本类，只替换连接对象。
/// </summary>
public class PostgreSqlDriver : DriverBase
{
    public override DbEngine Engine => DbEngine.PostgreSql;

    public override string BuildConnectionString(ConnectionProfile p)
    {
        var b = new NpgsqlConnectionStringBuilder
        {
            Host = p.Host,
            Port = p.Port > 0 ? p.Port : 5432,
            Username = p.User,
            Password = p.Password,
            Database = string.IsNullOrEmpty(p.Database) ? "postgres" : p.Database,
            Timeout = 10,
            IncludeErrorDetail = true
        };
        foreach (var kv in p.Extra) b[kv.Key] = kv.Value;
        return b.ToString();
    }

    public override DbConnection CreateConnection(ConnectionProfile p) => new NpgsqlConnection(BuildConnectionString(p));

    public override string QuoteIdentifier(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";

    public override string AsText(string columnExpression) => $"CAST({columnExpression} AS TEXT)";

    public override string FormatLiteral(object? value) => value switch
    {
        bool b => b ? "TRUE" : "FALSE",
        Array arr and not byte[] => QuoteLiteral("{" + string.Join(",", arr.Cast<object?>().Select(ArrayElement)) + "}"),
        _ => base.FormatLiteral(value)
    };

    private static string ArrayElement(object? v) => v switch
    {
        null => "NULL",
        string s => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"",
        _ => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? ""
    };

    protected override string FormatBinary(byte[] bytes) => $"'\\x{Convert.ToHexString(bytes)}'::bytea";

    /// <summary>PG 不会把 text 参数隐式转成 integer / jsonb / 枚举等类型，写入时显式 CAST。</summary>
    public override string CastParameter(string marker, string columnDataType) => $"CAST({marker} AS {columnDataType})";

    public override bool IsComparableType(string columnDataType)
    {
        var t = columnDataType.ToLowerInvariant();
        return !(t.StartsWith("json") || t is "xml" or "point" or "polygon" or "line" or "box" or "circle" or "path");
    }

    public override async Task<IReadOnlyList<DatabaseInfo>> ListDatabasesAsync(DbConnection conn, CancellationToken ct = default)
        => await QueryAsync(conn,
            "SELECT datname FROM pg_database WHERE datistemplate = false ORDER BY datname",
            r => new DatabaseInfo(r.GetString(0)), ct);

    public override async Task<IReadOnlyList<SchemaInfo>> ListSchemasAsync(DbConnection conn, string database, CancellationToken ct = default)
        => await QueryAsync(conn,
            @"SELECT nspname FROM pg_namespace
              WHERE nspname NOT LIKE 'pg\_%' AND nspname <> 'information_schema'
              ORDER BY nspname",
            r => new SchemaInfo(r.GetString(0)), ct);

    public override async Task<IReadOnlyList<TableInfo>> ListTablesAsync(DbConnection conn, string database, string? schema, CancellationToken ct = default)
    {
        schema ??= "public";
        return await QueryAsync(conn,
            $@"SELECT c.relname,
                      CASE c.relkind WHEN 'v' THEN 'VIEW' WHEN 'm' THEN 'VIEW' ELSE 'BASE TABLE' END,
                      c.reltuples::bigint,
                      obj_description(c.oid),
                      CASE WHEN c.relkind IN ('r','p','m') THEN pg_total_relation_size(c.oid) END
               FROM pg_class c
               JOIN pg_namespace n ON n.oid = c.relnamespace
               WHERE n.nspname = {Lit(schema)} AND c.relkind IN ('r','p','v','m')
               ORDER BY c.relkind, c.relname",
            r => new TableInfo(r.GetString(0), schema, r.GetString(1),
                // reltuples 在从未 ANALYZE 过的表上是 -1，按「未知」处理
                r.IsDBNull(2) || r.GetInt64(2) < 0 ? null : r.GetInt64(2), Str(r, 3))
            {
                DataLength = r.IsDBNull(4) ? null : r.GetInt64(4)
            }, ct);
    }

    public override async Task<TableDefinition> DescribeTableAsync(DbConnection conn, string database, string? schema, string table, CancellationToken ct = default)
    {
        schema ??= "public";

        var cols = await QueryAsync(conn,
            $@"SELECT a.attname,
                      format_type(a.atttypid, a.atttypmod),
                      NOT a.attnotnull,
                      pg_get_expr(d.adbin, d.adrelid),
                      COALESCE(pk.is_pk, false),
                      COALESCE(pg_get_expr(d.adbin, d.adrelid) LIKE 'nextval%', false) OR a.attidentity <> '',
                      col_description(a.attrelid, a.attnum),
                      a.attnum
               FROM pg_attribute a
               JOIN pg_class c ON c.oid = a.attrelid
               JOIN pg_namespace n ON n.oid = c.relnamespace
               LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
               LEFT JOIN (
                   SELECT k.attname, true AS is_pk
                   FROM pg_constraint ct
                   JOIN pg_attribute k ON k.attrelid = ct.conrelid AND k.attnum = ANY(ct.conkey)
                   JOIN pg_class cc ON cc.oid = ct.conrelid
                   JOIN pg_namespace nn ON nn.oid = cc.relnamespace
                   WHERE ct.contype = 'p' AND nn.nspname = {Lit(schema)} AND cc.relname = {Lit(table)}
               ) pk ON pk.attname = a.attname
               WHERE n.nspname = {Lit(schema)} AND c.relname = {Lit(table)}
                 AND a.attnum > 0 AND NOT a.attisdropped
               ORDER BY a.attnum",
            r => new ColumnInfo(r.GetString(0), r.GetString(1), r.GetBoolean(2), Str(r, 3),
                r.GetBoolean(4), r.GetBoolean(5), Str(r, 6), r.GetInt16(7)), ct);

        var idxRows = await QueryAsync(conn,
            $@"SELECT i.relname, a.attname, ix.indisunique, ix.indisprimary
               FROM pg_index ix
               JOIN pg_class i ON i.oid = ix.indexrelid
               JOIN pg_class t ON t.oid = ix.indrelid
               JOIN pg_namespace n ON n.oid = t.relnamespace
               JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum = ANY(ix.indkey)
               WHERE n.nspname = {Lit(schema)} AND t.relname = {Lit(table)}
               ORDER BY i.relname",
            r => (Name: r.GetString(0), Col: r.GetString(1), Uniq: r.GetBoolean(2), Pri: r.GetBoolean(3)), ct);

        var indexes = idxRows.GroupBy(x => x.Name)
            .Select(g => new IndexInfo(g.Key, g.Select(x => x.Col).ToList(), g.First().Uniq, g.First().Pri))
            .ToList();

        var fkRows = await QueryAsync(conn,
            $@"SELECT con.conname, att.attname, cl2.relname, att2.attname,
                      con.confdeltype, con.confupdtype
               FROM pg_constraint con
               JOIN pg_class cl ON cl.oid = con.conrelid
               JOIN pg_namespace ns ON ns.oid = cl.relnamespace
               JOIN pg_class cl2 ON cl2.oid = con.confrelid
               JOIN LATERAL unnest(con.conkey, con.confkey) AS u(k, fk) ON true
               JOIN pg_attribute att ON att.attrelid = con.conrelid AND att.attnum = u.k
               JOIN pg_attribute att2 ON att2.attrelid = con.confrelid AND att2.attnum = u.fk
               WHERE con.contype = 'f' AND ns.nspname = {Lit(schema)} AND cl.relname = {Lit(table)}
               ORDER BY con.conname",
            r => (Name: r.GetString(0), Col: r.GetString(1), RefT: r.GetString(2),
                  RefC: r.GetString(3), Del: Str(r, 4), Upd: Str(r, 5)), ct);

        var fks = fkRows.GroupBy(x => x.Name)
            .Select(g => new ForeignKeyInfo(g.Key, g.Select(x => x.Col).ToList(), g.First().RefT,
                g.Select(x => x.RefC).ToList(), g.First().Del, g.First().Upd))
            .ToList();

        // 只查这一张表，不要列整个模式（表多的模式上很慢）
        var meta = (await QueryAsync(conn,
                       $@"SELECT CASE c.relkind WHEN 'v' THEN 'VIEW' WHEN 'm' THEN 'VIEW' ELSE 'BASE TABLE' END,
                                 c.reltuples::bigint, obj_description(c.oid)
                          FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                          WHERE n.nspname = {Lit(schema)} AND c.relname = {Lit(table)}",
                       r => new TableInfo(table, schema, r.GetString(0), r.IsDBNull(1) ? null : r.GetInt64(1), Str(r, 2)), ct)).FirstOrDefault()
                   ?? new TableInfo(table, schema, "BASE TABLE", null, null);
        return new TableDefinition(meta, cols, indexes, fks);
    }

    public override async Task<IReadOnlyList<RoutineInfo>> ListRoutinesAsync(DbConnection conn, string database, string? schema, CancellationToken ct = default)
    {
        schema ??= "public";
        return await QueryAsync(conn,
            $@"SELECT p.proname, CASE p.prokind WHEN 'p' THEN 'PROCEDURE' ELSE 'FUNCTION' END, p.oid::text
               FROM pg_proc p
               JOIN pg_namespace n ON n.oid = p.pronamespace
               WHERE n.nspname = {Lit(schema)} AND p.prokind IN ('f','p')
               ORDER BY p.proname",
            r => new RoutineInfo(r.GetString(0), schema, r.GetString(1), r.GetString(2)), ct);
    }

    public override async Task<string> GetViewDdlAsync(DbConnection conn, string database, string? schema, string view, CancellationToken ct = default)
    {
        schema ??= "public";
        var def = await ScalarAsync(conn,
            $@"SELECT pg_get_viewdef(c.oid, true)
               FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
               WHERE n.nspname = {Lit(schema)} AND c.relname = {Lit(view)}", ct);
        return def is null or DBNull ? "" : $"CREATE OR REPLACE VIEW {QualifiedName(schema, view)} AS\n{def}";
    }

    public override async Task<string> GetRoutineDdlAsync(DbConnection conn, string database, string? schema, RoutineInfo routine, CancellationToken ct = default)
    {
        if (routine.Identity is null) return "";
        var def = await ScalarAsync(conn, $"SELECT pg_get_functiondef({long.Parse(routine.Identity)}::oid)", ct);
        return def?.ToString() ?? "";
    }

    /// <summary>PG 没有内建的 SHOW CREATE TABLE，按元数据自行拼装。</summary>
    public override async Task<string> GetCreateTableDdlAsync(DbConnection conn, string database, string? schema, string table, CancellationToken ct = default)
    {
        var def = await DescribeTableAsync(conn, database, schema, table, ct);
        return DdlWriter.ComposeCreateTable(this, schema, table, def);
    }
}
