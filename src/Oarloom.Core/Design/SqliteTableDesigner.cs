using System.Data.Common;
using System.Text.RegularExpressions;
using Oarloom.Core.Abstractions;

namespace Oarloom.Core.Design;

/// <summary>
/// SQLite 表设计器。
/// 原生 ALTER 只能：改表名、改列名、在末尾加列（不能是主键/唯一、非空必须带常量默认值）、删列（3.35+，有诸多限制）。
/// 其余修改按官方文档的 12 步重建表（https://www.sqlite.org/lang_altertable.html）：
///   关外键（事务外）→ BEGIN → 建 new_X → 拷数据 → 删 X → new_X 改名为 X → 重建索引、触发器 → foreign_key_check → COMMIT → 恢复外键。
/// 不用「先把旧表改名」的做法：3.26 起改名会把视图、触发器、外键里的引用一起改掉（DbGate 的 recreateTable 就错在这里）；
/// 也不能中途失败后留下删了一半的表（DBeaver #41559 用户丢数据），所以整个过程一个事务，失败即回滚。
/// </summary>
public sealed class SqliteTableDesigner(IDbDriver driver) : TableDesigner(driver)
{
    public override IReadOnlyList<DataTypeSpec> DataTypes => DataTypeCatalog.Sqlite;

    public override DesignerFeatures Features { get; } = new(
        Unsigned: false, Charset: false, OnUpdate: false, Comments: false, TableOptions: false, ReorderColumns: true,
        Checks: true, IndexComment: false, IndexPrefix: false,
        IndexKinds: new[] { IndexKind.Normal, IndexKind.Unique },
        IndexMethods: Array.Empty<string>(),
        ForeignKeyActions: new[] { "", "NO ACTION", "RESTRICT", "CASCADE", "SET NULL", "SET DEFAULT" });

    public override TableDesign NewTable(string database, string? schema) => new() { Database = database };

    public override ColumnDesign NewColumn() => new() { Type = "TEXT" };

    // ================= 读取 =================

    public override async Task<TableDesign> LoadAsync(DbConnection conn, string database, string? schema, string table, CancellationToken ct = default)
    {
        var t = new TableDesign { Database = database, OriginalName = table, Name = table };
        var createSql = await Scalar(conn, $"SELECT sql FROM sqlite_master WHERE type = 'table' AND name = {Lit(table)}", ct) ?? "";
        var hasAutoincrement = Regex.IsMatch(createSql, @"\bAUTOINCREMENT\b", RegexOptions.IgnoreCase);

        var pk = new List<(int Order, Guid Id)>();
        foreach (var row in await Rows(conn, $"PRAGMA table_info({Q(table)})", ct))
        {
            var (type, len, scale, _) = ParseType(Convert.ToString(row[2]) ?? "");
            var c = new ColumnDesign
            {
                Name = Convert.ToString(row[1])!, Type = type, Length = len, Scale = scale,
                NotNull = Convert.ToInt64(row[3]) == 1
            };
            c.OriginalName = c.Name;
            (c.DefaultKind, c.DefaultValue) = ParseDefault(row[4] as string, c.NotNull);
            var pkOrder = Convert.ToInt32(row[5]);
            if (pkOrder > 0) pk.Add((pkOrder, c.Id));
            t.Columns.Add(c);
        }
        t.PrimaryKey = pk.OrderBy(p => p.Order).Select(p => p.Id).ToList();
        if (hasAutoincrement && t.PrimaryKey.Count == 1)
        {
            // INTEGER PRIMARY KEY 是 rowid 别名，隐含非空，但 table_info 报告的 notnull 是 0
            var auto = t.Column(t.PrimaryKey[0])!;
            auto.AutoIncrement = true;
            auto.NotNull = true;
        }

        var byName = t.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var row in await Rows(conn, $"PRAGMA index_list({Q(table)})", ct))
        {
            var name = Convert.ToString(row[1])!;
            var origin = Convert.ToString(row[3]);
            if (origin == "pk") continue;
            var ix = new IndexDesign
            {
                Name = name, OriginalName = name,
                Kind = Convert.ToInt64(row[2]) == 1 ? IndexKind.Unique : IndexKind.Normal,
                IsConstraint = origin == "u"
            };
            var infos = await Rows(conn, $"PRAGMA index_xinfo({Q(name)})", ct);
            var keyCols = infos.Where(r => Convert.ToInt64(r[5]) == 1).ToList();
            if (keyCols.Any(r => r[2] is null or DBNull || !byName.ContainsKey(Convert.ToString(r[2])!)))
                ix.ReadOnlyDefinition = await Scalar(conn, $"SELECT sql FROM sqlite_master WHERE type = 'index' AND name = {Lit(name)}", ct) ?? "表达式索引";
            else
                ix.Columns = keyCols.Select(r => new IndexColumn { ColumnId = byName[Convert.ToString(r[2])!].Id, Descending = Convert.ToInt64(r[3]) == 1 }).ToList();
            if (ix.IsConstraint) ix.Name = ix.OriginalName = "";   // 自动索引名 sqlite_autoindex_* 不是用户起的，重建时由 SQLite 重新生成
            t.Indexes.Add(ix);
        }

