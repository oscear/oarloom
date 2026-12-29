using Oarloom.Core.Abstractions;
using Oarloom.Core.Drivers;
using Oarloom.Core.Query;
using Oarloom.Core.Import;
using Oarloom.Core.Export;
using Oarloom.Core.Design;

// 核心层纯函数检查：脚本拆分、复制为语句、注释切换、SQL 美化等。不需要数据库。
var failures = 0;
void Check(string name, bool ok, string detail = "")
{
    Console.WriteLine($"{(ok ? "  ok " : "  !! ")} {name}{(ok || detail.Length == 0 ? "" : " —— " + detail)}");
    if (!ok) failures++;
}
string Show(IEnumerable<string> xs) => string.Join(" ‖ ", xs.Select(x => x.Replace("\n", "⏎")));
void Split(string name, string script, SqlDialect d, params string[] expected)
{
    var got = SqlScriptReader.Split(script, d).Select(s => s.Text).ToList();
    Check(name, got.SequenceEqual(expected), $"得到 {Show(got)}");
}

Console.WriteLine("[脚本拆分]");
var my = SqlDialect.For(DbEngine.MySql);
var pg = SqlDialect.For(DbEngine.PostgreSql);
var dm = SqlDialect.For(DbEngine.Dameng);
var lite = SqlDialect.For(DbEngine.Sqlite);
Split("基本", "select 1; select 2;\n\n select 3", my, "select 1", "select 2", "select 3");
Split("引号里的分号", "insert into t values('a;b', \"c;d\", `e;f`); select 2", my, "insert into t values('a;b', \"c;d\", `e;f`)", "select 2");
Split("MySQL 反斜杠转义", @"select 'it\'s;x'; select 2", my, @"select 'it\'s;x'", "select 2");
Split("PG 反斜杠不转义", @"select 'C:\'; select 2", pg, @"select 'C:\'", "select 2");
Split("注释", "-- a;b\nselect 1; /* x; */ select 2; # c;d\nselect 3", my, "-- a;b\nselect 1", "/* x; */ select 2", "# c;d\nselect 3");
Split("只有注释不算语句", "select 1; -- 结尾注释\n", my, "select 1");
Split("DELIMITER", "DELIMITER $$\nCREATE PROCEDURE p() BEGIN SELECT 1; SELECT 2; END$$\nDELIMITER ;\nSELECT 3;", my,
    "CREATE PROCEDURE p() BEGIN SELECT 1; SELECT 2; END", "SELECT 3");
Split("DELIMITER //", "delimiter //\ncreate trigger t before insert on x for each row begin set new.a=1; end//\ndelimiter ;\nselect 1", my,
    "create trigger t before insert on x for each row begin set new.a=1; end", "select 1");
Split("MySQL 无 DELIMITER 的过程", "CREATE PROCEDURE p() BEGIN IF 1 THEN SELECT 1; END IF; WHILE 0 DO SELECT 2; END WHILE; SELECT CASE WHEN 1 THEN 2 END; END; SELECT 9;", my,
    "CREATE PROCEDURE p() BEGIN IF 1 THEN SELECT 1; END IF; WHILE 0 DO SELECT 2; END WHILE; SELECT CASE WHEN 1 THEN 2 END; END", "SELECT 9");
Split("MySQL DEFINER 触发器单语句", "CREATE DEFINER=`root`@`%` TRIGGER t BEFORE INSERT ON x FOR EACH ROW SET NEW.a = 1; SELECT 1", my,
    "CREATE DEFINER=`root`@`%` TRIGGER t BEFORE INSERT ON x FOR EACH ROW SET NEW.a = 1", "SELECT 1");
Split("BEGIN 事务不是过程体", "BEGIN; UPDATE t SET a=1; COMMIT;", my, "BEGIN", "UPDATE t SET a=1", "COMMIT");
Split("PG $$", "CREATE FUNCTION f() RETURNS int AS $$ BEGIN RETURN 1; END; $$ LANGUAGE plpgsql; SELECT f();", pg,
    "CREATE FUNCTION f() RETURNS int AS $$ BEGIN RETURN 1; END; $$ LANGUAGE plpgsql", "SELECT f()");
