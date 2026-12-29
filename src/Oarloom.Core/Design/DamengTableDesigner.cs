using System.Data.Common;
using System.Text.RegularExpressions;
using Oarloom.Core.Abstractions;

namespace Oarloom.Core.Design;

/// <summary>
/// 达梦 DM8 表设计器（Oracle 兼容语法）。语法和限制依据达梦官方文档「3.5.2 表修改语句」，未在实例上实测。
/// 要点：
///   - 改列用 MODIFY 完整定义；改名单独 RENAME COLUMN；
///   - 有数据的表新增列不能直接 NOT NULL：先 ADD（带默认值），再 ALTER COLUMN SET NOT NULL；
///   - DROP DEFAULT 会连带去掉列的非空约束，之后要补 SET NOT NULL；
///   - 自增用 IDENTITY(1,1)，自增列不能带 DEFAULT；
///   - DDL 按不可回滚处理，逐条执行、失败即停。
/// </summary>
public sealed class DamengTableDesigner(IDbDriver driver) : TableDesigner(driver)
{
    public override IReadOnlyList<DataTypeSpec> DataTypes => DataTypeCatalog.Dameng;

    public override DesignerFeatures Features { get; } = new(
        Unsigned: false, Charset: false, OnUpdate: false, Comments: true, TableOptions: false, ReorderColumns: false,
        Checks: true, IndexComment: false, IndexPrefix: false,
        IndexKinds: new[] { IndexKind.Normal, IndexKind.Unique },
        IndexMethods: Array.Empty<string>(),
        ForeignKeyActions: new[] { "", "CASCADE", "SET NULL", "NO ACTION" });

    public override ColumnDesign NewColumn() => new() { Type = "VARCHAR", Length = "50" };

    protected override string NormalizeType(string type) => type.Trim().ToUpperInvariant();

    private static string Up(string s) => s.ToUpperInvariant();

    // ================= 读取 =================