        // PRAGMA foreign_key_list 不返回约束名，从建表语句里按字段列表找回用户起的名字，重建表时才不会丢
        var fkNames = Regex.Matches(createSql, @"CONSTRAINT\s+(""(?:[^""]|"""")+""|`[^`]+`|\[[^\]]+\]|\w+)\s+FOREIGN\s+KEY\s*\(([^)]*)\)", RegexOptions.IgnoreCase)
            .ToDictionary(m => string.Join(",", m.Groups[2].Value.Split(',').Select(x => x.Trim().Trim('"', '`', '[', ']').ToLowerInvariant())),
                          m => m.Groups[1].Value.Trim('"', '`', '[', ']').Replace("\"\"", "\""));
        foreach (var g in (await Rows(conn, $"PRAGMA foreign_key_list({Q(table)})", ct)).GroupBy(r => Convert.ToInt64(r[0])))
        {
            var rows = g.OrderBy(r => Convert.ToInt64(r[1])).ToList();
            var fkName = fkNames.GetValueOrDefault(string.Join(",", rows.Select(r => Convert.ToString(r[3])!.ToLowerInvariant())), "");
            t.ForeignKeys.Add(new ForeignKeyDesign
            {
                OriginalName = fkName, Name = fkName,
                RefTable = Convert.ToString(rows[0][2])!,
                Columns = rows.Where(r => byName.ContainsKey(Convert.ToString(r[3])!)).Select(r => byName[Convert.ToString(r[3])!].Id).ToList(),
                RefColumns = rows.Select(r => Convert.ToString(r[4]) ?? "").ToList(),
                OnUpdate = Convert.ToString(rows[0][5]) is "NO ACTION" or null ? "" : Convert.ToString(rows[0][5])!,
                OnDelete = Convert.ToString(rows[0][6]) is "NO ACTION" or null ? "" : Convert.ToString(rows[0][6])!
            });
        }

        foreach (var (name, expr) in ParseChecks(createSql))
            t.Checks.Add(new CheckDesign { Name = name, OriginalName = name, Expression = expr });

        return t;
    }

    private static (DefaultKind, string) ParseDefault(string? raw, bool notNull)
    {
        if (raw is null) return (notNull ? DefaultKind.None : DefaultKind.Null, "");
        var d = raw.Trim();
        if (d.Equals("NULL", StringComparison.OrdinalIgnoreCase)) return (DefaultKind.Null, "");
        var m = Regex.Match(d, @"^'((?:[^']|'')*)'$", RegexOptions.Singleline);
        if (m.Success) return (DefaultKind.Text, m.Groups[1].Value.Replace("''", "'"));
        if (Regex.IsMatch(d, @"^-?\d+(\.\d+)?$")) return (DefaultKind.Text, d);
        if (d.StartsWith('(') && d.EndsWith(')')) d = d[1..^1];
        return (DefaultKind.Expression, d);
    }

    /// <summary>从建表语句里取 [CONSTRAINT 名] CHECK (表达式)，表达式括号要配平、跳过字符串。</summary>
    internal static IEnumerable<(string Name, string Expression)> ParseChecks(string sql)
    {
        foreach (Match m in Regex.Matches(sql, @"(?:CONSTRAINT\s+(""(?:[^""]|"""")+""|`[^`]+`|\[[^\]]+\]|\w+)\s+)?CHECK\s*\(", RegexOptions.IgnoreCase))
        {
            var start = m.Index + m.Length;
            var depth = 1;
            var i = start;
            for (; i < sql.Length && depth > 0; i++)
            {
                if (sql[i] == '\'')
                {
                    i++;
                    while (i < sql.Length && !(sql[i] == '\'' && (i + 1 >= sql.Length || sql[i + 1] != '\''))) i += sql[i] == '\'' ? 2 : 1;
                    continue;
                }
                if (sql[i] == '(') depth++;
                else if (sql[i] == ')') depth--;
            }
            var name = m.Groups[1].Success ? m.Groups[1].Value.Trim('"', '`', '[', ']').Replace("\"\"", "\"") : "";
            yield return (name, sql[start..(i - 1)].Trim());
        }
    }

    private static async Task<string?> Scalar(DbConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        var v = await cmd.ExecuteScalarAsync(ct);
        return v is null or DBNull ? null : Convert.ToString(v);
    }

    private static async Task<List<object?[]>> Rows(DbConnection conn, string sql, CancellationToken ct)
    {
        var list = new List<object?[]>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var row = new object?[r.FieldCount];
            for (var i = 0; i < row.Length; i++) row[i] = r.IsDBNull(i) ? null : r.GetValue(i);
            list.Add(row);
        }
        return list;
    }

    public override string? Validate(TableDesign draft)
    {
        var error = base.Validate(draft);
        if (error is not null) return error;
        foreach (var c in draft.Columns.Where(c => c.AutoIncrement))
            if (draft.PrimaryKey.Count != 1 || draft.PrimaryKey[0] != c.Id || !c.Type.Trim().Equals("INTEGER", StringComparison.OrdinalIgnoreCase))
                return $"SQLite 的自动递增只能用于唯一的 INTEGER 主键字段，字段「{c.Name}」不满足。";
        return null;
    }

    // SQLite 对类型名只做亲和性判断，大小写无所谓
    protected override string NormalizeType(string type) => type.Trim().ToUpperInvariant();

    // ================= 生成 =================

    private string DefaultClause(ColumnDesign c) => c.DefaultKind switch
    {
        DefaultKind.Null => " DEFAULT NULL",
        DefaultKind.Text => Regex.IsMatch(c.DefaultValue, @"^-?\d+(\.\d+)?$") && IsNumericAffinity(c.Type) ? $" DEFAULT {c.DefaultValue}" : $" DEFAULT {Lit(c.DefaultValue)}",
        DefaultKind.Expression => Regex.IsMatch(c.DefaultValue.Trim(), @"^(CURRENT_TIMESTAMP|CURRENT_DATE|CURRENT_TIME|-?\d+(\.\d+)?)$", RegexOptions.IgnoreCase)
            ? $" DEFAULT {c.DefaultValue.Trim()}"
            : $" DEFAULT ({c.DefaultValue.Trim()})",
        _ => ""
    };

    private static bool IsNumericAffinity(string type) => Regex.IsMatch(type, "INT|REAL|FLOA|DOUB|NUM|DEC", RegexOptions.IgnoreCase);

    private string ColumnDefinition(TableDesign t, ColumnDesign c, bool inlinePk)
    {
        var sql = $"{Q(c.Name.Trim())} {TypeText(c)}".TrimEnd();
        if (inlinePk) sql += " PRIMARY KEY AUTOINCREMENT";
        if (c.NotNull && !inlinePk) sql += " NOT NULL";
        if (!inlinePk) sql += DefaultClause(c);
        return sql;
    }

    private string CreateTableSql(TableDesign d, string tableName)
    {
        // AUTOINCREMENT 只能写在 INTEGER PRIMARY KEY 列定义里，此时不能再写表级主键
        var auto = d.PrimaryKey.Count == 1 && d.Column(d.PrimaryKey[0]) is { AutoIncrement: true } ? d.PrimaryKey[0] : (Guid?)null;
        var lines = d.Columns.Select(c => "  " + ColumnDefinition(d, c, c.Id == auto)).ToList();
        if (d.PrimaryKey.Count > 0 && auto is null) lines.Add($"  PRIMARY KEY ({Cols(d, d.PrimaryKey)})");
        foreach (var u in d.Indexes.Where(i => i.IsConstraint && i.ReadOnlyDefinition is null))
            lines.Add($"  {(u.Name.Trim().Length > 0 ? $"CONSTRAINT {Q(u.Name.Trim())} " : "")}UNIQUE ({string.Join(", ", u.Columns.Select(c => Q(d.ColumnName(c.ColumnId))))})");
        foreach (var c in d.Checks)
            lines.Add($"  {(c.Name.Trim().Length > 0 ? $"CONSTRAINT {Q(c.Name.Trim())} " : "")}CHECK ({c.Expression.Trim()})");
        foreach (var f in d.ForeignKeys)
        {
            var fk = $"  {(f.Name.Trim().Length > 0 ? $"CONSTRAINT {Q(f.Name.Trim())} " : "")}FOREIGN KEY ({Cols(d, f.Columns)}) REFERENCES {Q(f.RefTable)} ({string.Join(", ", f.RefColumns.Select(Q))})";
            if (f.OnDelete.Trim().Length > 0) fk += $" ON DELETE {f.OnDelete.Trim()}";
            if (f.OnUpdate.Trim().Length > 0) fk += $" ON UPDATE {f.OnUpdate.Trim()}";
            lines.Add(fk);
        }
        return $"CREATE TABLE {Q(tableName)} (\n{string.Join(",\n", lines)}\n)";
    }

    private string CreateIndex(TableDesign d, string tableName, IndexDesign ix) =>
        $"CREATE {(ix.Kind == IndexKind.Unique ? "UNIQUE " : "")}INDEX {Q(ix.Name.Trim())} ON {Q(tableName)} " +
        $"({string.Join(", ", ix.Columns.Select(c => Q(d.ColumnName(c.ColumnId)) + (c.Descending ? " DESC" : "")))})";

    public override DesignScript BuildScript(TableDesign? o, TableDesign d)
    {
        var script = new DesignScript { Transactional = true };
        var name = d.Name.Trim();
        if (o is null)
        {
            script.Statements.Add(CreateTableSql(d, name));
            foreach (var ix in d.Indexes.Where(i => !i.IsConstraint && i.ReadOnlyDefinition is null)) script.Statements.Add(CreateIndex(d, name, ix));
            return script;
        }

        var cols = Pair(o.Columns, d.Columns, c => c.Id);
        var idx = Pair(o.Indexes, d.Indexes, i => i.Id);
        var fks = Pair(o.ForeignKeys, d.ForeignKeys, f => f.Id);
        var checks = Pair(o.Checks, d.Checks, c => c.Id);
        var changedIdx = idx.Common.Where(p => p.New.ReadOnlyDefinition is null && !SameIndex(o, p.Old, d, p.New)).ToList();

        if (NeedsRebuild(o, d, cols, idx, changedIdx, fks, checks))
        {
            BuildRebuild(o, d, cols, script);
            return script;
        }

        var table = Q(o.OriginalName!);
        var s = script.Statements;
        foreach (var i in idx.Removed.Concat(changedIdx.Select(p => p.Old)))
            s.Add($"DROP INDEX {Q(i.OriginalName!)}");
        foreach (var c in cols.Removed)
            s.Add($"ALTER TABLE {table} DROP COLUMN {Q(c.OriginalName!)}");
        foreach (var (old, c) in cols.Common.Where(p => p.Old.Name != p.New.Name.Trim()))
            s.Add($"ALTER TABLE {table} RENAME COLUMN {Q(old.OriginalName!)} TO {Q(c.Name.Trim())}");
        foreach (var c in cols.Added)
            s.Add($"ALTER TABLE {table} ADD COLUMN {ColumnDefinition(d, c, false)}");
        foreach (var i in idx.Added.Concat(changedIdx.Select(p => p.New)).Where(i => i.ReadOnlyDefinition is null))
            s.Add(CreateIndex(d, o.OriginalName!, i));
        if (o.OriginalName != name)
            s.Add($"ALTER TABLE {table} RENAME TO {Q(name)}");
        return script;
    }

    /// <summary>这次修改能否全部用原生 ALTER 完成；有一项不行就整表重建一次。</summary>
    private bool NeedsRebuild(TableDesign o, TableDesign d, Diff<ColumnDesign> cols, Diff<IndexDesign> idx,
        List<(IndexDesign Old, IndexDesign New)> changedIdx, Diff<ForeignKeyDesign> fks, Diff<CheckDesign> checks)
    {
        if (!o.PrimaryKey.SequenceEqual(d.PrimaryKey)) return true;
        if (fks.Added.Count > 0 || fks.Removed.Count > 0 || fks.Common.Any(p => !SameForeignKey(o, p.Old, d, p.New))) return true;
        if (checks.Added.Count > 0 || checks.Removed.Count > 0 || checks.Common.Any(p => !SameCheck(p.Old, p.New))) return true;
        // 表内唯一约束（列级 UNIQUE）不能单独删改
        if (idx.Removed.Any(i => i.IsConstraint) || changedIdx.Any(p => p.Old.IsConstraint) || idx.Added.Any(i => i.IsConstraint)) return true;

        // 字段：只允许改名；定义有任何变化都要重建
        if (cols.Common.Any(p => !SameDefinition(p.Old, p.New))) return true;

        // 顺序：已有字段的相对顺序不能变，新增字段只能在末尾
        var survivorsInDraft = d.Columns.Where(c => o.Columns.Any(x => x.Id == c.Id)).Select(c => c.Id).ToList();
        var survivorsInOrig = o.Columns.Where(c => d.Columns.Any(x => x.Id == c.Id)).Select(c => c.Id).ToList();
        if (!survivorsInDraft.SequenceEqual(survivorsInOrig)) return true;
        var firstAdded = d.Columns.FindIndex(c => cols.Added.Contains(c));
        if (firstAdded >= 0 && d.Columns.Skip(firstAdded).Any(c => !cols.Added.Contains(c))) return true;

        // ADD COLUMN 的限制
        foreach (var c in cols.Added)
        {
            if (c.AutoIncrement || d.PrimaryKey.Contains(c.Id)) return true;
            if (c.DefaultKind == DefaultKind.Expression && !Regex.IsMatch(c.DefaultValue.Trim(), @"^-?\d+(\.\d+)?$")) return true;
            if (c.NotNull && c.DefaultKind != DefaultKind.Text) return true;
            if (d.Indexes.Any(i => i.IsConstraint && i.Columns.Any(x => x.ColumnId == c.Id))) return true;
        }

        // DROP COLUMN（3.35+）的限制：不能是主键、不能在任何索引 / 约束里
        foreach (var c in cols.Removed)
        {
            if (o.PrimaryKey.Contains(c.Id)) return true;
            if (o.Indexes.Any(i => i.Columns.Any(x => x.ColumnId == c.Id) || i.ReadOnlyDefinition is not null)) return true;
            if (o.ForeignKeys.Any(f => f.Columns.Contains(c.Id))) return true;
            if (o.Checks.Any(k => Regex.IsMatch(k.Expression, $@"\b{Regex.Escape(c.OriginalName!)}\b", RegexOptions.IgnoreCase))) return true;
        }
        return false;
    }

    private void BuildRebuild(TableDesign o, TableDesign d, Diff<ColumnDesign> cols, DesignScript script)
    {
        script.SqliteRebuild = true;
        var name = d.Name.Trim();
        var temp = $"_oarloom_new_{name}";
        var s = script.Statements;

        s.Add(CreateTableSql(d, temp));
        // 按 Id 对应：新表的列 ← 旧表的原名；新增的列不出现，取默认值
        var copyTargets = cols.Common.Select(p => (p.Old, p.New)).ToList();
        if (copyTargets.Count > 0)
            s.Add($"INSERT INTO {Q(temp)} ({string.Join(", ", copyTargets.Select(p => Q(p.New.Name.Trim())))})\n" +
                  $"  SELECT {string.Join(", ", copyTargets.Select(p => NotNullCopy(p.Old, p.New)))} FROM {Q(o.OriginalName!)}");
        s.Add($"DROP TABLE {Q(o.OriginalName!)}");
        s.Add($"ALTER TABLE {Q(temp)} RENAME TO {Q(name)}");
        foreach (var ix in d.Indexes.Where(i => !i.IsConstraint))
            s.Add(ix.ReadOnlyDefinition is { } sql && sql.StartsWith("CREATE", StringComparison.OrdinalIgnoreCase) ? sql : CreateIndex(d, name, ix));
        s.Add(TriggerMarker);   // 执行器在这里原样重建触发器
        script.Notes.Add("SQLite 不支持直接修改字段定义，将通过重建表完成（整个过程在一个事务里，失败会回滚）。");
    }

    /// <summary>可空列改成非空且没给默认值时，旧数据里的 NULL 用默认值兜底，否则拷数据会失败。</summary>
    private string NotNullCopy(ColumnDesign old, ColumnDesign @new)
    {
        var src = Q(old.OriginalName!);
        if (@new.NotNull && !old.NotNull && @new.DefaultKind == DefaultKind.Text)
            return $"COALESCE({src}, {DefaultClause(@new)[" DEFAULT ".Length..]})";
        return src;
    }

    internal const string TriggerMarker = "-- 重建触发器";

    /// <summary>重建表的执行：外键开关必须在事务外切，触发器按保存的 SQL 重建，提交前检查外键。</summary>
    public override async Task ExecuteAsync(DbConnection conn, DesignScript script, CancellationToken ct = default)
    {
        if (!script.SqliteRebuild)
        {
            await base.ExecuteAsync(conn, script, ct);
            return;
        }

        async Task<object?> Exec(string sql, DbTransaction? tx = null)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            return await cmd.ExecuteScalarAsync(ct);
        }

        var fkWasOn = Convert.ToInt64(await Exec("PRAGMA foreign_keys")) == 1;
        if (fkWasOn) await Exec("PRAGMA foreign_keys = OFF");
        try
        {
            await using var tx = await conn.BeginTransactionAsync(ct);
            var triggers = new List<string>();
            // 触发器的 SQL 在删表前读出来（删表会一并删掉触发器）
            var tableName = Regex.Match(script.Statements.First(x => x.StartsWith("DROP TABLE")), @"DROP TABLE (.+)$").Groups[1].Value;
            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = $"SELECT sql FROM sqlite_master WHERE type = 'trigger' AND tbl_name = {Lit(Unquote(tableName))} AND sql IS NOT NULL";
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) triggers.Add(r.GetString(0));
            }

            for (var i = 0; i < script.Statements.Count; i++)
            {
                var statements = script.Statements[i] == TriggerMarker ? triggers : new List<string> { script.Statements[i] };
                foreach (var sql in statements)
                {
                    try { await Exec(sql, tx); }
                    catch (Exception ex)
                    {
                        await tx.RollbackAsync(CancellationToken.None);
                        throw new DesignExecutionException(i, sql, rolledBack: true, ex);
                    }
                }
            }

            if (fkWasOn)
            {
                await using var check = conn.CreateCommand();
                check.Transaction = tx;
                check.CommandText = "PRAGMA foreign_key_check";
                await using var r = await check.ExecuteReaderAsync(ct);
                if (await r.ReadAsync(ct))
                {
                    var bad = r.GetString(0);
                    await r.DisposeAsync();
                    await tx.RollbackAsync(CancellationToken.None);
                    throw new DesignExecutionException(script.Statements.Count - 1, "PRAGMA foreign_key_check", true,
                        new InvalidOperationException($"修改后表 {bad} 中有数据违反外键约束，已回滚。"));
                }
            }
            await tx.CommitAsync(ct);
        }
        finally
        {
            if (fkWasOn) await Exec("PRAGMA foreign_keys = ON");
        }
    }

    private static string Unquote(string quoted) => quoted.Trim().Trim('"').Replace("\"\"", "\"");
}
