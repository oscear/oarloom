using System.Data.Common;
using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Oarloom.App.Models;
using Oarloom.App.Services;
using Oarloom.App.ViewModels;
using Oarloom.App.ViewModels.Tabs;
using Oarloom.App.Views;
using Oarloom.Core.Abstractions;
using Oarloom.Core.Export;
using Oarloom.Core.Import;

/// <summary>第二批工具类功能：复制表、在数据库中查找、运行 SQL 文件、导入向导、历史日志窗口。</summary>
static class ToolChecks
{
    public static int Run(MainViewModel vm, Window win, string outDir, string tag, ObjectNode users)
    {
        var k = new Kit(win, outDir, tag + "-tools");
        var profile = users.Profile!;
        var engine = profile.Engine;
        var container = users.Container!;
        var drv = Oarloom.Core.Drivers.DriverRegistry.Get(engine);
        string T(string name) => drv.QualifiedName(users.Schema, name);
        var dir = Path.Combine(outDir, "files");
        Directory.CreateDirectory(dir);

        async Task<object?> Scalar(string sql)
        {
            await using var c = await ConnectionManager.OpenDedicatedAsync(profile, users.Database);
            await using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            return await cmd.ExecuteScalarAsync();
        }
        async Task Exec(string sql)
        {
            await using var c = await ConnectionManager.OpenDedicatedAsync(profile, users.Database);
            foreach (var s in Oarloom.Core.Query.SqlSplitter.Split(sql, Oarloom.Core.Query.SqlDialect.For(engine)))
            {
                await using var cmd = c.CreateCommand();
                cmd.CommandText = s;
                await cmd.ExecuteNonQueryAsync();
            }
        }
        long Count(string table) => Convert.ToInt64(Kit.Wait(Scalar($"SELECT COUNT(*) FROM {T(table)}")) ?? -1);
        void Drop(params string[] tables)
        {
            foreach (var t in tables)
                Kit.Wait(Exec(engine == DbEngine.Sqlite ? $"DROP TABLE IF EXISTS {T(t)}" : $"DROP TABLE IF EXISTS {T(t)}"));
        }
        Drop("users_copy1", "users_copy2", "script_t", "imp_target", "imp_new", "imp_xlsx");
        Kit.Wait(container.RefreshAsync());
        var usersNode = Kit.Wait(MainViewModel.FindTableNodeAsync(container, "users"))!;
        var total = Count("users");

        // ---------- 复制表 ----------
        var copyName = Kit.Wait(vm.CopyTableAsync(usersNode, withData: true));
        k.Check(copyName == "users_copy1" && Count("users_copy1") == total, $"复制表（结构和数据）→ {copyName}（{Count("users_copy1")}/{total} 行）");
        var copy2 = Kit.Wait(vm.CopyTableAsync(usersNode, withData: false));
        k.Check(copy2 == "users_copy2" && Count("users_copy2") == 0, $"复制表（仅结构）→ {copy2}，再复制时名字递增");
        // 复制出来的表主键、自增都能用：插一行不指定 id
        var insertOk = true;
        try { Kit.Wait(Exec($"INSERT INTO {T("users_copy1")} (name, email, age) VALUES ('复制后新增', 'copy@example.test', 1)")); }
        catch { insertOk = false; }
        var maxOrig = Convert.ToInt64(Kit.Wait(Scalar($"SELECT MAX(id) FROM {T("users")}")));
        var newId = Convert.ToInt64(Kit.Wait(Scalar($"SELECT id FROM {T("users_copy1")} WHERE email = 'copy@example.test'")));
        k.Check(insertOk && newId == maxOrig + 1, $"复制出的表自增 / 主键可用（新 id {newId}，原表最大 {maxOrig}）");
        var dupRejected = false;
        try { Kit.Wait(Exec($"INSERT INTO {T("users_copy1")} (id, name) VALUES (1, 'dup')")); }
        catch { dupRejected = true; }
        k.Check(dupRejected || Convert.ToInt64(Kit.Wait(Scalar($"SELECT COUNT(*) FROM {T("users_copy1")} WHERE id = 1"))) == 1, "复制出的表保留主键约束");
        var treeHasCopy = container.Children.First(c => c.Kind == DbObjectKind.TableFolder).Children.Any(c => c.Name == "users_copy2");
        k.Check(treeHasCopy, "复制后对象树里出现新表");

        // ---------- 在数据库中查找 ----------
        vm.FindInDatabase(container);
        Kit.Settle(20);
        var find = (FindInDatabaseTab)vm.SelectedTab!;
        var findView = win.GetVisualDescendants().OfType<FindInDatabaseView>().First(v => v.DataContext == find);
        var needle = engine == DbEngine.Sqlite ? "王芳1" : "用户12";
        var searchBox = findView.GetVisualDescendants().OfType<TextBox>().First(t => t.Name == "SearchBox");
        k.Click(searchBox);
        k.Type(needle);
        k.Key(Key.Enter);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while ((find.IsBusy || find.Results.Count == 0) && sw.ElapsedMilliseconds < 60000) Kit.Settle(5);
        var hit = find.Results.FirstOrDefault(r => r.Table == "users");
        var expected = Convert.ToInt64(Kit.Wait(Scalar($"SELECT COUNT(*) FROM {T("users")} WHERE name LIKE '%{needle}%' OR email LIKE '%{needle}%'")));
        k.Check(hit is not null && hit.Count == expected, $"查找数据「{needle}」：users 表 {hit?.Count} 条（应为 {expected}），{find.StatusText}");
        k.Check(find.Results.Any(r => r.Table == "users_copy1"), "复制出的表里也找到");
        k.Shot("01-find-data");
        if (hit is not null)
        {
            find.SelectedResult = hit;
            Kit.Settle(5);
            var grid = findView.GetVisualDescendants().OfType<DataGrid>().First();
            var row = grid.GetVisualDescendants().OfType<DataGridRow>().FirstOrDefault(r => Equals(r.DataContext, hit));
            if (row is not null) k.DoubleClick(row); else Kit.Wait(find.OpenCommand.ExecuteAsync(hit));
            sw.Restart();
            while (vm.SelectedTab is not TableDataTab && sw.ElapsedMilliseconds < 20000) Kit.Settle(5);
            Kit.Settle(30);
            var dataTab = vm.SelectedTab as TableDataTab;
            k.Check(dataTab is { TableName: "users" } && dataTab.Rows.Count == Math.Min(expected, 1000) && dataTab.ActiveWhere.Contains("LIKE"),
                $"双击结果打开表并带上条件（{dataTab?.Rows.Count} 行，条件 {dataTab?.ActiveWhere}）");
            if (dataTab is not null) Kit.Wait(vm.CloseTabAsync(dataTab));
        }
        vm.SelectedTab = find;
        Kit.Settle(10);
        find.SearchData = false;
        find.Text = "EMAIL";
        Kit.Wait(find.SearchAsync());
        k.Check(find.Results.Count(r => r.Kind == "字段" && r.Detail.StartsWith("email")) >= 3, $"查找结构「EMAIL」（不区分大小写）：{string.Join("，", find.Results.Select(r => r.Table + "." + r.Detail.Split(' ')[0]))}");
        find.CaseSensitive = true;
        Kit.Wait(find.SearchAsync());
        k.Check(find.Results.Count == 0, "区分大小写时找不到「EMAIL」");
        Kit.Wait(vm.CloseTabAsync(find));

        // ---------- 运行 SQL 文件 ----------
        var script = new StringBuilder();
        script.AppendLine("-- Oarloom 运行 SQL 文件测试");
        script.AppendLine($"CREATE TABLE {T("script_t")} (id int PRIMARY KEY, name varchar(50));");
        for (var i = 1; i <= 300; i++) script.AppendLine($"INSERT INTO {T("script_t")} VALUES ({i}, '中文名称{i};含分号');");
        switch (engine)
        {
            case DbEngine.MySql:
                script.AppendLine("DROP PROCEDURE IF EXISTS p_script;");
                script.AppendLine("DELIMITER $$");
                script.AppendLine("CREATE PROCEDURE p_script() BEGIN UPDATE script_t SET name = '过程改的' WHERE id = 1; SELECT 1; END$$");
                script.AppendLine("DELIMITER ;");
                script.AppendLine("CALL p_script();");
                break;
            case DbEngine.PostgreSql:
                script.AppendLine("CREATE OR REPLACE FUNCTION f_script() RETURNS void AS $$ BEGIN UPDATE script_t SET name = '过程改的' WHERE id = 1; END; $$ LANGUAGE plpgsql;");
                script.AppendLine("SELECT f_script();");
                break;
            default:
                script.AppendLine("CREATE TRIGGER tr_script AFTER INSERT ON script_t BEGIN UPDATE script_t SET name = '过程改的' WHERE id = 1; END;");
                script.AppendLine("INSERT INTO script_t VALUES (301, 'x');");
                break;
        }
        var sqlFile = Path.Combine(dir, $"{tag}-script.sql");
        File.WriteAllText(sqlFile, script.ToString(), TextEncodings.Get("GBK"));
        var runner = new RunSqlFileViewModel(profile, users.Database, users.Schema) { FilePath = sqlFile };
        var runWindow = new RunSqlFileWindow(runner);
        runWindow.Show(win);
        Kit.Settle(10);
        var startButton = runWindow.GetVisualDescendants().OfType<Button>().First(b => (b.Content as string) == "开始");
        new Kit(runWindow, outDir, tag).Click(startButton);
        sw.Restart();
        while (!runner.Finished && sw.ElapsedMilliseconds < 120000) Kit.Settle(5);
        var expectedStatements = engine switch { DbEngine.MySql => 304, DbEngine.PostgreSql => 303, _ => 303 };
        k.Check(runner.Succeeded && runner.Processed == expectedStatements && Count("script_t") == (engine == DbEngine.Sqlite ? 301 : 300)
                && Convert.ToString(Kit.Wait(Scalar($"SELECT name FROM {T("script_t")} WHERE id = 1"))) == "过程改的"
                && Convert.ToString(Kit.Wait(Scalar($"SELECT name FROM {T("script_t")} WHERE id = 2"))) == "中文名称2;含分号",
            $"运行 GBK 编码的 SQL 文件（含{(engine == DbEngine.MySql ? " DELIMITER 过程" : engine == DbEngine.PostgreSql ? " $$ 函数" : "触发器")}）：{runner.Processed} 条，错误 {runner.Errors}，进度 {runner.Progress:F0}%");
        SaveWindow(runWindow, Path.Combine(outDir, $"{tag}-tools-02-run-sql-file.png"));
        runWindow.Close();

        var bad = Path.Combine(dir, $"{tag}-bad.sql");
        File.WriteAllText(bad, $"INSERT INTO {T("script_t")} VALUES (1001, 'a');\nINSERT INTO no_such_table VALUES (1);\nINSERT INTO {T("script_t")} VALUES (1002, 'b');\n");
        var r2 = new RunSqlFileViewModel(profile, users.Database, users.Schema) { FilePath = bad, ContinueOnError = true };
        Kit.Wait(r2.StartAsync());
        k.Check(r2.Errors == 1 && r2.Processed == 3 && Count("script_t") >= 302 && r2.Log.Contains("第 2 行"), $"遇到错误继续（错误 {r2.Errors}，日志含行号）");
        var r3 = new RunSqlFileViewModel(profile, users.Database, users.Schema) { FilePath = bad.Replace("bad", "bad2"), SingleTransaction = true };
        File.WriteAllText(r3.FilePath, $"INSERT INTO {T("script_t")} VALUES (2001, 'a');\nINSERT INTO no_such_table VALUES (1);\n");
        Kit.Wait(r3.StartAsync());
        k.Check(!r3.Succeeded && Convert.ToInt64(Kit.Wait(Scalar($"SELECT COUNT(*) FROM {T("script_t")} WHERE id = 2001"))) == 0, "单个事务中出错停止：之前的语句已回滚");

        // ---------- 导入向导：CSV 导入已有表 ----------
        Kit.Wait(Exec($"CREATE TABLE {T("imp_target")} (id int PRIMARY KEY, name varchar(50), amount decimal(10,2), created_on date)"));
        Kit.Wait(Exec($"INSERT INTO {T("imp_target")} VALUES (1, '旧值', 1.00, NULL)"));
        var csv = Path.Combine(dir, $"{tag}-import.csv");
        File.WriteAllText(csv, "ID,Name,Amount,Created On,Extra\n1,\"张三,新\",12.50,2026-01-02,x\n2,李四,,2026-02-03,y\n3,\"王五\"\"引号\",7,,z\n", TextEncodings.Get("GBK"));
        Kit.Wait(container.RefreshAsync());
        var wizard = BuildWizard(vm, container, "imp_target");
        var wizardWindow = new ImportWizard(wizard);
        wizardWindow.Show(win);
        Kit.Settle(10);
        wizard.FilePath = csv;
        Button Btn(string text) => wizardWindow.GetVisualDescendants().OfType<Button>().First(b => (b.Content as string) == text && b.IsEffectivelyVisible);
        var wk = new Kit(wizardWindow, outDir, tag);
        wk.Click(Btn("下一步 >"));
        Kit.Settle(20);
        k.Check(wizard.Step == 1 && wizard.SourceColumns.SequenceEqual(new[] { "ID", "Name", "Amount", "Created On", "Extra" }) && wizard.PreviewRows.Count == 3,
            $"读取 GBK CSV 并预览（{string.Join(",", wizard.SourceColumns)}；{wizard.PreviewInfo}）");
        SaveWindow(wizardWindow, Path.Combine(outDir, $"{tag}-tools-03-import-preview.png"));
        wk.Click(Btn("下一步 >"));
        Kit.Settle(10);
        k.Check(wizard.Step == 2 && wizard.UseExistingTable && wizard.SelectedTable == "imp_target", "目标表默认选中当前表");
        wk.Click(Btn("下一步 >"));
        Kit.Settle(20);
        var mapped = wizard.Fields.Select(f => $"{f.SourceName}→{f.Target}{(f.IsKey ? "🔑" : "")}").ToList();
        k.Check(wizard.Step == 3 && wizard.Fields[0].Target == "id" && wizard.Fields[0].IsKey && wizard.Fields[3].Target == "created_on" && wizard.Fields[4].IsIgnored,
            $"按名称自动匹配字段并带出主键（{string.Join("，", mapped)}）");
        SaveWindow(wizardWindow, Path.Combine(outDir, $"{tag}-tools-04-import-mapping.png"));
        wk.Click(Btn("下一步 >"));
        Kit.Settle(10);
        wizard.Mode = ImportMode.AppendUpdate;
        Kit.Settle(5);
        wk.Click(Btn("开始"));
        sw.Restart();
        while (!wizard.Finished && sw.ElapsedMilliseconds < 60000) Kit.Settle(5);
        SaveWindow(wizardWindow, Path.Combine(outDir, $"{tag}-tools-05-import-done.png"));
        k.Check(wizard.LastStats is { Updated: 1, Inserted: 2, Errors: 0 }
                && Convert.ToString(Kit.Wait(Scalar($"SELECT name FROM {T("imp_target")} WHERE id = 1"))) == "张三,新"
                && Convert.ToString(Kit.Wait(Scalar($"SELECT name FROM {T("imp_target")} WHERE id = 3"))) == "王五\"引号"
                && Kit.Wait(Scalar($"SELECT amount FROM {T("imp_target")} WHERE id = 2")) is null or DBNull,
            $"追加或更新导入（{wizard.StatsText}）");
        wizardWindow.Close();

        // ---------- 导入向导：Excel 新建表 ----------
        var xlsx = Path.Combine(dir, $"{tag}-import.xlsx");
        using (var fs = File.Create(xlsx))
        {
            var w = new XlsxWriter(fs, new ExportOptions(), "订单");
            Kit.Wait(w.BeginAsync(new[] { new ResultColumn("订单号", "text", typeof(string), null), new ResultColumn("金额", "decimal", typeof(decimal), null), new ResultColumn("编号", "text", typeof(string), null) }));
            for (var i = 1; i <= 120; i++) Kit.Wait(w.WriteRowAsync(new object?[] { $"SO{i:0000}", i * 1.25m, $"00{i}" }));
            Kit.Wait(w.EndAsync());
            Kit.Wait(w.DisposeAsync().AsTask());
        }
        var w2 = BuildWizard(vm, container, null);
        w2.FilePath = xlsx;
        Kit.Wait(w2.NextAsync());
        Kit.Wait(w2.NextAsync());
        w2.UseExistingTable = false;
        w2.NewTableName = "imp_xlsx";
        Kit.Wait(w2.NextAsync());
        var types = string.Join("，", w2.Fields.Select(f => $"{f.SourceName}:{f.Type}"));
        k.Check(w2.IsExcel && w2.Sheet == "订单" && w2.Fields.Count == 3 && w2.Fields[2].Type.Contains(engine == DbEngine.Sqlite ? "TEXT" : "char", StringComparison.OrdinalIgnoreCase),
            $"Excel 新建表：推断类型（{types}）");
        w2.Fields[0].IsKey = true;
        Kit.Wait(w2.NextAsync());
        Kit.Wait(w2.StartAsync());
        k.Check(w2.LastStats?.Inserted == 120 && Count("imp_xlsx") == 120
                && Convert.ToString(Kit.Wait(Scalar($"SELECT {drv.QuoteIdentifier("编号")} FROM {T("imp_xlsx")} WHERE {drv.QuoteIdentifier("订单号")} = 'SO0007'"))) == "007",
            $"Excel 导入到新表 120 行，编号保留前导 0（{w2.StatsText}）");

        // 删除模式 + 没有主键时不允许
        var w3 = BuildWizard(vm, container, "imp_target");
        w3.FilePath = csv;
        Kit.Wait(w3.NextAsync()); Kit.Wait(w3.NextAsync()); Kit.Wait(w3.NextAsync());
        foreach (var f in w3.Fields) f.IsKey = false;
        Kit.Wait(w3.NextAsync());
        k.Check(!w3.HasKey && w3.Mode == ImportMode.Append, "没勾主键时导入模式只能追加 / 复制");
        w3.BackCommand.Execute(null);
        w3.Fields[0].IsKey = true;
        Kit.Wait(w3.NextAsync());
        w3.Mode = ImportMode.Delete;
        Kit.Wait(w3.StartAsync());
        k.Check(w3.LastStats?.Deleted == 3 && Count("imp_target") == 0, $"删除模式（{w3.StatsText}）");

        // ---------- 历史日志窗口 ----------
        k.Key(Key.L, KeyModifiers.Control);
        Kit.Settle(20);
        var history = vm.SelectedTab as HistoryTab;
        var historyView = win.GetVisualDescendants().OfType<HistoryView>().FirstOrDefault(v => v.DataContext == history);
        k.Check(history is not null && historyView is not null && historyView.EditorText.Contains("imp_xlsx") && historyView.EditorText.Contains("CREATE TABLE"),
            $"Ctrl+L 打开历史日志（{history?.StatusText}）");
        k.Shot("06-history");
        if (history is not null)
        {
            HistoryLog.Add(profile, users.Database, "SELECT '实时追加' AS marker", TimeSpan.Zero);
            Kit.Settle(10);
            k.Check(historyView!.EditorText.Contains("实时追加"), "新执行的语句实时追加到历史日志");
            history.Search = "实时追加";
            Kit.Settle(10);
            k.Check(historyView.EditorText.Contains("实时追加") && !historyView.EditorText.Contains("imp_xlsx"), $"历史日志搜索（{history.StatusText}）");
            Kit.Wait(vm.CloseTabAsync(history));
        }

        Drop("users_copy1", "users_copy2", "script_t", "imp_target", "imp_new", "imp_xlsx");
        if (engine == DbEngine.MySql) Kit.Wait(Exec("DROP PROCEDURE IF EXISTS p_script"));
        if (engine == DbEngine.PostgreSql) Kit.Wait(Exec("DROP FUNCTION IF EXISTS f_script()"));
        return k.Failures;
    }

    private static ImportWizardViewModel BuildWizard(MainViewModel vm, ObjectNode container, string? table)
    {
        ImportWizardViewModel? captured = null;
        var previous = vm.ShowImportWizard;
        vm.ShowImportWizard = w => { captured = w; return Task.CompletedTask; };
        var node = table is null ? container : Kit.Wait(MainViewModel.FindTableNodeAsync(container, table));
        Kit.Wait(vm.ImportWizardAsync(node));
        vm.ShowImportWizard = previous;
        return captured!;
    }

    private static void SaveWindow(Window w, string path)
    {
        Kit.Settle(5);
        var frame = Avalonia.Headless.HeadlessWindowExtensions.CaptureRenderedFrame(w);
        if (frame is null) return;
        using var fs = File.Create(path);
        frame.Save(fs, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
    }
}
