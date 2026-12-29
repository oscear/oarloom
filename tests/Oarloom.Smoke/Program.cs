using System.Diagnostics;
using Oarloom.Core.Abstractions;
using Oarloom.Core.Drivers;
using Oarloom.Core.Query;

// SQLite 冒烟测试：建库 -> 建表 -> 灌 5 万行 -> 走驱动读元数据 -> 走执行器查询
// 重点验证：大结果集下客户端内存是否恒定（这是本项目的核心卖点）

var dbFile = Path.Combine(Path.GetTempPath(), $"oarloom-smoke-{Guid.NewGuid():N}.db");
SqliteDriver.CreateDatabaseFile(dbFile);
var profile = new ConnectionProfile { Name = "smoke", Engine = DbEngine.Sqlite, Database = dbFile };
var drv = DriverRegistry.Get(DbEngine.Sqlite);

await using var conn = drv.CreateConnection(profile);
await conn.OpenAsync();
Console.WriteLine($"[连接] {DbEngine.Sqlite.DisplayName()} -> {dbFile}");

var exec = new QueryExecutor();

async Task Run(string sql)
{
    var o = await exec.ExecuteScriptAsync(conn, sql);
    if (!o.Success) { Console.WriteLine($"  !! {o.Error}"); Environment.Exit(1); }
}

