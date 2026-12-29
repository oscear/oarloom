using System.Data.Common;
using System.Text;
using Oarloom.Core.Abstractions;
using Microsoft.Data.Sqlite;

namespace Oarloom.Core.Drivers;

public sealed class SqliteDriver : DriverBase
{
    public override DbEngine Engine => DbEngine.Sqlite;

    /// <summary>
    /// 只打开已存在的文件。以前用 ReadWriteCreate，路径敲错一个字符就会悄悄新建一个空库，
    /// 树上看着连接成功却什么都没有；现在文件不存在直接报错，新建空库走 <see cref="CreateDatabaseFile"/>。
    /// 不走连接池：本地文件没有建连开销，而池里的句柄会让 Windows 上「关闭连接」之后文件仍被占用，挪不动删不掉。
    /// </summary>
    public override string BuildConnectionString(ConnectionProfile p)
    {
        var path = NormalizePath(p.Database);
        if (path.Length == 0)
            throw new InvalidOperationException("没有指定 SQLite 数据库文件。");
        if (!File.Exists(path))
            throw new FileNotFoundException($"SQLite 数据库文件不存在：{path}", path);

        // 只读介质 / 只读属性的文件按只读打开，能看不能改，总比打不开强
        var readOnly = (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0;
        return new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString();
    }

    public override DbConnection CreateConnection(ConnectionProfile p) => new SqliteConnection(BuildConnectionString(p));

    /// <summary>
    /// 把用户填的路径规整成绝对路径：去首尾空白、去成对的引号（从资源管理器「复制为路径」带过来的）、展开相对路径。
    /// 相对路径按当前工作目录展开，交给界面层决定要不要拒绝。
    /// </summary>
    public static string NormalizePath(string? raw)
    {
        var s = (raw ?? "").Trim();
        if (s.Length >= 2 && (s[0] == '"' && s[^1] == '"' || s[0] == '\'' && s[^1] == '\''))
            s = s[1..^1].Trim();
        if (s.Length == 0) return "";
        try { return Path.GetFullPath(s); }
        catch { return s; }
    }

    /// <summary>新建一个空的 SQLite 库文件。文件已存在时原样保留，不会清空。</summary>
    public static void CreateDatabaseFile(string path)
    {
        path = NormalizePath(path);
        if (path.Length == 0) throw new InvalidOperationException("没有指定 SQLite 数据库文件。");
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false
        }.ToString());
        conn.Open();
        // 空库在 SQLite 里是 0 字节文件，写个 user_version 让它成为真正的库文件，别的工具也能识别
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version = 0";
        cmd.ExecuteNonQuery();
    }

    /// <summary>库文件概况：大小、日志模式、表/视图数，供「测试连接」和信息窗格显示。</summary>
    public static async Task<(long Bytes, string JournalMode, int Tables, int Views, string Version)> DescribeFileAsync(DbConnection conn, string path, CancellationToken ct = default)
    {
        var bytes = File.Exists(path) ? new FileInfo(path).Length : 0;
        var journal = Convert.ToString(await ScalarAsync(conn, "PRAGMA journal_mode", ct)) ?? "";
        var tables = Convert.ToInt32(await ScalarAsync(conn, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'", ct));
        var views = Convert.ToInt32(await ScalarAsync(conn, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'view'", ct));
        var version = Convert.ToString(await ScalarAsync(conn, "SELECT sqlite_version()", ct)) ?? "";
        return (bytes, journal, tables, views, version);
    }

    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024:F1} MB",
        _ => $"{bytes / 1024.0 / 1024 / 1024:F2} GB"
    };

    public override string QuoteIdentifier(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";

    /// <summary>SQLite 一个文件就是一个库，固定叫 main（这也是 SQLite 自己的主库名，ATTACH 时要用）。</summary>
    public override Task<IReadOnlyList<DatabaseInfo>> ListDatabasesAsync(DbConnection conn, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<DatabaseInfo>>(new[] { new DatabaseInfo("main") });

    public override Task<IReadOnlyList<SchemaInfo>> ListSchemasAsync(DbConnection conn, string database, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<SchemaInfo>>(Array.Empty<SchemaInfo>());

    public override async Task<IReadOnlyList<TableInfo>> ListTablesAsync(DbConnection conn, string database, string? schema, CancellationToken ct = default)
        => await QueryAsync(conn,
            "SELECT name, type FROM sqlite_master WHERE type IN ('table','view') AND name NOT LIKE 'sqlite_%' ORDER BY type, name",
            r => new TableInfo(r.GetString(0), null, r.GetString(1) == "view" ? "VIEW" : "BASE TABLE", null, null), ct);

    public override async Task<TableDefinition> DescribeTableAsync(DbConnection conn, string database, string? schema, string table, CancellationToken ct = default)
    {
        var q = QuoteIdentifier(table);

        var cols = await QueryAsync(conn, $"PRAGMA table_info({q})", r => new ColumnInfo(
            Name: r.GetString(1),
            DataType: r.IsDBNull(2) ? "" : r.GetString(2),
            Nullable: r.GetInt32(3) == 0,
            DefaultValue: Str(r, 4),
            IsPrimaryKey: r.GetInt32(5) > 0,
            IsAutoIncrement: false,
            Comment: null,
            OrdinalPosition: r.GetInt32(0) + 1), ct);

        // 单列 INTEGER PRIMARY KEY 就是 rowid 的别名，插入不给值会自动编号；
        // 不管有没有写 AUTOINCREMENT，对用户来说都是「自增列」，编辑时可以留空
        var pks = cols.Where(c => c.IsPrimaryKey).ToList();
        if (pks.Count == 1 && string.Equals(pks[0].DataType.Trim(), "INTEGER", StringComparison.OrdinalIgnoreCase))
            cols = cols.Select(c => c.IsPrimaryKey ? c with { IsAutoIncrement = true } : c).ToList();

        var indexes = new List<IndexInfo>();
        var idxRows = await QueryAsync(conn, $"PRAGMA index_list({q})",
            r => (Name: r.GetString(1), Unique: r.GetInt32(2) == 1, Origin: Str(r, 3) ?? ""), ct);
        foreach (var ix in idxRows)
        {
            var idxCols = await QueryAsync(conn, $"PRAGMA index_info({QuoteIdentifier(ix.Name)})", r => r.GetString(2), ct);
            indexes.Add(new IndexInfo(ix.Name, idxCols, ix.Unique, ix.Origin == "pk"));
        }

        var fks = await QueryAsync(conn, $"PRAGMA foreign_key_list({q})",
            r => new ForeignKeyInfo(
                Name: $"fk_{r.GetInt32(0)}",
                Columns: new[] { r.GetString(3) },
                ReferencedTable: r.GetString(2),
                ReferencedColumns: new[] { Str(r, 4) ?? "" },
                OnDelete: Str(r, 6),
                OnUpdate: Str(r, 5)), ct);

        var info = new TableInfo(table, null, "BASE TABLE", null, null);
        return new TableDefinition(info, cols, indexes, fks);
    }

    public override bool SessionPerDatabase => false;

    public override Task<string> GetViewDdlAsync(DbConnection conn, string database, string? schema, string view, CancellationToken ct = default)
        => GetCreateTableDdlAsync(conn, database, schema, view, ct);

    /// <summary>SQLite 没有 TRUNCATE，等价写法就是不带条件的 DELETE。</summary>
    public override string BuildTruncateTable(string? schema, string table) => BuildEmptyTable(schema, table);

    public override async Task<string> GetCreateTableDdlAsync(DbConnection conn, string database, string? schema, string table, CancellationToken ct = default)
    {
        var ddl = await ScalarAsync(conn, $"SELECT sql FROM sqlite_master WHERE name = {Lit(table)}", ct);
        var sb = new StringBuilder(ddl?.ToString() ?? "");
        if (sb.Length > 0) sb.Append(';');
        return sb.ToString();
    }
}