Split("PG $tag$", "DO $body$ BEGIN PERFORM 1; END $body$; select $1", pg, "DO $body$ BEGIN PERFORM 1; END $body$", "select $1");
Split("SQLite 触发器", "CREATE TRIGGER tr AFTER INSERT ON a BEGIN UPDATE b SET x = CASE WHEN 1 THEN 2 END; INSERT INTO c VALUES(1); END; SELECT 1;", lite,
    "CREATE TRIGGER tr AFTER INSERT ON a BEGIN UPDATE b SET x = CASE WHEN 1 THEN 2 END; INSERT INTO c VALUES(1); END", "SELECT 1");
Split("达梦过程 + /", "CREATE OR REPLACE PROCEDURE p AS v INT; BEGIN v := 1; SELECT v; END;\n/\nSELECT 1 FROM DUAL;", dm,
    "CREATE OR REPLACE PROCEDURE p AS v INT; BEGIN v := 1; SELECT v; END;", "SELECT 1 FROM DUAL");
Split("表名像关键字", "CREATE TABLE type (id INT); CREATE TABLE trigger_log (a INT); SELECT 1;", dm, "CREATE TABLE type (id INT)", "CREATE TABLE trigger_log (a INT)", "SELECT 1");
Split("达梦匿名块", "DECLARE a INT; BEGIN a := 1; END;\nselect 2;", dm, "DECLARE a INT; BEGIN a := 1; END;", "select 2");

var stmts = SqlScriptReader.Split("select 1;\n\n  select 2 ;\nselect 3", my);
Check("位置与行号", stmts.Count == 3 && stmts[1].Start == 13 && stmts[1].End == 22 && stmts[1].Line == 3 && stmts[2].Line == 4,
    string.Join(", ", stmts.Select(s => $"{s.Start}-{s.End}@{s.Line}")));

// 大脚本跨越缓冲区边界
var big = string.Concat(Enumerable.Range(0, 20000).Select(i => $"INSERT INTO t VALUES ({i}, 'a;''b\\\\', 'x;y');\n"));
var bigCount = 0; var bigOk = true;
using (var r = new SqlScriptReader(new StringReader(big), my))
    while (r.Next() is { } s) { if (!s.Text.EndsWith("'x;y')")) bigOk = false; bigCount++; }
Check("跨缓冲区 2 万条", bigCount == 20000 && bigOk, $"{bigCount}");

Console.WriteLine("[复制为语句]");
var mysql = DriverRegistry.Get(DbEngine.MySql);
var ins = StatementGenerator.BuildInserts(mysql, null, "users", new[] { "id", "name", "note" },
    new[] { new object?[] { 1, "O'Brien", null }, new object?[] { new StatementGenerator.SqlText("2"), new StatementGenerator.SqlText("x\\y"), null } },
    new[] { true, false, false });
Check("INSERT", ins == "INSERT INTO `users` (`id`, `name`, `note`) VALUES (1, 'O''Brien', NULL);\nINSERT INTO `users` (`id`, `name`, `note`) VALUES (2, 'x\\\\y', NULL);\n", ins);
var upd = StatementGenerator.BuildUpdates(DriverRegistry.Get(DbEngine.PostgreSql), "public", "users", new[] { "name" }, new[] { "id", "k" },
    new[] { (new object?[] { "a" }, new object?[] { 5, null }) });
Check("UPDATE", upd == "UPDATE \"public\".\"users\" SET \"name\" = 'a' WHERE \"id\" = 5 AND \"k\" IS NULL;\n", upd);
var tsv = StatementGenerator.BuildTabSeparated(new[] { "a", "b" }, new[] { new[] { "1", "x\ty" }, new[] { "say \"hi\"\nok", null } });
var back = StatementGenerator.ParseTabSeparated(tsv);
Check("制表符往返", back.Count == 3 && back[1][1] == "x\ty" && back[2][0] == "say \"hi\"\nok" && back[2][1] == "", Show(back.Select(r => string.Join("|", r))));

Console.WriteLine("[注释切换]");
Check("加注释", SqlCommenter.ToggleLineComments("  select 1\n\n    from t") == "  -- select 1\n\n  --   from t");
Check("去注释", SqlCommenter.ToggleLineComments("  -- select 1\n\n  --   from t") == "  select 1\n\n    from t");
Check("部分已注释则全加", SqlCommenter.ToggleLineComments("-- a\nb") == "-- -- a\n-- b");