    public override async Task<TableDesign> LoadAsync(DbConnection conn, string database, string? schema, string table, CancellationToken ct = default)
    {
        schema ??= "SYSDBA";
        var owner = Lit(Up(schema));
        var tbl = Lit(Up(table));
        var t = new TableDesign { Database = database, Schema = schema, OriginalName = table, Name = table };
        t.Comment = Convert.ToString(await Scalar(conn, $"SELECT COMMENTS FROM ALL_TAB_COMMENTS WHERE OWNER = {owner} AND TABLE_NAME = {tbl}", ct)) ?? "";

        var identity = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var row in await Rows(conn, $"SELECT COLUMN_NAME FROM ALL_TAB_IDENTITY_COLS WHERE OWNER = {owner} AND TABLE_NAME = {tbl}", ct))
                identity.Add(Convert.ToString(row[0])!);
        }
        catch
        {
            // 低版本没有这个视图，自增列识别不了时按普通列处理
        }

        foreach (var row in await Rows(conn, $@"
            SELECT c.COLUMN_NAME, c.DATA_TYPE, c.DATA_LENGTH, c.DATA_PRECISION, c.DATA_SCALE, c.NULLABLE, c.DATA_DEFAULT, cc.COMMENTS
            FROM ALL_TAB_COLUMNS c
            LEFT JOIN ALL_COL_COMMENTS cc ON cc.OWNER = c.OWNER AND cc.TABLE_NAME = c.TABLE_NAME AND cc.COLUMN_NAME = c.COLUMN_NAME
            WHERE c.OWNER = {owner} AND c.TABLE_NAME = {tbl}
            ORDER BY c.COLUMN_ID", ct))
        {
            var type = Convert.ToString(row[1])!.ToUpperInvariant();
            var spec = DataTypeSpec.Find(DataTypes, type);
            var c = new ColumnDesign
            {
                Name = Convert.ToString(row[0])!, Type = type,
                NotNull = Convert.ToString(row[5]) == "N",
                Comment = Convert.ToString(row[7]) ?? "",
                AutoIncrement = identity.Contains(Convert.ToString(row[0])!)
            };
            if (spec?.Category == TypeCategory.Decimal && row[3] is not null)
            {
                c.Length = Convert.ToString(row[3])!;
                c.Scale = row[4] is null || Convert.ToInt32(row[4]) == 0 ? "" : Convert.ToString(row[4])!;
            }
            else if (spec?.HasLength == true && row[2] is not null)
                c.Length = Convert.ToString(row[2])!;
            c.OriginalName = c.Name;
            var def = Convert.ToString(row[6])?.Trim();
            if (string.IsNullOrEmpty(def) || def.Equals("NULL", StringComparison.OrdinalIgnoreCase))
                c.DefaultKind = c.NotNull ? DefaultKind.None : DefaultKind.Null;
            else if (Regex.Match(def, @"^'((?:[^']|'')*)'$") is { Success: true } m)
            { c.DefaultKind = DefaultKind.Text; c.DefaultValue = m.Groups[1].Value.Replace("''", "'"); }
            else if (Regex.IsMatch(def, @"^-?\d+(\.\d+)?$"))
            { c.DefaultKind = DefaultKind.Text; c.DefaultValue = def; }
            else
            { c.DefaultKind = DefaultKind.Expression; c.DefaultValue = def; }
            t.Columns.Add(c);
        }
        var byName = t.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);

        var constraintIndexes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cons = await Rows(conn, $@"
            SELECT c.CONSTRAINT_NAME, c.CONSTRAINT_TYPE, cc.COLUMN_NAME, cc.POSITION, c.SEARCH_CONDITION,
                   c.R_OWNER, rc.TABLE_NAME, rcc.COLUMN_NAME, c.DELETE_RULE, c.INDEX_NAME
            FROM ALL_CONSTRAINTS c
            LEFT JOIN ALL_CONS_COLUMNS cc ON cc.OWNER = c.OWNER AND cc.CONSTRAINT_NAME = c.CONSTRAINT_NAME
            LEFT JOIN ALL_CONSTRAINTS rc ON rc.OWNER = c.R_OWNER AND rc.CONSTRAINT_NAME = c.R_CONSTRAINT_NAME
            LEFT JOIN ALL_CONS_COLUMNS rcc ON rcc.OWNER = rc.OWNER AND rcc.CONSTRAINT_NAME = rc.CONSTRAINT_NAME AND rcc.POSITION = cc.POSITION
            WHERE c.OWNER = {owner} AND c.TABLE_NAME = {tbl}
            ORDER BY c.CONSTRAINT_NAME, cc.POSITION", ct);
        foreach (var g in cons.GroupBy(r => Convert.ToString(r[0])!))
        {
            var first = g.First();
            var cols = g.Where(r => r[2] is not null && byName.ContainsKey(Convert.ToString(r[2])!)).Select(r => byName[Convert.ToString(r[2])!].Id).ToList();
            if (first[9] is not null) constraintIndexes.Add(Convert.ToString(first[9])!);
            switch (Convert.ToString(first[1]))
            {
                case "P":
                    t.PrimaryKey = cols; t.PrimaryKeyName = g.Key;
                    break;
                case "U":
                    t.Indexes.Add(new IndexDesign { Name = g.Key, OriginalName = g.Key, Kind = IndexKind.Unique, IsConstraint = true,
                        Columns = cols.Select(id => new IndexColumn { ColumnId = id }).ToList() });
                    break;
                case "C":
                    var cond = Convert.ToString(first[4]) ?? "";
                    // 非空约束在达梦里也以检查约束形式出现，已经体现在「不是 null」上，不重复列出
                    if (!Regex.IsMatch(cond, @"^""?\w+""?\s+IS\s+NOT\s+NULL$", RegexOptions.IgnoreCase))
                        t.Checks.Add(new CheckDesign { Name = g.Key, OriginalName = g.Key, Expression = cond });
                    break;
                case "R":
                    t.ForeignKeys.Add(new ForeignKeyDesign
                    {
                        Name = g.Key, OriginalName = g.Key, Columns = cols,
                        RefSchema = Convert.ToString(first[5]) is { } ro && !ro.Equals(schema, StringComparison.OrdinalIgnoreCase) ? ro : "",
                        RefTable = Convert.ToString(first[6]) ?? "",
                        RefColumns = g.Select(r => Convert.ToString(r[7]) ?? "").ToList(),
                        OnDelete = Convert.ToString(first[8]) is "NO ACTION" or null ? "" : Convert.ToString(first[8])!
                    });
                    break;
            }
        }

        foreach (var g in (await Rows(conn, $@"
            SELECT i.INDEX_NAME, i.UNIQUENESS, ic.COLUMN_NAME, ic.DESCEND
            FROM ALL_INDEXES i JOIN ALL_IND_COLUMNS ic ON ic.INDEX_OWNER = i.OWNER AND ic.INDEX_NAME = i.INDEX_NAME
            WHERE i.TABLE_OWNER = {owner} AND i.TABLE_NAME = {tbl}
            ORDER BY i.INDEX_NAME, ic.COLUMN_POSITION", ct)).GroupBy(r => Convert.ToString(r[0])!))
        {
            if (constraintIndexes.Contains(g.Key)) continue;
            var ix = new IndexDesign { Name = g.Key, OriginalName = g.Key, Kind = Convert.ToString(g.First()[1]) == "UNIQUE" ? IndexKind.Unique : IndexKind.Normal };
            if (g.Any(r => !byName.ContainsKey(Convert.ToString(r[2]) ?? "")))
                ix.ReadOnlyDefinition = "函数索引（设计器暂不支持修改）";
            else
                ix.Columns = g.Select(r => new IndexColumn { ColumnId = byName[Convert.ToString(r[2])!].Id, Descending = Convert.ToString(r[3]) == "DESC" }).ToList();
            t.Indexes.Add(ix);
        }
        return t;
    }

    private static async Task<object?> Scalar(DbConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        var v = await cmd.ExecuteScalarAsync(ct);
        return v is DBNull ? null : v;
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

    // ================= 生成 =================

    private string DefaultClause(ColumnDesign c) => c.DefaultKind switch
    {
        DefaultKind.Text => Regex.IsMatch(c.DefaultValue, @"^-?\d+(\.\d+)?$") && DataTypeSpec.Find(DataTypes, c.Type)?.Category is TypeCategory.Integer or TypeCategory.Decimal
            ? c.DefaultValue : Lit(c.DefaultValue),
        DefaultKind.Expression => c.DefaultValue.Trim(),
        DefaultKind.Null => "NULL",
        _ => ""
    };

    private string ColumnDefinition(ColumnDesign c, bool withNotNull = true)
    {
        var sql = $"{Q(c.Name.Trim())} {TypeText(c)}";
        if (c.AutoIncrement) sql += " IDENTITY(1, 1)";
        else if (c.DefaultKind is DefaultKind.Text or DefaultKind.Expression) sql += $" DEFAULT {DefaultClause(c)}";
        if (withNotNull && c.NotNull) sql += " NOT NULL";
        return sql;
    }

    private string ForeignKeyDefinition(TableDesign t, ForeignKeyDesign fk)
    {
        var refTable = Driver.QualifiedName(fk.RefSchema.Trim().Length > 0 ? fk.RefSchema.Trim() : t.Schema, fk.RefTable);
        var sql = $"CONSTRAINT {Q(fk.Name.Trim().Length > 0 ? fk.Name.Trim() : $"FK_{t.Name}_{fk.RefTable}")} FOREIGN KEY ({Cols(t, fk.Columns)}) REFERENCES {refTable} ({string.Join(", ", fk.RefColumns.Select(Q))})";
        if (fk.OnDelete.Trim().Length > 0) sql += $" ON DELETE {fk.OnDelete.Trim()}";
        return sql;
    }

    private string CreateIndex(TableDesign t, string tableName, IndexDesign ix) =>
        $"CREATE {(ix.Kind == IndexKind.Unique ? "UNIQUE " : "")}INDEX {Driver.QualifiedName(t.Schema, ix.Name.Trim())} ON {TableRef(t, tableName)} " +
        $"({string.Join(", ", ix.Columns.Select(c => Q(t.ColumnName(c.ColumnId)) + (c.Descending ? " DESC" : "")))})";

    public override DesignScript BuildScript(TableDesign? o, TableDesign d)
    {
        var script = new DesignScript { Transactional = false };
        script.Notes.Add("达梦的表结构修改按不可回滚处理，逐条执行，失败即停。");
        var s = script.Statements;
        var name = d.Name.Trim();

        if (o is null)
        {
            var lines = d.Columns.Select(c => "  " + ColumnDefinition(c)).ToList();
            if (d.PrimaryKey.Count > 0) lines.Add($"  CONSTRAINT {Q(d.PrimaryKeyName.Trim().Length > 0 ? d.PrimaryKeyName.Trim() : $"PK_{name}")} PRIMARY KEY ({Cols(d, d.PrimaryKey)})");
            lines.AddRange(d.Checks.Select(c => $"  {(c.Name.Trim().Length > 0 ? $"CONSTRAINT {Q(c.Name.Trim())} " : "")}CHECK ({c.Expression.Trim()})"));
            s.Add($"CREATE TABLE {TableRef(d, name)} (\n{string.Join(",\n", lines)}\n)");
            foreach (var ix in d.Indexes.Where(i => i.ReadOnlyDefinition is null)) s.Add(CreateIndex(d, name, ix));
            foreach (var fk in d.ForeignKeys) s.Add($"ALTER TABLE {TableRef(d, name)} ADD {ForeignKeyDefinition(d, fk)}");
            if (d.Comment.Length > 0) s.Add($"COMMENT ON TABLE {TableRef(d, name)} IS {Lit(d.Comment)}");
            foreach (var c in d.Columns.Where(c => c.Comment.Length > 0))
                s.Add($"COMMENT ON COLUMN {TableRef(d, name)}.{Q(c.Name.Trim())} IS {Lit(c.Comment)}");
            return script;
        }

        var table = TableRef(o, o.OriginalName!);
        var cols = Pair(o.Columns, d.Columns, c => c.Id);
        var idx = Pair(o.Indexes, d.Indexes, i => i.Id);
        var fks = Pair(o.ForeignKeys, d.ForeignKeys, f => f.Id);
        var checks = Pair(o.Checks, d.Checks, c => c.Id);
        var changedIdx = idx.Common.Where(p => p.New.ReadOnlyDefinition is null && !SameIndex(o, p.Old, d, p.New)).ToList();
        var changedFk = fks.Common.Where(p => !SameForeignKey(o, p.Old, d, p.New)).ToList();
        var changedCk = checks.Common.Where(p => !SameCheck(p.Old, p.New)).ToList();
        var pkChanged = !o.PrimaryKey.SequenceEqual(d.PrimaryKey);

        foreach (var f in fks.Removed.Concat(changedFk.Select(p => p.Old))) s.Add($"ALTER TABLE {table} DROP CONSTRAINT {Q(f.OriginalName!)}");
        foreach (var c in checks.Removed.Concat(changedCk.Select(p => p.Old))) s.Add($"ALTER TABLE {table} DROP CONSTRAINT {Q(c.OriginalName!)}");
        foreach (var i in idx.Removed.Concat(changedIdx.Select(p => p.Old)))
            s.Add(i.IsConstraint ? $"ALTER TABLE {table} DROP CONSTRAINT {Q(i.OriginalName!)}" : $"DROP INDEX {Driver.QualifiedName(o.Schema, i.OriginalName!)}");
        if (pkChanged && o.PrimaryKey.Count > 0) s.Add($"ALTER TABLE {table} DROP PRIMARY KEY");
        foreach (var c in cols.Removed) s.Add($"ALTER TABLE {table} DROP COLUMN {Q(c.OriginalName!)}");

        foreach (var (old, c) in cols.Common)
        {
            var colName = Q(c.Name.Trim());
            if (old.Name != c.Name.Trim()) s.Add($"ALTER TABLE {table} RENAME COLUMN {Q(old.OriginalName!)} TO {colName}");
            if (old.AutoIncrement && !c.AutoIncrement) s.Add($"ALTER TABLE {table} DROP IDENTITY");
            if (!old.AutoIncrement && c.AutoIncrement) s.Add($"ALTER TABLE {table} ADD COLUMN {colName} IDENTITY(1, 1)");

            var typeChanged = NormalizeType(old.Type) != NormalizeType(c.Type) || !SameText(old.Length, c.Length) || !SameText(old.Scale, c.Scale);
            if (typeChanged && !c.AutoIncrement)
                s.Add($"ALTER TABLE {table} MODIFY {Q(c.Name.Trim())} {TypeText(c)}");
            if (!c.AutoIncrement && !SameDefault(old, c))
            {
                if (c.DefaultKind is DefaultKind.Text or DefaultKind.Expression)
                    s.Add($"ALTER TABLE {table} ALTER COLUMN {colName} SET DEFAULT {DefaultClause(c)}");
                else
                {
                    s.Add($"ALTER TABLE {table} ALTER COLUMN {colName} DROP DEFAULT");
                    if (c.NotNull) s.Add($"ALTER TABLE {table} ALTER COLUMN {colName} SET NOT NULL");   // DROP DEFAULT 会连带去掉非空
                }
            }
            if (old.NotNull != c.NotNull)
                s.Add($"ALTER TABLE {table} ALTER COLUMN {colName} SET {(c.NotNull ? "NOT NULL" : "NULL")}");
        }

        foreach (var c in cols.Added)
        {
            s.Add($"ALTER TABLE {table} ADD COLUMN {ColumnDefinition(c, withNotNull: false)}");
            if (c.NotNull && !c.AutoIncrement) s.Add($"ALTER TABLE {table} ALTER COLUMN {Q(c.Name.Trim())} SET NOT NULL");
        }

        if (pkChanged && d.PrimaryKey.Count > 0)
            s.Add($"ALTER TABLE {table} ADD CONSTRAINT {Q($"PK_{d.Name.Trim()}")} PRIMARY KEY ({Cols(d, d.PrimaryKey)})");
        foreach (var i in idx.Added.Concat(changedIdx.Select(p => p.New)).Where(i => i.ReadOnlyDefinition is null))
            s.Add(i.IsConstraint
                ? $"ALTER TABLE {table} ADD CONSTRAINT {Q(i.Name.Trim())} UNIQUE ({string.Join(", ", i.Columns.Select(c => Q(d.ColumnName(c.ColumnId))))})"
                : CreateIndex(d, o.OriginalName!, i));
        foreach (var c in checks.Added.Concat(changedCk.Select(p => p.New)))
            s.Add($"ALTER TABLE {table} ADD {(c.Name.Trim().Length > 0 ? $"CONSTRAINT {Q(c.Name.Trim())} " : "")}CHECK ({c.Expression.Trim()})");
        foreach (var f in fks.Added.Concat(changedFk.Select(p => p.New))) s.Add($"ALTER TABLE {table} ADD {ForeignKeyDefinition(d, f)}");

        if (o.Comment != d.Comment) s.Add($"COMMENT ON TABLE {table} IS {Lit(d.Comment)}");
        foreach (var c in cols.Common.Where(p => p.Old.Comment != p.New.Comment).Select(p => p.New).Concat(cols.Added.Where(c => c.Comment.Length > 0)))
            s.Add($"COMMENT ON COLUMN {table}.{Q(c.Name.Trim())} IS {Lit(c.Comment)}");

        if (o.OriginalName != name) s.Add($"ALTER TABLE {table} RENAME TO {Q(name)}");
        return script;
    }
}
