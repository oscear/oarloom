using System.Data.Common;
using System.Text.RegularExpressions;
using Oarloom.Core.Abstractions;

namespace Oarloom.Core.Design;

/// <summary>
/// MySQL 表设计器。
/// 要点（参考 HeidiSQL TTableColumn.SQLCode、Beekeeper MysqlChangeBuilder）：
///   - CHANGE / MODIFY 会整列重写，没写的属性（注释、默认值、字符集、ON UPDATE、自增）会丢，所以永远输出完整定义；
///   - 字符集 / 排序规则只能用在字符类型上，改成数值类型时必须去掉；
///   - 删外键和加外键不能在同一条 ALTER 里（error 121），删外键单独先执行；
///   - 字段位置用 FIRST / AFTER 表达，只对新增和真正挪了位置的字段输出；
///   - MySQL 的 DDL 会隐式提交，不能回滚，所以尽量合并成一条 ALTER。
/// </summary>
public sealed class MySqlTableDesigner(IDbDriver driver) : TableDesigner(driver)
{
    public override IReadOnlyList<DataTypeSpec> DataTypes => DataTypeCatalog.MySql;

    public override DesignerFeatures Features { get; } = new(
        Unsigned: true, Charset: true, OnUpdate: true, Comments: true, TableOptions: true, ReorderColumns: true,
        Checks: true, IndexComment: true, IndexPrefix: true,
        IndexKinds: new[] { IndexKind.Normal, IndexKind.Unique, IndexKind.Fulltext },
        IndexMethods: new[] { "", "BTREE", "HASH" },
        ForeignKeyActions: new[] { "", "RESTRICT", "CASCADE", "SET NULL", "NO ACTION" });

    public override TableDesign NewTable(string database, string? schema) =>
        new() { Database = database, Schema = null, Engine = "InnoDB" };

    public override ColumnDesign NewColumn() => new() { Type = "varchar", Length = "255" };

    /// <summary>字段没指定字符集 / 排序规则时沿用表的默认值，读回来会是具体值，不算修改。</summary>
    protected override bool SameDefinition(ColumnDesign a, ColumnDesign b)
    {
        var bb = b.Clone();
        if (bb.Charset.Trim().Length == 0) bb.Charset = a.Charset;
        if (bb.Collation.Trim().Length == 0) bb.Collation = a.Collation;
        return base.SameDefinition(a, bb);
    }

    private static readonly HashSet<string> CharsetTypes = new(StringComparer.OrdinalIgnoreCase)
        { "char", "varchar", "tinytext", "text", "mediumtext", "longtext", "enum", "set" };

    // ================= 读取 =================

    public override async Task<TableDesign> LoadAsync(DbConnection conn, string database, string? schema, string table, CancellationToken ct = default)
    {
        var t = new TableDesign { Database = database, OriginalName = table, Name = table };
        var target = $"{Q(database)}.{Q(table)}";

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"SHOW FULL COLUMNS FROM {target}";
            await using var r = await cmd.ExecuteReaderAsync(ct);
            string? S(string col) => r.IsDBNull(r.GetOrdinal(col)) ? null : Convert.ToString(r.GetValue(r.GetOrdinal(col)));
            while (await r.ReadAsync(ct))
            {
                var (type, len, scale, rest) = ParseType(S("Type")!);
                var extra = S("Extra") ?? "";
                var collation = S("Collation") ?? "";
                var c = new ColumnDesign
                {
                    Name = S("Field")!, Type = type.ToLowerInvariant(), Length = len, Scale = scale,
                    Unsigned = rest.Contains("unsigned", StringComparison.OrdinalIgnoreCase),
                    Zerofill = rest.Contains("zerofill", StringComparison.OrdinalIgnoreCase),
                    NotNull = S("Null") == "NO",
                    AutoIncrement = extra.Contains("auto_increment", StringComparison.OrdinalIgnoreCase),
                    OnUpdateCurrentTimestamp = extra.Contains("on update", StringComparison.OrdinalIgnoreCase),
                    Collation = collation,
                    Charset = collation.Length > 0 ? collation.Split('_')[0] : "",
                    Comment = S("Comment") ?? ""
                };
                c.OriginalName = c.Name;
                if (S("Key") == "PRI") t.PrimaryKey.Add(c.Id);

                var def = S("Default");
                if (def is null) c.DefaultKind = c.NotNull ? DefaultKind.None : DefaultKind.Null;
                else if (extra.Contains("DEFAULT_GENERATED", StringComparison.OrdinalIgnoreCase) || IsTimestampKeyword(def)
                         || (c.Type == "bit" && def.StartsWith("b'")))
                { c.DefaultKind = DefaultKind.Expression; c.DefaultValue = def; }
                else { c.DefaultKind = DefaultKind.Text; c.DefaultValue = def; }
                t.Columns.Add(c);
            }
        }