Console.WriteLine("[美化 SQL]");
void Fmt(string name, string input, string expected, DbEngine engine = DbEngine.MySql)
{
    var f = new SqlFormatter(SqlDialect.For(engine));
    var got = f.Format(input);
    var again = f.Format(got);
    Check(name, got == expected, "\n" + got);
    Check(name + "（幂等）", again == got, "\n" + again);
}
Fmt("简单查询", "select id, name from users u where age > 30 and name like '张%' order by id desc limit 10",
"""
SELECT
    id,
    name
FROM
    users u
WHERE
    age > 30
    AND name LIKE '张%'
ORDER BY
    id DESC
LIMIT
    10
""");
Fmt("JOIN 与子查询、IN 列表、函数", "SELECT u.id, count(*) AS cnt, coalesce(max(o.amount), 0) FROM users u LEFT JOIN orders o ON o.user_id = u.id AND o.status = 'paid' WHERE u.id IN (1, 2, 3) AND u.id IN (SELECT user_id FROM vip) GROUP BY u.id HAVING count(*) > 1",
"""
SELECT
    u.id,
    count(*) AS cnt,
    coalesce(max(o.amount), 0)
FROM
    users u
    LEFT JOIN orders o ON o.user_id = u.id
    AND o.status = 'paid'
WHERE
    u.id IN (1, 2, 3)
    AND u.id IN (
        SELECT
            user_id
        FROM
            vip
    )
GROUP BY
    u.id
HAVING
    count(*) > 1
""");
Fmt("INSERT / UPDATE / DELETE", "insert into t (a, b) values (1, 'x'), (-2, 'y'); update t set a = a + 1, b = 'z' where id = 5; delete from t where a between 1 and 3 or b is not null;",
"""
INSERT INTO
    t (a, b)
VALUES
    (1, 'x'),
    (-2, 'y');

UPDATE
    t
SET
    a = a + 1,
    b = 'z'
WHERE
    id = 5;

DELETE FROM
    t
WHERE
    a BETWEEN 1 AND 3
    OR b IS NOT NULL;
""");
Fmt("CASE 与 UNION", "select case when a = 1 then 'x' else 'y' end as k from t union all select 'z' from dual",
"""
SELECT
    CASE
        WHEN a = 1 THEN 'x'
        ELSE 'y'
    END AS k
FROM
    t
UNION ALL
SELECT
    'z'
FROM
    dual
""");
Fmt("注释保留", "-- 头部注释\nselect 1; -- 行尾\n/* 块 */ select 2 from t -- 条件\nwhere x = 1;\n-- 结尾",
"""
-- 头部注释
SELECT
    1; -- 行尾

/* 块 */
SELECT
    2
FROM
    t -- 条件
WHERE
    x = 1;
-- 结尾
""");
Fmt("PG 类型转换与 $$", "select a::text, now() - interval '1 day' from t; create function f() returns int as $$ select 1; $$ language sql;",
"""
SELECT
    a::text,
    now() - INTERVAL '1 day'
FROM
    t;

CREATE FUNCTION f() RETURNS int AS $$ select 1; $$ LANGUAGE SQL;
""", DbEngine.PostgreSql);
Fmt("存储过程只改大写", "DELIMITER $$\ncreate procedure p()\nbegin\n  select 1;\nend$$\nDELIMITER ;",
"""
DELIMITER $$
CREATE PROCEDURE p()
BEGIN
  SELECT 1;
END$$
DELIMITER ;
""");
Fmt("建表", "create table t (id int not null auto_increment, name varchar(20) default 'a', primary key (id)) engine=InnoDB",
"""
CREATE TABLE t (
    id int NOT NULL AUTO_INCREMENT,
    name varchar(20) DEFAULT 'a',
    PRIMARY KEY (id)
) ENGINE = InnoDB
""");
Fmt("窗口函数不展开", "select row_number() over (partition by a order by b) rn from t",
"""
SELECT
    row_number() OVER (PARTITION BY a ORDER BY b) rn
FROM
    t
""");

Fmt("WITH、EXISTS、LIMIT 偏移、负数", "with c as (select id from t where a = -1) select t.*, a-b, -1 from t where not exists (select 1 from c where c.id = t.id) limit 10, 20",
"""
WITH
    c AS (
        SELECT
            id
        FROM
            t
        WHERE
            a = -1
    )
SELECT
    t.*,
    a - b,
    -1
FROM
    t
WHERE
    NOT EXISTS (
        SELECT
            1
        FROM
            c
        WHERE
            c.id = t.id
    )
LIMIT
    10, 20
""");

