using System.Data.Common;
using Oarloom.Core.Abstractions;

namespace Oarloom.Core.Drivers;

/// <summary>
/// 达梦 DM8。语法与数据字典是 Oracle 风格（ALL_TABLES / ALL_TAB_COLUMNS 等），
/// 与 MySQL、PG 两套都不同，所以独立实现而不是继承。
/// 达梦一个实例只有一个库，靠 schema（模式，实际是用户）分隔对象，
/// 因此树上「库」这一层退化成实例名，真正的容器是 schema。
/// </summary>
public sealed class DamengDriver : DriverBase
{
    public override DbEngine Engine => DbEngine.Dameng;

    public override string BuildConnectionString(ConnectionProfile p)
    {
        var port = p.Port > 0 ? p.Port : 5236;
        var builder = new DbConnectionStringBuilder
        {
            ["Server"] = p.Host, ["Port"] = port, ["User Id"] = p.User, ["PWD"] = p.Password
        };
        foreach (var pair in p.Extra) builder[pair.Key] = pair.Value;
        return builder.ConnectionString;
    }

    public override DbConnection CreateConnection(ConnectionProfile p)
        => new Dm.DmConnection(BuildConnectionString(p));

    public override string QuoteIdentifier(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";

    /// <summary>达梦标识符默认大写存储，查数据字典前统一折成大写。</summary>
    private static string Up(string s) => s.ToUpperInvariant();

    public override async Task<IReadOnlyList<DatabaseInfo>> ListDatabasesAsync(DbConnection conn, CancellationToken ct = default)
    {
        var name = (await ScalarAsync(conn, "SELECT NAME FROM V$DATABASE", ct))?.ToString() ?? "DAMENG";
        return new[] { new DatabaseInfo(name) };
    }

    public override async Task<IReadOnlyList<SchemaInfo>> ListSchemasAsync(DbConnection conn, string database, CancellationToken ct = default)
        => await QueryAsync(conn,
            @"SELECT USERNAME FROM ALL_USERS
              WHERE USERNAME NOT IN ('SYS','SYSDBA','SYSSSO','SYSAUDITOR','SYSJOB','CTISYS')
              ORDER BY USERNAME",
            r => new SchemaInfo(r.GetString(0)), ct);

    public override async Task<IReadOnlyList<TableInfo>> ListTablesAsync(DbConnection conn, string database, string? schema, CancellationToken ct = default)
    {
        schema ??= "SYSDBA";
        var owner = Lit(Up(schema));
        return await QueryAsync(conn,
            $@"SELECT t.TABLE_NAME, 'BASE TABLE' AS KIND, t.NUM_ROWS, c.COMMENTS
               FROM ALL_TABLES t
               LEFT JOIN ALL_TAB_COMMENTS c
                 ON c.OWNER = t.OWNER AND c.TABLE_NAME = t.TABLE_NAME
               WHERE t.OWNER = {owner}
               UNION ALL
               SELECT v.VIEW_NAME, 'VIEW', NULL, NULL
               FROM ALL_VIEWS v
               WHERE v.OWNER = {owner}
               ORDER BY 2, 1",
            r => new TableInfo(r.GetString(0), schema, r.GetString(1),
                r.IsDBNull(2) ? null : Convert.ToInt64(r.GetValue(2)), Str(r, 3)), ct);
    }

    public override async Task<TableDefinition> DescribeTableAsync(DbConnection conn, string database, string? schema, string table, CancellationToken ct = default)
    {
        schema ??= "SYSDBA";
        var owner = Lit(Up(schema));
        var tbl = Lit(Up(table));

        var cols = await QueryAsync(conn,
            $@"SELECT c.COLUMN_NAME, c.DATA_TYPE, c.DATA_LENGTH, c.DATA_PRECISION, c.DATA_SCALE,
                      c.NULLABLE, c.DATA_DEFAULT, c.COLUMN_ID, cc.COMMENTS,
                      CASE WHEN pk.COLUMN_NAME IS NOT NULL THEN 1 ELSE 0 END AS IS_PK
               FROM ALL_TAB_COLUMNS c
               LEFT JOIN ALL_COL_COMMENTS cc
                 ON cc.OWNER = c.OWNER AND cc.TABLE_NAME = c.TABLE_NAME AND cc.COLUMN_NAME = c.COLUMN_NAME
               LEFT JOIN (
                   SELECT cons_col.COLUMN_NAME
                   FROM ALL_CONSTRAINTS cons
                   JOIN ALL_CONS_COLUMNS cons_col
                     ON cons_col.OWNER = cons.OWNER AND cons_col.CONSTRAINT_NAME = cons.CONSTRAINT_NAME
                   WHERE cons.CONSTRAINT_TYPE = 'P' AND cons.OWNER = {owner} AND cons.TABLE_NAME = {tbl}
               ) pk ON pk.COLUMN_NAME = c.COLUMN_NAME
               WHERE c.OWNER = {owner} AND c.TABLE_NAME = {tbl}
               ORDER BY c.COLUMN_ID",
            r => new ColumnInfo(
                Name: r.GetString(0),
                DataType: FormatType(r.GetString(1),
                    r.IsDBNull(2) ? null : Convert.ToInt32(r.GetValue(2)),
                    r.IsDBNull(3) ? null : Convert.ToInt32(r.GetValue(3)),
                    r.IsDBNull(4) ? null : Convert.ToInt32(r.GetValue(4))),
                Nullable: Str(r, 5) == "Y",
                DefaultValue: Str(r, 6),
                IsPrimaryKey: Convert.ToInt32(r.GetValue(9)) == 1,
                IsAutoIncrement: false,
                Comment: Str(r, 8),
                OrdinalPosition: Convert.ToInt32(r.GetValue(7))), ct);

        var idxRows = await QueryAsync(conn,
            $@"SELECT i.INDEX_NAME, ic.COLUMN_NAME, i.UNIQUENESS,
                      CASE WHEN cons.CONSTRAINT_TYPE = 'P' THEN 1 ELSE 0 END AS IS_PK
               FROM ALL_INDEXES i
               JOIN ALL_IND_COLUMNS ic
                 ON ic.INDEX_OWNER = i.OWNER AND ic.INDEX_NAME = i.INDEX_NAME
               LEFT JOIN ALL_CONSTRAINTS cons
                 ON cons.OWNER = i.OWNER AND cons.CONSTRAINT_NAME = i.INDEX_NAME AND cons.CONSTRAINT_TYPE = 'P'
               WHERE i.TABLE_OWNER = {owner} AND i.TABLE_NAME = {tbl}
               ORDER BY i.INDEX_NAME, ic.COLUMN_POSITION",
            r => (Name: r.GetString(0), Col: r.GetString(1),
                  Uniq: Str(r, 2) == "UNIQUE", Pri: Convert.ToInt32(r.GetValue(3)) == 1), ct);

        var indexes = idxRows.GroupBy(x => x.Name)
            .Select(g => new IndexInfo(g.Key, g.Select(x => x.Col).ToList(), g.First().Uniq, g.First().Pri))
            .ToList();

        var fkRows = await QueryAsync(conn,
            $@"SELECT c.CONSTRAINT_NAME, cc.COLUMN_NAME, rc.TABLE_NAME, rcc.COLUMN_NAME, c.DELETE_RULE
               FROM ALL_CONSTRAINTS c
               JOIN ALL_CONS_COLUMNS cc
                 ON cc.OWNER = c.OWNER AND cc.CONSTRAINT_NAME = c.CONSTRAINT_NAME
               JOIN ALL_CONSTRAINTS rc
                 ON rc.OWNER = c.R_OWNER AND rc.CONSTRAINT_NAME = c.R_CONSTRAINT_NAME
               JOIN ALL_CONS_COLUMNS rcc
                 ON rcc.OWNER = rc.OWNER AND rcc.CONSTRAINT_NAME = rc.CONSTRAINT_NAME
                    AND rcc.POSITION = cc.POSITION
               WHERE c.CONSTRAINT_TYPE = 'R' AND c.OWNER = {owner} AND c.TABLE_NAME = {tbl}
               ORDER BY c.CONSTRAINT_NAME, cc.POSITION",
            r => (Name: r.GetString(0), Col: r.GetString(1), RefT: r.GetString(2),
                  RefC: r.GetString(3), Del: Str(r, 4)), ct);

        var fks = fkRows.GroupBy(x => x.Name)
            .Select(g => new ForeignKeyInfo(g.Key, g.Select(x => x.Col).ToList(), g.First().RefT,
                g.Select(x => x.RefC).ToList(), g.First().Del, null))
            .ToList();

        // 只查这一张表，不要列整个模式（表多的模式上很慢）
        var meta = (await QueryAsync(conn,
                       $@"SELECT t.NUM_ROWS, c.COMMENTS FROM ALL_TABLES t
                          LEFT JOIN ALL_TAB_COMMENTS c ON c.OWNER = t.OWNER AND c.TABLE_NAME = t.TABLE_NAME
                          WHERE t.OWNER = {owner} AND t.TABLE_NAME = {tbl}",
                       r => new TableInfo(table, schema, "BASE TABLE", r.IsDBNull(0) ? null : Convert.ToInt64(r.GetValue(0)), Str(r, 1)), ct)).FirstOrDefault()
                   ?? new TableInfo(table, schema, "BASE TABLE", null, null);
        return new TableDefinition(meta, cols, indexes, fks);
    }

    /// <summary>把数据字典里拆开的类型/长度/精度还原成 varchar(64)、numeric(10,2) 这种可读写法。</summary>
    private static string FormatType(string type, int? len, int? precision, int? scale)
    {
        var t = type.ToUpperInvariant();
        if (t is "CHAR" or "VARCHAR" or "VARCHAR2" or "NCHAR" or "NVARCHAR2" && len > 0)
            return $"{t}({len})";
        if (t is "NUMBER" or "NUMERIC" or "DECIMAL" && precision > 0)
            return scale > 0 ? $"{t}({precision},{scale})" : $"{t}({precision})";
        return t;
    }

    public override async Task<string> GetCreateTableDdlAsync(DbConnection conn, string database, string? schema, string table, CancellationToken ct = default)
    {
        // 达梦带 Oracle 兼容的 DBMS_METADATA，拿得到就用官方输出，拿不到退回自行拼装。
        try
        {
            var ddl = await ScalarAsync(conn,
                $"SELECT DBMS_METADATA.GET_DDL('TABLE', {Lit(Up(table))}, {Lit(Up(schema ?? "SYSDBA"))})", ct);
            var text = ddl?.ToString();
            if (!string.IsNullOrWhiteSpace(text)) return text!;
        }
        catch
        {
            // 权限不足或该版本未装 DBMS_METADATA，走兜底
        }

        var def = await DescribeTableAsync(conn, database, schema, table, ct);
        return DdlWriter.ComposeCreateTable(this, schema, table, def);
    }

    public override bool SessionPerDatabase => false;

    protected override string FormatBinary(byte[] bytes) => $"0x{Convert.ToHexString(bytes)}";

    /// <summary>达梦沿用 Oracle 的冒号命名参数。</summary>
    public override string ParameterMarker(int index) => $":p{index}";
    public override string ParameterName(int index) => $"p{index}";

    public override async Task<IReadOnlyList<RoutineInfo>> ListRoutinesAsync(DbConnection conn, string database, string? schema, CancellationToken ct = default)
        => await QueryAsync(conn,
            $@"SELECT OBJECT_NAME, OBJECT_TYPE FROM ALL_OBJECTS
               WHERE OWNER = {Lit(Up(schema ?? "SYSDBA"))} AND OBJECT_TYPE IN ('FUNCTION','PROCEDURE')
               ORDER BY OBJECT_NAME",
            r => new RoutineInfo(r.GetString(0), schema, r.GetString(1), null), ct);

    public override Task<string> GetViewDdlAsync(DbConnection conn, string database, string? schema, string view, CancellationToken ct = default)
        => MetadataDdlAsync(conn, "VIEW", view, schema, ct);

    public override Task<string> GetRoutineDdlAsync(DbConnection conn, string database, string? schema, RoutineInfo routine, CancellationToken ct = default)
        => MetadataDdlAsync(conn, routine.Kind, routine.Name, schema, ct);

    private async Task<string> MetadataDdlAsync(DbConnection conn, string type, string name, string? schema, CancellationToken ct)
    {
        try
        {
            var ddl = await ScalarAsync(conn,
                $"SELECT DBMS_METADATA.GET_DDL({Lit(type)}, {Lit(name)}, {Lit(Up(schema ?? "SYSDBA"))})", ct);
            return ddl?.ToString() ?? "";
        }
        catch (Exception ex)
        {
            return $"-- 无法获取定义：{ex.Message}";
        }
    }

    /// <summary>达梦支持 SQL 标准的 OFFSET ... FETCH NEXT，比 rownum 嵌套写法清晰。</summary>
    public override string BuildBrowseQuery(string? schema, string table, string? whereClause, string? orderBy, long offset, int limit)
    {
        var target = QualifiedName(schema, table);
        var where = string.IsNullOrWhiteSpace(whereClause) ? "" : $" WHERE {whereClause}";
        var order = string.IsNullOrWhiteSpace(orderBy) ? "" : $" ORDER BY {orderBy}";
        return $"SELECT * FROM {target}{where}{order} OFFSET {offset} ROWS FETCH NEXT {limit} ROWS ONLY";
    }
}