        var byName = t.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);

        // SHOW COLUMNS 的 Key=PRI 不保证主键列顺序，按 SHOW INDEX 的 Seq_in_index 重排
        var indexRows = new List<(string Key, bool Unique, string Col, string Prefix, bool Desc, string Type, string Comment)>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"SHOW INDEX FROM {target}";
            await using var r = await cmd.ExecuteReaderAsync(ct);
            string? S(string col) { var i = r.GetOrdinal(col); return r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i)); }
            bool Has(string col) { for (var i = 0; i < r.FieldCount; i++) if (r.GetName(i) == col) return true; return false; }
            while (await r.ReadAsync(ct))
                indexRows.Add((S("Key_name")!, S("Non_unique") == "0", S("Column_name") ?? "", S("Sub_part") ?? "",
                    S("Collation") == "D", S("Index_type") ?? "", Has("Index_comment") ? S("Index_comment") ?? "" : ""));
        }
        t.PrimaryKey = indexRows.Where(x => x.Key == "PRIMARY" && byName.ContainsKey(x.Col)).Select(x => byName[x.Col].Id).ToList();
        foreach (var g in indexRows.Where(x => x.Key != "PRIMARY").GroupBy(x => x.Key))
        {
            var first = g.First();
            var ix = new IndexDesign
            {
                Name = g.Key, OriginalName = g.Key,
                Kind = first.Type == "FULLTEXT" ? IndexKind.Fulltext : first.Unique ? IndexKind.Unique : IndexKind.Normal,
                Method = first.Type is "BTREE" or "HASH" ? first.Type : "",
                Comment = first.Comment
            };
            if (g.Any(x => !byName.ContainsKey(x.Col)))
                ix.ReadOnlyDefinition = "函数索引（设计器暂不支持修改）";
            else
                ix.Columns = g.Select(x => new IndexColumn { ColumnId = byName[x.Col].Id, Prefix = x.Prefix, Descending = x.Desc }).ToList();
            t.Indexes.Add(ix);
        }

        var ddl = await Driver.GetCreateTableDdlAsync(conn, database, null, table, ct);
        foreach (var fk in Drivers.MySqlDriver.ParseForeignKeys(ddl))
        {
            t.ForeignKeys.Add(new ForeignKeyDesign
            {
                Name = fk.Name, OriginalName = fk.Name,
                Columns = fk.Columns.Where(byName.ContainsKey).Select(n => byName[n].Id).ToList(),
                RefTable = fk.ReferencedTable, RefColumns = fk.ReferencedColumns.ToList(),
                OnDelete = fk.OnDelete ?? "", OnUpdate = fk.OnUpdate ?? ""
            });
        }
        foreach (var (name, expr) in ParseChecks(ddl))
            t.Checks.Add(new CheckDesign { Name = name, OriginalName = name, Expression = expr });

        // 表选项在建表语句末尾：) ENGINE=InnoDB AUTO_INCREMENT=5 DEFAULT CHARSET=utf8mb4 COLLATE=... COMMENT='...'
        var tail = ddl[(ddl.LastIndexOf(')') + 1)..];
        t.Engine = Regex.Match(tail, @"ENGINE=(\w+)").Groups[1].Value;
        t.Charset = Regex.Match(tail, @"CHARSET=(\w+)").Groups[1].Value;
        t.Collation = Regex.Match(tail, @"COLLATE=(\w+)").Groups[1].Value;
        t.AutoIncrementValue = "";   // 自增值不参与对比，用户填了才生成 AUTO_INCREMENT=
        var cm = Regex.Match(tail, @"COMMENT='((?:[^'\\]|''|\\.)*)'");
        t.Comment = cm.Success ? Regex.Unescape(cm.Groups[1].Value.Replace("''", "'")) : "";

        // 默认排序规则的表，SHOW CREATE TABLE 在 8.0 以前不写 COLLATE，从 information_schema 补
        if (t.Collation.Length == 0)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT table_collation FROM information_schema.tables WHERE table_schema = {Lit(database)} AND table_name = {Lit(table)}";
            t.Collation = Convert.ToString(await cmd.ExecuteScalarAsync(ct)) ?? "";
        }
        return t;
    }

    private static bool IsTimestampKeyword(string s) =>
        Regex.IsMatch(s.Trim(), @"^(CURRENT_TIMESTAMP|NOW|LOCALTIME|LOCALTIMESTAMP|CURRENT_DATE|CURRENT_TIME)(\(\d*\))?$", RegexOptions.IgnoreCase);

    /// <summary>从建表语句里取检查约束：CONSTRAINT `名` CHECK (表达式)，表达式里的括号要配平。</summary>
    internal static IEnumerable<(string Name, string Expression)> ParseChecks(string ddl)
    {
        foreach (Match m in Regex.Matches(ddl, @"CONSTRAINT `((?:[^`]|``)+)` CHECK \("))
        {
            var start = m.Index + m.Length;
            var depth = 1;
            var i = start;
            for (; i < ddl.Length && depth > 0; i++)
            {
                if (ddl[i] == '\'') { i++; while (i < ddl.Length && !(ddl[i] == '\'' && (i + 1 >= ddl.Length || ddl[i + 1] != '\''))) i += ddl[i] == '\'' ? 2 : 1; continue; }
                if (ddl[i] == '(') depth++;
                else if (ddl[i] == ')') depth--;
            }
            yield return (m.Groups[1].Value.Replace("``", "`"), ddl[start..(i - 1)]);
        }
    }

    // ================= 生成 =================

    private string ColumnDefinition(ColumnDesign c)
    {
        var parts = new List<string> { Q(c.Name.Trim()), TypeText(c) };
        if (c.Unsigned) parts.Add("UNSIGNED");
        if (c.Zerofill) parts.Add("ZEROFILL");
        if (CharsetTypes.Contains(c.Type.Trim()))
        {
            if (c.Charset.Length > 0) parts.Add($"CHARACTER SET {c.Charset}");
            if (c.Collation.Length > 0) parts.Add($"COLLATE {c.Collation}");
        }
        parts.Add(c.NotNull ? "NOT NULL" : "NULL");
        if (c.AutoIncrement) parts.Add("AUTO_INCREMENT");
        else
            switch (c.DefaultKind)
            {
                case DefaultKind.Null: parts.Add("DEFAULT NULL"); break;
                case DefaultKind.Text: parts.Add($"DEFAULT {Lit(c.DefaultValue)}"); break;
                case DefaultKind.Expression:
                    var e = c.DefaultValue.Trim();
                    // 8.0.13 起任意表达式默认值要加括号；时间函数、b'0' 这类字面量不加
                    parts.Add($"DEFAULT {(IsTimestampKeyword(e) || e.StartsWith('(') || Regex.IsMatch(e, @"^(b'[01]*'|-?\d+(\.\d+)?|NULL)$", RegexOptions.IgnoreCase) ? e : $"({e})")}");
                    break;
            }
        if (c.OnUpdateCurrentTimestamp) parts.Add("ON UPDATE CURRENT_TIMESTAMP");
        if (c.Comment.Length > 0) parts.Add($"COMMENT {Lit(c.Comment)}");
        return string.Join(" ", parts);
    }

    private string IndexColumns(TableDesign t, IndexDesign ix) =>
        string.Join(", ", ix.Columns.Select(c =>
            Q(t.ColumnName(c.ColumnId)) + (c.Prefix.Trim().Length > 0 ? $"({c.Prefix.Trim()})" : "") + (c.Descending ? " DESC" : "")));

    private string IndexDefinition(TableDesign t, IndexDesign ix)
    {
        var kind = ix.Kind switch { IndexKind.Unique => "UNIQUE INDEX", IndexKind.Fulltext => "FULLTEXT INDEX", _ => "INDEX" };
        var name = ix.Name.Trim().Length > 0 ? Q(ix.Name.Trim()) + " " : "";
        var method = ix.Method.Length > 0 && ix.Kind != IndexKind.Fulltext ? $" USING {ix.Method}" : "";
        var comment = ix.Comment.Length > 0 ? $" COMMENT {Lit(ix.Comment)}" : "";
        return $"{kind} {name}({IndexColumns(t, ix)}){method}{comment}";
    }

    private string ForeignKeyDefinition(TableDesign t, ForeignKeyDesign fk)
    {
        var name = fk.Name.Trim().Length > 0 ? $"CONSTRAINT {Q(fk.Name.Trim())} " : "";
        var refTable = fk.RefSchema.Trim().Length > 0 ? $"{Q(fk.RefSchema.Trim())}.{Q(fk.RefTable)}" : Q(fk.RefTable);
        var sql = $"{name}FOREIGN KEY ({Cols(t, fk.Columns)}) REFERENCES {refTable} ({string.Join(", ", fk.RefColumns.Select(Q))})";
        if (fk.OnDelete.Trim().Length > 0) sql += $" ON DELETE {fk.OnDelete.Trim()}";
        if (fk.OnUpdate.Trim().Length > 0) sql += $" ON UPDATE {fk.OnUpdate.Trim()}";
        return sql;
    }

    private string CheckDefinition(CheckDesign c) =>
        (c.Name.Trim().Length > 0 ? $"CONSTRAINT {Q(c.Name.Trim())} " : "") + $"CHECK ({c.Expression.Trim()})";

    private List<string> TableOptions(TableDesign? o, TableDesign d)
    {
        var opts = new List<string>();
        if (d.Engine.Length > 0 && (o is null || !SameText(o.Engine, d.Engine))) opts.Add($"ENGINE = {d.Engine}");
        if (d.Charset.Length > 0 && (o is null || !SameText(o.Charset, d.Charset))) opts.Add($"DEFAULT CHARACTER SET = {d.Charset}");
        if (d.Collation.Length > 0 && (o is null || !SameText(o.Collation, d.Collation))) opts.Add($"COLLATE = {d.Collation}");
        if (d.AutoIncrementValue.Trim().Length > 0 && (o is null || o.AutoIncrementValue.Trim() != d.AutoIncrementValue.Trim()))
            opts.Add($"AUTO_INCREMENT = {long.Parse(d.AutoIncrementValue.Trim())}");
        if ((o is null && d.Comment.Length > 0) || (o is not null && o.Comment != d.Comment)) opts.Add($"COMMENT = {Lit(d.Comment)}");
        return opts;
    }

    public override DesignScript BuildScript(TableDesign? o, TableDesign d)
    {
        var script = new DesignScript { Transactional = false };
        script.Notes.Add("MySQL 的表结构修改会自动提交，不能回滚。");
        return o is null ? BuildCreate(d, script) : BuildAlter(o, d, script);
    }

    private DesignScript BuildCreate(TableDesign d, DesignScript script)
    {
        var lines = d.Columns.Select(c => "  " + ColumnDefinition(c)).ToList();
        if (d.PrimaryKey.Count > 0) lines.Add($"  PRIMARY KEY ({Cols(d, d.PrimaryKey)})");
        lines.AddRange(d.Indexes.Where(i => i.ReadOnlyDefinition is null).Select(i => "  " + IndexDefinition(d, i)));
        lines.AddRange(d.Checks.Select(c => "  " + CheckDefinition(c)));
        lines.AddRange(d.ForeignKeys.Select(f => "  " + ForeignKeyDefinition(d, f)));
        var opts = TableOptions(null, d);
        script.Statements.Add($"CREATE TABLE {Q(d.Name.Trim())} (\n{string.Join(",\n", lines)}\n){(opts.Count > 0 ? " " + string.Join(" ", opts) : "")}");
        return script;
    }

    private DesignScript BuildAlter(TableDesign o, TableDesign d, DesignScript script)
    {
        var table = Q(o.OriginalName!);
        var cols = Pair(o.Columns, d.Columns, c => c.Id);
        var idx = Pair(o.Indexes, d.Indexes, i => i.Id);
        var fks = Pair(o.ForeignKeys, d.ForeignKeys, f => f.Id);
        var checks = Pair(o.Checks, d.Checks, c => c.Id);

        var changedIdx = idx.Common.Where(p => p.New.ReadOnlyDefinition is null && !SameIndex(o, p.Old, d, p.New)).ToList();
        var changedFk = fks.Common.Where(p => !SameForeignKey(o, p.Old, d, p.New)).ToList();
        var changedCk = checks.Common.Where(p => !SameCheck(p.Old, p.New)).ToList();
        var pkChanged = !o.PrimaryKey.SequenceEqual(d.PrimaryKey);

        // 1. 外键删除单独一条（不能和加外键放在同一条 ALTER 里）
        var dropFk = fks.Removed.Concat(changedFk.Select(p => p.Old)).Select(f => $"DROP FOREIGN KEY {Q(f.OriginalName!)}").ToList();
        if (dropFk.Count > 0) script.Statements.Add($"ALTER TABLE {table}\n  {string.Join(",\n  ", dropFk)}");

        // 2. 主 ALTER
        var specs = new List<string>();
        specs.AddRange(checks.Removed.Concat(changedCk.Select(p => p.Old)).Select(c => $"DROP CHECK {Q(c.OriginalName!)}"));
        specs.AddRange(idx.Removed.Concat(changedIdx.Select(p => p.Old)).Where(i => i.ReadOnlyDefinition is null || idx.Removed.Contains(i))
            .Select(i => $"DROP INDEX {Q(i.OriginalName!)}"));
        if (pkChanged && o.PrimaryKey.Count > 0) specs.Add("DROP PRIMARY KEY");
        specs.AddRange(cols.Removed.Select(c => $"DROP COLUMN {Q(c.OriginalName!)}"));

        // 字段按草稿顺序输出：新增字段总带位置；已有字段在「相对其他已有字段的前驱变了」时才算挪了位置
        var removedIds = cols.Removed.Select(c => c.Id).ToHashSet();
        var addedIds = cols.Added.Select(c => c.Id).ToHashSet();
        var origSurvivors = o.Columns.Where(c => !removedIds.Contains(c.Id)).Select(c => c.Id).ToList();
        var draftSurvivors = d.Columns.Where(c => !addedIds.Contains(c.Id)).Select(c => c.Id).ToList();
        Guid? PrevIn(List<Guid> order, Guid id) { var i = order.IndexOf(id); return i > 0 ? order[i - 1] : null; }
        var oldById = o.Columns.ToDictionary(c => c.Id);

        for (var i = 0; i < d.Columns.Count; i++)
        {
            var c = d.Columns[i];
            var position = i == 0 ? " FIRST" : $" AFTER {Q(d.Columns[i - 1].Name.Trim())}";
            if (addedIds.Contains(c.Id))
            {
                specs.Add($"ADD COLUMN {ColumnDefinition(c)}{position}");
                continue;
            }
            var old = oldById[c.Id];
            var moved = PrevIn(origSurvivors, c.Id) != PrevIn(draftSurvivors, c.Id);
            if (old.Name == c.Name.Trim() && SameDefinition(old, c) && old.Comment == c.Comment && !moved) continue;
            specs.Add($"CHANGE COLUMN {Q(old.OriginalName!)} {ColumnDefinition(c)}{(moved ? position : "")}");
        }

        if (pkChanged && d.PrimaryKey.Count > 0) specs.Add($"ADD PRIMARY KEY ({Cols(d, d.PrimaryKey)})");
        specs.AddRange(idx.Added.Concat(changedIdx.Select(p => p.New)).Where(i => i.ReadOnlyDefinition is null).Select(i => "ADD " + IndexDefinition(d, i)));
        specs.AddRange(checks.Added.Concat(changedCk.Select(p => p.New)).Select(c => "ADD " + CheckDefinition(c)));
        specs.AddRange(TableOptions(o, d));
        if (specs.Count > 0) script.Statements.Add($"ALTER TABLE {table}\n  {string.Join(",\n  ", specs)}");

        // 3. 加外键
        var addFk = fks.Added.Concat(changedFk.Select(p => p.New)).Select(f => "ADD " + ForeignKeyDefinition(d, f)).ToList();
        if (addFk.Count > 0) script.Statements.Add($"ALTER TABLE {table}\n  {string.Join(",\n  ", addFk)}");

        // 4. 改表名放最后
        if (o.OriginalName != d.Name.Trim()) script.Statements.Add($"ALTER TABLE {table} RENAME TO {Q(d.Name.Trim())}");
        return script;
    }

    // ================= 下拉数据 =================

    public override async Task<IReadOnlyList<string>> ListCharsetsAsync(DbConnection conn, CancellationToken ct = default) =>
        await Strings(conn, "SHOW CHARACTER SET", "Charset", ct);

    public override async Task<IReadOnlyList<string>> ListCollationsAsync(DbConnection conn, string charset, CancellationToken ct = default) =>
        await Strings(conn, charset.Length > 0 ? $"SHOW COLLATION WHERE Charset = {Lit(charset)}" : "SHOW COLLATION", "Collation", ct);

    public override async Task<IReadOnlyList<string>> ListEnginesAsync(DbConnection conn, CancellationToken ct = default) =>
        (await Strings(conn, "SHOW ENGINES", "Engine", ct));

    private static async Task<IReadOnlyList<string>> Strings(DbConnection conn, string sql, string column, CancellationToken ct)
    {
        var list = new List<string>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var ord = r.GetOrdinal(column);
        while (await r.ReadAsync(ct)) list.Add(Convert.ToString(r.GetValue(ord))!);
        list.Sort(StringComparer.OrdinalIgnoreCase);
        return list;
    }
}