Console.WriteLine("[补全上下文]");
void Ctx(string name, string textWithCaret, CompletionKind kind, string prefix = "", string? qualifier = null, string? tables = null, DbEngine engine = DbEngine.MySql)
{
    var caret = textWithCaret.IndexOf('|');
    var text = textWithCaret.Remove(caret, 1);
    var c = SqlCompletionAnalyzer.Analyze(text, caret, SqlDialect.For(engine));
    var t = string.Join(",", c.Tables.Select(x => (x.Schema is null ? "" : x.Schema + ".") + x.Name + (x.Alias is null ? "" : " " + x.Alias)));
    Check(name, c.Kind == kind && c.Prefix == prefix && c.Qualifier == qualifier && (tables is null || t == tables) && c.PrefixStart == caret - prefix.Length,
        $"{c.Kind} 前缀「{c.Prefix}」限定「{c.Qualifier}」表「{t}」");
}
Ctx("语句开头", "sel|", CompletionKind.Keywords, "sel");
Ctx("FROM 后", "select * from us|", CompletionKind.Tables, "us");
Ctx("FROM 逗号后", "select * from users u, |", CompletionKind.Tables, "", tables: "users u");
Ctx("JOIN 后", "select * from users u left join |", CompletionKind.Tables);
Ctx("正在写别名不弹", "select * from users |", CompletionKind.None);
Ctx("别名点", "select u.| from users u join orders as o on o.user_id = u.id", CompletionKind.Qualified, "", "u", "users u,orders o");
Ctx("别名点带前缀", "select * from shop.users x where x.na|", CompletionKind.Qualified, "na", "x", "shop.users x");
Ctx("WHERE 里", "select * from users where a|", CompletionKind.General, "a", tables: "users");
Ctx("UPDATE SET", "update users set na|", CompletionKind.General, "na", tables: "users");
Ctx("INSERT 列", "insert into users (id, |) values (1, 2)", CompletionKind.InsertColumns, "", "users");
Ctx("INSERT VALUES 里不给列", "insert into users (id) values (|", CompletionKind.General);
Ctx("字符串里不弹", "select * from t where a = 'ab|c'", CompletionKind.None);
Ctx("注释里不弹", "select 1 -- fr|\n", CompletionKind.None);
Ctx("多条语句只看当前条", "select * from a;\nselect * from b where |", CompletionKind.General, tables: "b");
Ctx("ORDER BY DESC 后不是表", "select * from t order by id desc, |", CompletionKind.General);
Ctx("引号标识符", "select * from `order items` oi where oi.|", CompletionKind.Qualified, "", "oi", "order items oi");
Ctx("子查询内外", "select * from (select id from inner_t) d join outer_t o on o.id = d.id where o.|", CompletionKind.Qualified, "", "o", "inner_t,outer_t o");

Console.WriteLine("[CSV / Excel 读取]");
var csvRows = CsvRecordSource.Parse(new StringReader("id,name,note\r\n1,\"张,三\",\"说\"\"你好\"\"\n第二行\"\n\n2,,\"\"\n3,李四"), ',', '"').ToList();
Check("CSV 引号内逗号 / 换行 / 转义、空字段与空串、跳过空行", csvRows.Count == 4 && csvRows[1][1] == "张,三" && csvRows[1][2] == "说\"你好\"\n第二行"
    && csvRows[2][1] is null && csvRows[2][2] == "" && csvRows[3].Length == 2 && csvRows[3][1] == "李四", Show(csvRows.Select(r => string.Join("|", r.Select(v => v ?? "∅")))));
var tabRows = CsvRecordSource.Parse(new StringReader("a\tb\n'x\ty'\tz"), '\t', '\'').ToList();
Check("制表符分隔 + 单引号限定符", tabRows.Count == 2 && tabRows[1][0] == "x\ty" && tabRows[1][1] == "z");