await Run(@"
CREATE TABLE users (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  name VARCHAR(64) NOT NULL,
  email VARCHAR(128),
  age INTEGER DEFAULT 0,
  created_at TEXT
);
CREATE UNIQUE INDEX idx_users_email ON users(email);
CREATE TABLE orders (
  id INTEGER PRIMARY KEY,
  user_id INTEGER NOT NULL REFERENCES users(id),
  amount NUMERIC(10,2)
);");
Console.WriteLine("[建表] users / orders 完成");

// 灌 5 万行
var sw = Stopwatch.StartNew();
await using (var tx = await conn.BeginTransactionAsync())
{
    await using var cmd = conn.CreateCommand();
    cmd.Transaction = tx;
    cmd.CommandText = "INSERT INTO users(name,email,age,created_at) VALUES ($n,$e,$a,$c)";
    var pn = cmd.CreateParameter(); pn.ParameterName = "$n"; cmd.Parameters.Add(pn);
    var pe = cmd.CreateParameter(); pe.ParameterName = "$e"; cmd.Parameters.Add(pe);
    var pa = cmd.CreateParameter(); pa.ParameterName = "$a"; cmd.Parameters.Add(pa);
    var pc = cmd.CreateParameter(); pc.ParameterName = "$c"; cmd.Parameters.Add(pc);
    for (var i = 0; i < 50_000; i++)
    {
        pn.Value = $"用户{i}"; pe.Value = $"u{i}@test.com"; pa.Value = 18 + i % 50;
        pc.Value = DateTime.Now.ToString("s");
        await cmd.ExecuteNonQueryAsync();
    }
    await tx.CommitAsync();
}
Console.WriteLine($"[灌数] 50000 行, 耗时 {sw.ElapsedMilliseconds} ms");

// 元数据
var tables = await drv.ListTablesAsync(conn, "main", null);
Console.WriteLine($"[对象树] 表/视图 {tables.Count} 个: {string.Join(", ", tables.Select(t => $"{t.Name}({t.Kind})"))}");

var def = await drv.DescribeTableAsync(conn, "main", null, "users");
Console.WriteLine($"[表结构] users 共 {def.Columns.Count} 列, {def.Indexes.Count} 个索引");
foreach (var c in def.Columns)
    Console.WriteLine($"    {c.OrdinalPosition}. {c.Name,-12} {c.DataType,-14} " +
                      $"{(c.Nullable ? "NULL" : "NOT NULL"),-9}{(c.IsPrimaryKey ? " [PK]" : "")}");

var fkDef = await drv.DescribeTableAsync(conn, "main", null, "orders");
Console.WriteLine($"[外键] orders 外键 {fkDef.ForeignKeys.Count} 个: " +
    string.Join(", ", fkDef.ForeignKeys.Select(f => $"{string.Join(",", f.Columns)} -> {f.ReferencedTable}")));

Console.WriteLine("[DDL]");
Console.WriteLine("    " + (await drv.GetCreateTableDdlAsync(conn, "main", null, "users")).Replace("\n", "\n    "));

// 内存纪律验证：查 5 万行，看客户端内存
GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
var before = GC.GetTotalMemory(true);

sw.Restart();
var outcome = await exec.ExecuteScriptAsync(conn, "SELECT * FROM users");
var rs = outcome.ResultSets[0];

GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
var after = GC.GetTotalMemory(true);

Console.WriteLine($"[查询] SELECT * FROM users (表内 50000 行)");
Console.WriteLine($"    实际装载行数 : {rs.Rows.Count}   HasMore={rs.HasMore}");
Console.WriteLine($"    列数         : {rs.Columns.Count} -> {string.Join(", ", rs.Columns.Select(c => $"{c.Name}:{c.DbTypeName}"))}");
Console.WriteLine($"    耗时         : {sw.ElapsedMilliseconds} ms");
Console.WriteLine($"    结果集内存   : {(after - before) / 1024.0:F0} KB   (全量物化约需 {50000 * (after - before) / 1000.0 / 1024 / 1024:F0} MB)");

// 多语句 + 分号在字符串内的边界情况
var multi = await exec.ExecuteScriptAsync(conn,
    "SELECT 'a;b' AS tricky; SELECT COUNT(*) AS cnt FROM users; UPDATE users SET age = age WHERE id = 1;");
Console.WriteLine($"[多语句] 拆出 {multi.ResultSets.Count} 段: " +
    string.Join(" | ", multi.ResultSets.Select(r =>
        r.AffectedRows >= 0 ? $"影响{r.AffectedRows}行" : $"{r.Rows.Count}行 首值={r.Rows.FirstOrDefault()?[0]}")));

Console.WriteLine($"\n[进程内存] 工作集 {Process.GetCurrentProcess().WorkingSet64 / 1024 / 1024} MB");
if (rs.Rows.Count != 1000 || !rs.HasMore || !multi.Success || multi.ResultSets.Count != 3 ||
    multi.ResultSets[0].Rows[0][0]?.ToString() != "a;b" || multi.ResultSets[1].Rows[0][0]?.ToString() != "50000")
    throw new InvalidOperationException("分页或多语句结果不符合预期");

// ---- 驱动加载探针：确认五个引擎的驱动程序集都能在当前运行时实例化 ----
Console.WriteLine($"\n[驱动探针] 运行时 {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");
foreach (var eng in DriverRegistry.Supported)
{
    try
    {
        var d = DriverRegistry.Get(eng);
        // SQLite 只接受存在的文件，探针就用上面建好的那个库
        var p = new ConnectionProfile { Engine = eng, Host = "127.0.0.1", User = "u", Password = Guid.NewGuid().ToString("N"), Database = eng.IsFileBased() ? dbFile : "db" };
        if (eng == DbEngine.Kingbase && !KingbaseDriver.IsDriverAvailable)
        {
            try { using var unexpected = d.CreateConnection(p); }
            catch (InvalidOperationException ex) when (ex.Message == KingbaseDriver.MissingDriverMessage)
            {
                Console.WriteLine("    KingbaseES             OK  未安装可选驱动，提示正常");
                continue;
            }
            throw new InvalidOperationException("不应从其他路径加载可选驱动");
        }
        using var c = d.CreateConnection(p);
        var asm = c.GetType().Assembly.GetName();
        Console.WriteLine($"    {eng.DisplayName(),-22} OK  {c.GetType().Name,-20} {asm.Name} {asm.Version}");
    }
    catch (Exception ex)
    {
        Environment.ExitCode = 1;
        Console.WriteLine($"    {eng.DisplayName(),-22} 失败: {ex.GetType().Name}: {ex.Message}");
    }
}
await conn.CloseAsync();
Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
File.Delete(dbFile);
if (Environment.ExitCode == 0) Console.WriteLine("[完成] 全部通过");
