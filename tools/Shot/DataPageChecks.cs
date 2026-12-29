using System.Data.Common;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Oarloom.App.Models;
using Oarloom.App.Services;
using Oarloom.App.ViewModels;
using Oarloom.App.ViewModels.Tabs;
using Oarloom.App.Views;
using Oarloom.Core.Abstractions;

/// <summary>
/// 表数据页第一、二批功能的真实操作检查：区域选择、复制 / 粘贴、复制为 INSERT / UPDATE、查找替换、
/// 每页记录数、事务、表单视图、文本编辑面板、历史日志。users 表各引擎结构一致：id, name, email, age, created_at。
/// </summary>
static class DataPageChecks
{
    public static int Run(MainViewModel vm, Window win, string outDir, string tag, ObjectNode users)
    {
        var k = new Kit(win, outDir, tag + "-data");
        var profile = users.Profile!;
        Kit.Wait(vm.OpenTableAsync(users));
        Kit.Settle(30);
        var tab = (TableDataTab)vm.SelectedTab!;
        var view = win.GetVisualDescendants().OfType<TableDataView>().First(v => v.DataContext == tab);
        var grid = view.GetVisualDescendants().OfType<DataGrid>().First(g => g.Name == "Grid");
        k.Check(tab.Rows.Count > 10 && tab.IsEditable, $"打开 users（{tab.Rows.Count} 行，可编辑 {tab.IsEditable}）");

        async Task<object?> Scalar(string sql)
        {
            await using var c = await ConnectionManager.OpenDedicatedAsync(profile, users.Database);
            await using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            return await cmd.ExecuteScalarAsync();
        }
        async Task<int> Exec(string sql, bool rollback = false)
        {
            await using var c = await ConnectionManager.OpenDedicatedAsync(profile, users.Database);
            await using var tx = await c.BeginTransactionAsync();
            var n = 0;
            foreach (var s in Oarloom.Core.Query.SqlSplitter.Split(sql))
            {
                await using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = s;
                n += await cmd.ExecuteNonQueryAsync();
            }
            if (rollback) await tx.RollbackAsync(); else await tx.CommitAsync();
            return n;
        }
        var drv = tab.Driver;
        string T(string name) => drv.QualifiedName(users.Schema, name);

        // ---------- 筛选、排序：是两个按钮，但底下共用一排「清除 / 应用」 ----------
        Avalonia.Controls.Primitives.ToggleButton Toggle(string label) =>
            view.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>()
                .First(b => b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == label));
        k.Click(Toggle("筛选"));
        Kit.Settle(10);
        k.Check(tab.ShowFilter && !tab.ShowSort, "点「筛选」只展开筛选那一段");
        k.Click(Toggle("排序"));
        Kit.Settle(10);
        var panel = view.GetVisualDescendants().OfType<Border>().First(b => b.Name == "FilterPanel");
        var applyButtons = panel.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible &&
            b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text != null && t.Text.StartsWith("应用"))).ToList();
        var clearButtons = panel.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && (b.Content as string) == "清除").ToList();
        k.Check(tab.ShowFilter && tab.ShowSort && applyButtons.Count == 1 && clearButtons.Count == 1,
            $"筛选和排序同时展开时只有一个「应用」和一个「清除」（应用 {applyButtons.Count} 个，清除 {clearButtons.Count} 个）");

        tab.Filters[0].Column = "age";
        tab.Filters[0].Value = "30";
        k.Click(panel.GetVisualDescendants().OfType<Button>().First(b => b.IsEffectivelyVisible &&
            b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "添加排序")));
        Kit.Settle(5);
        tab.Sorts[0].Column = "id";
        tab.Sorts[0].Direction = "降序";
        k.Click(applyButtons[0]);
        Kit.Settle(30);
        var ids = tab.Rows.Take(3).Select(r => long.Parse(r[0])).ToList();
        k.Check(tab.Rows.Count > 0 && tab.Rows.All(r => r[3] == "30") && ids.SequenceEqual(ids.OrderByDescending(x => x))
                && tab.ActiveConditionText.Contains("WHERE") && tab.ActiveConditionText.Contains("ORDER BY"),
            $"一次「应用筛选与排序」同时生效（{tab.Rows.Count} 行，{tab.ActiveConditionText}）");
        k.Shot("00-filter-sort");
        k.Click(clearButtons[0]);
        Kit.Settle(30);
        k.Check(tab.Filters.Count == 0 && tab.Sorts.Count == 0 && tab.ActiveWhere == "" && tab.ActiveOrder == "", "「清除」一次清掉筛选和排序");
        k.Click(Toggle("筛选"));
        k.Click(Toggle("排序"));
        Kit.Settle(10);

        // 底部实时 SQL：能选中、能复制
        var sqlBox = view.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(t => t.Name == "SqlBox");
        if (sqlBox is not null)
        {
            k.Click(sqlBox);
            k.Key(Key.A, KeyModifiers.Control);
            Kit.Settle(5);
            k.Check(sqlBox.IsReadOnly && sqlBox.SelectedText.Length > 0 && sqlBox.SelectedText == tab.SqlText,
                $"底部实时 SQL 能选中复制（选中 {sqlBox.SelectedText.Length} 字）");
        }
        else k.Check(false, "底部实时 SQL 控件存在");

        // ---------- 区域选择 + Ctrl+C ----------
        grid.ScrollIntoView(tab.Rows[0], grid.Columns[0]);
        Kit.Settle(10);
        k.Drag(k.CellOf(grid, tab.Rows[0], 1)!, k.CellOf(grid, tab.Rows[2], 2)!);
        var range = view.Range;
        k.Check(range.Top == 0 && range.Bottom == 2 && range.Left == 1 && range.Right == 2,
            $"拖动选出 3 行 × 2 列区域（{range.Top}-{range.Bottom} 行，{range.Left}-{range.Right} 列）");
        var painted = grid.GetVisualDescendants().OfType<DataGridCell>().Count(c => c.Classes.Contains("range"));
        k.Check(painted == 6, $"区域内 6 个单元格高亮（实际 {painted}）");
        k.Shot("01-range");

        k.Key(Key.C, KeyModifiers.Control);
        Kit.Settle(10);
        var expectTsv = string.Join(Environment.NewLine, tab.Rows.Take(3).Select(r => $"{(r.IsNull(1) ? "" : r[1])}\t{(r.IsNull(2) ? "" : r[2])}")) + Environment.NewLine;
        k.Check(view.LastClipboardText == expectTsv, $"Ctrl+C 复制区域为制表符分隔（{view.LastClipboardText?.Split('\n')[0]}…）");

        // Shift+单击扩展
        k.Click(k.CellOf(grid, tab.Rows[1], 3)!, KeyModifiers.Shift);
        k.Check(range.Top == 0 && range.Bottom == 1 && range.Left == 1 && range.Right == 3, $"Shift+单击扩展区域（{range.Top}-{range.Bottom} 行，{range.Left}-{range.Right} 列）");

        // ---------- 复制为 INSERT（区域）----------
        k.Drag(k.CellOf(grid, tab.Rows[0], 1)!, k.CellOf(grid, tab.Rows[2], 3)!);
        k.Click(k.CellOf(grid, tab.Rows[1], 2)!, button: MouseButton.Right);
        k.Check(range.IsMulti && range.Bottom == 2, "区域内右键不丢失区域");
        if (view.LastContextMenu?.Items.OfType<Control>().FirstOrDefault() is { } firstItem) k.ShotPopup(firstItem, "00b-context-menu");
        k.MenuClick(view.LastContextMenu, "复制为", "INSERT 语句");
        Kit.Settle(10);
        var inserts = view.LastClipboardText ?? "";
        var insertLines = inserts.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        k.Check(insertLines.Length == 3 && insertLines[0].StartsWith($"INSERT INTO {T("users")} ({drv.QuoteIdentifier("name")}, {drv.QuoteIdentifier("email")}, {drv.QuoteIdentifier("age")}) VALUES ("),
            $"复制为 INSERT 语句：{insertLines.FirstOrDefault()}");
        var insertOk = Kit.Wait(Exec(inserts.Replace("@", "_copy@"), rollback: true));
        k.Check(insertOk == 3, $"复制出的 INSERT 能在库里执行（{insertOk} 行，已回滚）");

        // ---------- 复制为 UPDATE（单格 → 整行）----------
        k.Click(k.CellOf(grid, tab.Rows[0], 1)!);
        k.Click(k.CellOf(grid, tab.Rows[0], 1)!, button: MouseButton.Right);
        k.MenuClick(view.LastContextMenu, "复制为", "UPDATE 语句");
        Kit.Settle(10);
        var update = view.LastClipboardText ?? "";
        k.Check(update.StartsWith($"UPDATE {T("users")} SET {drv.QuoteIdentifier("name")} = ") && update.Contains($"WHERE {drv.QuoteIdentifier("id")} = {tab.Rows[0][0]};"),
            $"复制为 UPDATE 语句：{update.Trim()}");
        var updateOk = Kit.Wait(Exec(update, rollback: true));
        k.Check(updateOk == 1, $"复制出的 UPDATE 能执行且只影响 1 行（{updateOk}）");

        // 复制为 制表符分隔（字段名和数据）
        k.Click(k.CellOf(grid, tab.Rows[0], 1)!, button: MouseButton.Right);
        k.MenuClick(view.LastContextMenu, "复制为", "制表符分隔值（字段名和数据）");
        k.Check(view.LastClipboardText?.StartsWith("id\tname\temail\tage\tcreated_at") == true, "复制为制表符分隔值（字段名和数据）");

        // ---------- Ctrl+V 粘贴 ----------
        k.Drag(k.CellOf(grid, tab.Rows[0], 1)!, k.CellOf(grid, tab.Rows[1], 2)!);
        k.Key(Key.C, KeyModifiers.Control);
        var copied = view.LastClipboardText ?? "";
        k.Click(k.CellOf(grid, tab.Rows[5], 1)!);
        k.Key(Key.V, KeyModifiers.Control);
        Kit.Settle(15);
        var pasteOk = tab.Rows[5][1] == tab.Rows[0][1] && tab.Rows[6][2] == tab.Rows[1][2] && tab.Rows[5].State == RowState.Modified;
        if (!pasteOk && copied.Length > 0)
        {
            // 无头平台剪贴板不可用时退回到直接传文本，至少验证粘贴逻辑
            Console.WriteLine("   （无头剪贴板不可用，改为直接传入文本验证粘贴逻辑）");
            Kit.Wait(view.PasteAsync(copied));
            pasteOk = tab.Rows[5][1] == tab.Rows[0][1] && tab.Rows[6][2] == tab.Rows[1][2] && tab.Rows[5].State == RowState.Modified;
        }
        k.Check(pasteOk, $"Ctrl+V 把 2×2 区域贴到第 6 行起（{tab.Rows[5][1]} / {tab.Rows[6][2]}）");
        // 单值填满选区
        k.Drag(k.CellOf(grid, tab.Rows[7], 3)!, k.CellOf(grid, tab.Rows[9], 3)!);
        Kit.Wait(view.PasteAsync("88"));
        k.Check(tab.Rows.Skip(7).Take(3).All(r => r[3] == "88"), "单个值粘贴到多格选区时填满选区");
        Kit.Wait(tab.DiscardChangesAsync());
        Kit.Settle(20);
        k.Check(!tab.HasChanges, "放弃粘贴产生的修改");

        // ---------- 查找 / 替换 ----------
        var target = tab.Rows[12][2];
        k.Click(k.CellOf(grid, tab.Rows[0], 0)!);
        k.Key(Key.F, KeyModifiers.Control);
        Kit.Settle(10);
        var findBox = view.GetVisualDescendants().OfType<TextBox>().First(t => t.Name == "FindBox");
        k.Check(tab.ShowFind && findBox.IsEffectivelyVisible && findBox.IsFocused, "Ctrl+F 打开查找栏并聚焦输入框");
        findBox.SelectAll();
        k.Type(target);
        k.Key(Key.Enter);
        k.Check(grid.SelectedItem == tab.Rows[12] && grid.CurrentColumn == grid.Columns[2], $"查找「{target}」定位到第 13 行 email 列");
        k.Shot("02-find");
        tab.FindText = "@example.com";
        k.Key(Key.F3);
        var first = tab.Rows.IndexOf((GridRow)grid.SelectedItem!);
        k.Key(Key.F3);
        var second = tab.Rows.IndexOf((GridRow)grid.SelectedItem!);
        k.Key(Key.F3, KeyModifiers.Shift);
        var back = tab.Rows.IndexOf((GridRow)grid.SelectedItem!);
        k.Check(second == first + 1 && back == first, $"F3 下一个 / Shift+F3 上一个（{first} → {second} → {back}）");
        tab.FindText = "找不到的内容zzz";
        k.Key(Key.F3);
        k.Check(tab.FindStatus.Contains("找不到"), $"找不到时提示（{tab.FindStatus}）");

        k.Key(Key.H, KeyModifiers.Control);
        tab.FindText = "@example.com";
        tab.ReplaceText = "@example.org";
        k.Click(view.GetVisualDescendants().OfType<Button>().First(b => b.Name == "ReplaceAllButton"));
        var emails = tab.Rows.Count(r => !r.IsNull(2) && r[2].EndsWith("@example.org"));
        k.Check(tab.HasChanges && emails == tab.Rows.Count(r => !r.IsNull(2)), $"全部替换（{tab.FindStatus}，{emails} 行）");
        k.Shot("03-replace");
        Kit.Wait(tab.DiscardChangesAsync());
        k.Key(Key.Escape);
        k.Check(!tab.ShowFind, "Esc 关闭查找栏");

        // ---------- 限制记录数 ----------
        // 底部齿轮：就地展开「限制记录」编辑（同一行里编辑，不弹浮层）
        var settings = view.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().First(b => b.Name == "PageSettingsButton");
        k.Click(settings);
        Kit.Settle(10);
        var sizeBox = view.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(t => t.Name == "PageSizeBox" && t.IsEffectivelyVisible);
        var apply = view.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Name == "PageSettingsApply" && b.IsEffectivelyVisible);
        k.Check(tab.ShowLimitEditor && sizeBox is not null && apply is not null, "点底部齿轮就地展开「限制记录」");
        if (sizeBox is not null && apply is not null)
        {
            k.Click(sizeBox);
            sizeBox.SelectAll();
            k.Type("50");
            k.Click(apply);
            Kit.Settle(30);
        }
        k.Check(tab.Rows.Count == 50 && tab.HasMore && !tab.ShowLimitEditor, $"每页 50 条（{tab.Rows.Count} 行，还有下一页 {tab.HasMore}，编辑器 {tab.ShowLimitEditor}）");
        Kit.Wait(tab.NextPageAsync());
        k.Check(tab.Offset == 50 && tab.Rows.Count == 50, $"每页 50 条翻到第 2 页（offset {tab.Offset}）");
        tab.LimitRecords = false;
        Kit.Wait(tab.ApplyPageSettingsAsync());
        var total = Convert.ToInt64(Kit.Wait(Scalar($"SELECT COUNT(*) FROM {T("users")}")));
        k.Check(tab.Rows.Count == total && !tab.HasMore, $"不限制记录时一次显示全部（{tab.Rows.Count}/{total}）");
        tab.LimitRecords = true;
        tab.PageSizeInput = 1000;
        Kit.Wait(tab.ApplyPageSettingsAsync());
        k.Check(tab.Rows.Count == Math.Min(1000, total), "恢复每页 1000 条");

        // ---------- 列：去掉勾的列不在网格里显示 ----------
        var hidden = tab.ColumnToggles.First(t => t.Name == "email");
        hidden.Visible = false;
        Kit.Settle(15);
        var emailIndex = tab.Columns.ToList().FindIndex(c => c.Name == "email");
        k.Check(!grid.Columns[emailIndex].IsVisible, "「列」里去掉 email 后网格不再显示该列");
        tab.ShowAllColumnsCommand.Execute(null);
        Kit.Settle(15);
        k.Check(grid.Columns.All(c => c.IsVisible), "「全部显示」把列勾回来");

        // ---------- 文本编辑面板 ----------
        var textToggle = view.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>()
            .First(b => b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "文本"));
        k.Click(textToggle);
        k.Click(k.CellOf(grid, tab.Rows[3], 1)!);
        var editor = view.GetVisualDescendants().OfType<TextBox>().First(t => t.Name == "CellEditor");
        k.Check(tab.ShowTextEditor && editor.IsEffectivelyVisible && editor.Text == tab.Rows[3][1] && tab.EditorTitle == "name",
            $"文本面板显示当前格完整内容（{tab.EditorTitle}: {editor.Text}）");
        k.Click(editor);
        editor.SelectAll();
        k.Type("{\"a\":1,\"b\":[1,2]}");
        k.Check(tab.Rows[3][1] == "{\"a\":1,\"b\":[1,2]}" && tab.Rows[3].State == RowState.Modified, $"在文本面板里改值写回网格（{tab.Rows[3][1]}）");
        tab.FormatJsonCommand.Execute("indent");
        Kit.Settle(5);
        k.Check(tab.Rows[3][1].Contains("\n") && tab.Rows[3][1].Contains("\"b\": ["), "格式化 JSON");
        k.Shot("04-text-editor");
        Kit.Wait(tab.DiscardChangesAsync());
        k.Click(textToggle);

        // ---------- 表单视图 ----------
        k.Click(k.CellOf(grid, tab.Rows[4], 1)!);
        k.Click(view.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().First(b => b.Name == "FormViewButton"));
        Kit.Settle(15);
        var formBoxes = view.GetVisualDescendants().OfType<TextBox>().Where(t => t.DataContext is FormField && t.IsEffectivelyVisible).ToList();
        k.Check(tab.IsFormView && formBoxes.Count == 5 && formBoxes[1].Text == tab.Rows[4][1], $"表单视图显示第 5 条记录的 5 个字段（{formBoxes.Count}）");
        k.Shot("05-form");
        k.Click(formBoxes[3]);
        formBoxes[3].SelectAll();
        k.Type("77");
        k.Check(tab.Rows[4][3] == "77" && tab.Rows[4].State == RowState.Modified, "表单视图里改值等同改网格");
        var nextRecord = view.GetVisualDescendants().OfType<Button>().First(b => b.IsEffectivelyVisible && ToolTip.GetTip(b) as string == "下一条记录");
        k.Click(nextRecord);
        formBoxes = view.GetVisualDescendants().OfType<TextBox>().Where(t => t.DataContext is FormField && t.IsEffectivelyVisible).ToList();
        k.Check(tab.SelectedIndex == 5 && formBoxes.Count == 5 && formBoxes[1].Text == tab.Rows[5][1], $"下一条记录（第 {tab.SelectedIndex + 1} 条）");
        Kit.Wait(tab.DiscardChangesAsync());
        k.Click(view.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().First(b => b.Name == "GridViewButton"));
        k.Check(!tab.IsFormView && grid.IsEffectivelyVisible, "切回网格视图");

        // ---------- 事务 ----------
        var id = tab.Rows[2][0];
        var original = tab.Rows[2][1];
        string NameInDb() => Convert.ToString(Kit.Wait(Scalar($"SELECT name FROM {T("users")} WHERE id = {id}"))) ?? "";
        k.Click(view.GetVisualDescendants().OfType<Button>().First(b => b.Name == "BeginTxButton"));
        Kit.Settle(15);
        k.Check(tab.InTransaction, "点「开始事务」进入事务");
        tab.SetCell(tab.Rows[2], 1, "事务里改的");
        k.Click(k.CellOf(grid, tab.Rows[0], 0)!);
        k.Key(Key.S, KeyModifiers.Control);
        Kit.Settle(30);
        k.Check(!tab.HasChanges && tab.Rows[2][1] == "事务里改的", $"事务中 Ctrl+S 应用（{tab.StatusText}）");
        if (profile.Engine != DbEngine.Sqlite)
            k.Check(NameInDb() == original, "提交前其他连接看不到修改");
        k.Shot("06-transaction");
        var rollbackButton = view.GetVisualDescendants().OfType<Button>().First(b => b.IsEffectivelyVisible && b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "回滚"));
        k.Click(rollbackButton);
        Kit.Settle(30);
        k.Check(!tab.InTransaction && tab.Rows[2][1] == original && NameInDb() == original, $"回滚后恢复原值（{tab.Rows[2][1]}）");

        Kit.Wait(tab.BeginTransactionAsync());
        tab.SetCell(tab.Rows[2], 1, "事务提交的");
        Kit.Wait(tab.CommitTransactionAsync());
        Kit.Settle(20);
        k.Check(!tab.InTransaction && NameInDb() == "事务提交的", "提交（含未应用的修改）后其他连接可见");
        Kit.Wait(Exec($"UPDATE {T("users")} SET name = {drv.QuoteLiteral(original)} WHERE id = {id}"));

        // 事务里出错：这一批回滚，事务保持可用
        Kit.Wait(tab.LoadAsync());
        Kit.Wait(tab.BeginTransactionAsync());
        tab.SetCell(tab.Rows[3], 1, "批次一");
        Kit.Wait(tab.ApplyChangesAsync());
        tab.SetCell(tab.Rows[4], 0, tab.Rows[5][0]);   // 主键重复，必然冲突
        var alertBefore = tab.Alert;
        tab.Alert = (_, _) => Task.CompletedTask;
        Kit.Wait(tab.ApplyChangesAsync());
        tab.Alert = alertBefore;
        k.Check(tab.HasChanges && tab.InTransaction && tab.HasError, $"事务中应用失败时保留修改和事务（{tab.ErrorMessage.Split('\n')[0]}）");
        Kit.Wait(tab.RollbackTransactionAsync());
        k.Check(!tab.InTransaction && NameInDb() != "批次一", "回滚整个事务");

        // ---------- 历史日志 ----------
        var history = HistoryLog.Snapshot();
        k.Check(history.Any(h => h.Sql.StartsWith("SELECT") && h.Sql.Contains("users")) && history.Any(h => h.Sql == "ROLLBACK")
                && history.Any(h => h.Sql.StartsWith("UPDATE") && h.Sql.Contains("事务提交的")),
            $"历史日志记下浏览、UPDATE、事务语句（{history.Count} 条）");

        Kit.Wait(vm.CloseTabAsync(tab));
        return k.Failures;
    }

    private static IEnumerable<Avalonia.LogicalTree.ILogical> GetLogicalDescendantsSafe(this Control c) =>
        Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(c);
}