var tmpDir = Path.Combine(Path.GetTempPath(), "oarloom-corechecks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tmpDir);
var gbkCsv = Path.Combine(tmpDir, "gbk.csv");
File.WriteAllText(gbkCsv, "编号,名称\n1,中文名称\n", TextEncodings.Get("GBK"));
var gbkSource = new CsvRecordSource(gbkCsv, new CsvOptions());
var gbkRows = gbkSource.ReadRows(gbkSource.Sheets[0]).ToList();
Check("GBK 编码 CSV 自动识别", gbkRows.Count == 2 && gbkRows[0][1] == "名称" && gbkRows[1][1] == "中文名称" && gbkSource.DetectedEncoding == "GBK", gbkSource.DetectedEncoding ?? "");

var xlsx = Path.Combine(tmpDir, "t.xlsx");
await using (var fs = File.Create(xlsx))
await using (var w = new XlsxWriter(fs, new ExportOptions(), "用户"))
{
    await w.BeginAsync(new[] { new ResultColumn("id", "int", typeof(int), null), new ResultColumn("name", "text", typeof(string), null), new ResultColumn("amount", "decimal", typeof(decimal), null) });
    await w.WriteRowAsync(new object?[] { 1, "张三", 12.5m });
    await w.WriteRowAsync(new object?[] { 2, null, 0.1m });
    await w.EndAsync();
}
using (var xs = new XlsxRecordSource(xlsx))
{
    var xr = xs.ReadRows(xs.Sheets[0]).ToList();
    Check("读回导出的 xlsx（工作表名、空单元格、数字原文）", xs.Sheets.SequenceEqual(new[] { "用户" }) && xr.Count == 3 && xr[0][1] == "name" && xr[1][1] == "张三"
        && xr[1][2] == "12.5" && xr[2][1] is null && xr[2][2] == "0.1", Show(xr.Select(r => string.Join("|", r.Select(v => v ?? "∅")))));
}
Check("日期格式判断", XlsxRecordSource.IsDateFormat("yyyy/m/d h:mm") && XlsxRecordSource.IsDateFormat("[$-804]yyyy\"年\"m\"月\"") && !XlsxRecordSource.IsDateFormat("0.00_);[Red](0.00)") && !XlsxRecordSource.IsDateFormat("#,##0"));

Console.WriteLine("[类型推断]");
Check("整数", DataImporter.InferType(DbEngine.MySql, new[] { "1", "-20", null, "" }) == "int");
Check("大整数", DataImporter.InferType(DbEngine.PostgreSql, new[] { "1", "9999999999" }) == "bigint");
Check("0 开头按字符串", DataImporter.InferType(DbEngine.MySql, new[] { "00123", "1" }) == "varchar(50)");
Check("身份证号按字符串", DataImporter.InferType(DbEngine.MySql, new[] { "110101199001011234" }) == "int" == false);
Check("小数", DataImporter.InferType(DbEngine.MySql, new[] { "12.5", "3", "-0.125" }) == "decimal(7,3)", DataImporter.InferType(DbEngine.MySql, new[] { "12.5", "3", "-0.125" }));
Check("日期时间", DataImporter.InferType(DbEngine.PostgreSql, new[] { "2026-01-02 03:04:05", "2026-1-2" }) == "timestamp");
Check("长文本", DataImporter.InferType(DbEngine.MySql, new[] { new string('x', 300) }) == "varchar(500)");

Console.WriteLine("[SQLite：导入 / 复制表 / 库内查找]");
var liteFile = Path.Combine(tmpDir, "import.db");
SqliteDriver.CreateDatabaseFile(liteFile);
var liteProfile = new ConnectionProfile { Engine = DbEngine.Sqlite, Database = liteFile };
var liteDrv = DriverRegistry.Get(DbEngine.Sqlite);
await using (var conn = liteDrv.CreateConnection(liteProfile))
{
    await conn.OpenAsync();
    async Task Exec(string sql) { await using var c = conn.CreateCommand(); c.CommandText = sql; await c.ExecuteNonQueryAsync(); }
    async Task<string> Q(string sql) { await using var c = conn.CreateCommand(); c.CommandText = sql; return Convert.ToString(await c.ExecuteScalarAsync()) ?? ""; }
    await Exec("CREATE TABLE people (id INTEGER PRIMARY KEY, name TEXT NOT NULL, age INTEGER, note TEXT); CREATE INDEX ix_people_name ON people(name); INSERT INTO people VALUES (1,'老王',50,NULL),(2,'小李',20,'x');");
    var def = await liteDrv.DescribeTableAsync(conn, "main", null, "people");
    var map = new[] { new ImportColumnMap(0, "id"), new ImportColumnMap(1, "name"), new ImportColumnMap(2, "age") };
    IEnumerable<(long, string?[])> Rows(params string?[][] rows) => rows.Select((r, i) => ((long)i + 2, r));

    var st = await DataImporter.ImportAsync(liteDrv, conn, null, "people", def, Rows(["2", "小李改", "21"], ["3", "新人", ""]), map,
        new ImportOptions { Mode = ImportMode.AppendUpdate, KeyColumns = ["id"] });
    Check("追加或更新", st.Updated == 1 && st.Inserted == 1 && await Q("SELECT name || '/' || age FROM people WHERE id = 2") == "小李改/21"
        && await Q("SELECT COALESCE(age, 'NULL') FROM people WHERE id = 3") == "NULL", st.ToString());
    st = await DataImporter.ImportAsync(liteDrv, conn, null, "people", def, Rows(["3", "不该改", "1"], ["4", "第四", "40"]), map,
        new ImportOptions { Mode = ImportMode.AppendSkip, KeyColumns = ["id"] });
    Check("追加不更新", st.Skipped == 1 && st.Inserted == 1 && await Q("SELECT name FROM people WHERE id = 3") == "新人", st.ToString());
    st = await DataImporter.ImportAsync(liteDrv, conn, null, "people", def, Rows(["4", "第四改", "41"], ["9", "不存在", "1"]), map,
        new ImportOptions { Mode = ImportMode.Update, KeyColumns = ["id"] });
    Check("更新", st.Updated == 1 && st.Skipped == 1 && await Q("SELECT COUNT(*) FROM people") == "4", st.ToString());
    st = await DataImporter.ImportAsync(liteDrv, conn, null, "people", def, Rows(["1", null, null]), [new ImportColumnMap(0, "id")],
        new ImportOptions { Mode = ImportMode.Delete, KeyColumns = ["id"] });
    Check("删除", st.Deleted == 1 && await Q("SELECT COUNT(*) FROM people WHERE id = 1") == "0", st.ToString());
    var messages = new List<string>();
    st = await DataImporter.ImportAsync(liteDrv, conn, null, "people", def, Rows(["10", "甲", "1"], ["11", null, "1"], ["12", "丙", "1"]), map,
        new ImportOptions { Mode = ImportMode.Append, ContinueOnError = true }, (_, m) => { if (m is not null) messages.Add(m); });
    Check("出错继续：NOT NULL 违反的那行跳过", st.Inserted == 2 && st.Errors == 1 && messages.Any(m => m.StartsWith("第 3 行")) && await Q("SELECT COUNT(*) FROM people WHERE id IN (10,12)") == "2", string.Join("；", messages));
    try
    {
        await DataImporter.ImportAsync(liteDrv, conn, null, "people", def, Rows(["20", "a", "1"], ["21", null, "1"]), map, new ImportOptions { Mode = ImportMode.Append });
        Check("出错停止", false, "没有抛出异常");
    }
    catch (ImportStoppedException)
    {
        Check("出错停止并回滚本批", await Q("SELECT COUNT(*) FROM people WHERE id = 20") == "0");
    }
    st = await DataImporter.ImportAsync(liteDrv, conn, null, "people", def, Rows(["100", "唯一", "1"]), map, new ImportOptions { Mode = ImportMode.Copy });
    Check("复制（清空后导入）", st.Inserted == 1 && await Q("SELECT COUNT(*) FROM people") == "1");

    var created = DataImporter.BuildCreateTable(liteDrv, null, "imported", new[] { ("编号", "INTEGER"), ("名称", "TEXT") }, new[] { "编号" });
    await Exec(created);
    Check("按推断结果新建表", await Q("SELECT COUNT(*) FROM sqlite_master WHERE name = 'imported'") == "1", created);

    var copied = await TableCopier.CopyAsync(liteDrv, conn, "main", null, "people", "people_copy1", withData: true);
    Check("复制表（结构和数据，含索引）", await Q("SELECT COUNT(*) FROM people_copy1") == "1"
        && await Q("SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND tbl_name='people_copy1' AND name='people_copy1_ix_people_name'") == "1", string.Join("；", copied));
    await TableCopier.CopyAsync(liteDrv, conn, "main", null, "people", "people_copy2", withData: false);
    Check("复制表（仅结构）", await Q("SELECT COUNT(*) FROM people_copy2") == "0");

    var tables = await liteDrv.ListTablesAsync(conn, "main", null);
    var hit = await DatabaseSearcher.SearchTableAsync(liteDrv, conn, "main", null, tables.First(t => t.Name == "people"), new DatabaseSearchOptions { Text = "唯" });
    Check("在数据库中查找数据", hit is { Count: 1 } && hit.Where!.Contains("LIKE"), hit?.Where ?? "无");
    var noHit = await DatabaseSearcher.SearchTableAsync(liteDrv, conn, "main", null, tables.First(t => t.Name == "people"), new DatabaseSearchOptions { Text = "10%" });
    Check("查找内容里的 % 按字面匹配", noHit is null);
    var structure = await DatabaseSearcher.SearchStructureAsync(liteDrv, conn, "main", null, tables, new DatabaseSearchOptions { Text = "AGE", SearchData = false });
    Check("在数据库中查找结构（字段名，不区分大小写）", structure.Count(h => h.Kind == "字段") == 3, string.Join("；", structure.Select(h => h.Table + ":" + h.Detail)));
}
Console.WriteLine("[SQLite：文件路径与打开模式]");
{
    var quoted = "  \"" + liteFile + "\"  ";
    Check("路径去引号去空白", SqliteDriver.NormalizePath(quoted) == liteFile, SqliteDriver.NormalizePath(quoted));
    Check("空路径归一为空串", SqliteDriver.NormalizePath("  ") == "");
    Check("相对路径展开为绝对路径", Path.IsPathRooted(SqliteDriver.NormalizePath("x.db")));
    var missing = Path.Combine(tmpDir, "not-here.db");
    var threw = false;
    try { liteDrv.CreateConnection(new ConnectionProfile { Engine = DbEngine.Sqlite, Database = missing }); }
    catch (FileNotFoundException) { threw = true; }
    Check("文件不存在时拒绝打开，不再悄悄新建空库", threw && !File.Exists(missing));
    var cs = liteDrv.BuildConnectionString(liteProfile);
    Check("已有文件按读写打开、不进连接池", cs.Contains("Mode=ReadWrite") && !cs.Contains("ReadWriteCreate") && cs.Contains("Pooling=False"), cs);
    var fresh = Path.Combine(tmpDir, "fresh.db");
    SqliteDriver.CreateDatabaseFile(fresh);
    await using (var c2 = liteDrv.CreateConnection(new ConnectionProfile { Engine = DbEngine.Sqlite, Database = fresh }))
    {
        await c2.OpenAsync();
        var f = await SqliteDriver.DescribeFileAsync(c2, fresh);
        Check("新建空库可打开，0 张表", File.Exists(fresh) && f.Tables == 0 && f.Version.Length > 0, $"{f.Bytes}B {f.Tables}表 v{f.Version}");
    }
    SqliteDriver.CreateDatabaseFile(liteFile);
    await using (var c3 = liteDrv.CreateConnection(liteProfile))
    {
        await c3.OpenAsync();
        var f = await SqliteDriver.DescribeFileAsync(c3, liteFile);
        Check("对已有文件再次「新建」不会清空", f.Tables >= 1, $"{f.Tables} 表");
        var def = await liteDrv.DescribeTableAsync(c3, "main", null, "people");
        Check("INTEGER PRIMARY KEY 识别为自增列", def.Columns.Single(c => c.Name == "id").IsAutoIncrement);
    }
    File.SetAttributes(fresh, File.GetAttributes(fresh) | FileAttributes.ReadOnly);
    var roCs = liteDrv.BuildConnectionString(new ConnectionProfile { Engine = DbEngine.Sqlite, Database = fresh });
    Check("只读文件按只读打开", roCs.Contains("Mode=ReadOnly"), roCs);
    File.SetAttributes(fresh, File.GetAttributes(fresh) & ~FileAttributes.ReadOnly);
}
Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
try { Directory.Delete(tmpDir, true); } catch { }

Console.WriteLine(failures == 0 ? "全部通过" : $"失败 {failures} 项");
return failures == 0 ? 0 : 1;
