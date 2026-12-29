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
using Oarloom.Core.Query;

/// <summary>查询编辑器第一、二批功能：自动补全、美化、注释、运行当前语句、保存 / 打开文件、结果复制为、编辑器查找、历史日志。</summary>
static class QueryPageChecks
{
    public static int Run(MainViewModel vm, Window win, string outDir, string tag, ObjectNode users)
    {
        var k = new Kit(win, outDir, tag + "-query");
        Kit.Wait(vm.NewQueryAsync(users.Container));
        Kit.Settle(30);
        var tab = (QueryTab)vm.SelectedTab!;
        var view = win.GetVisualDescendants().OfType<QueryView>().First(v => v.DataContext == tab);
        var editor = view.SqlEditor;
        var q = tab.Driver.QuoteIdentifier;
        k.Check(tab.Completion is not null, $"新建查询（{tab.Title}，库 {tab.SelectedDatabase}）");

        void SetText(string text, int? caret = null)
        {
            editor.Text = text;
            editor.CaretOffset = caret ?? text.Length;
            Kit.Settle(3);
        }
        bool WaitPopup(Func<bool> until, int ms = 8000)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms)
            {
                Kit.Settle(2);
                if (until()) return true;
            }
            return false;
        }
        List<string> Items() => view.CompletionPopup?.CompletionList.CurrentList?.Select(d => d.Text).ToList() ?? new();

        // ---------- 自动补全：真实键入 ----------
        k.Click(editor.TextArea);
        SetText("");
        k.TypeChars("select * from us");
        var shown = WaitPopup(() => Items().Contains("users"));
        k.Check(shown, $"输入 FROM us 自动弹出表补全（{string.Join(",", Items().Take(6))}）");
        k.Shot("01-completion-table");
        k.Key(Key.Enter);
        k.Check(editor.Text == "select * from users", $"回车插入表名（{editor.Text}）");

        k.TypeChars(" u where u.");
        shown = WaitPopup(() => Items().Contains("name"));
        k.Check(shown && Items().Contains("email") && !Items().Contains("users"), $"输入别名加点弹出字段（{string.Join(",", Items().Take(8))}）");
        k.TypeChars("na");
        Kit.Settle(5);
        k.Check(view.CompletionPopup?.CompletionList.SelectedItem?.Text == "name", $"继续输入过滤到 name（选中 {view.CompletionPopup?.CompletionList.SelectedItem?.Text}）");
        k.Key(Key.Tab);
        k.Check(editor.Text == "select * from users u where u.name", $"Tab 插入字段（{editor.Text}）");
        k.Shot("02-completion-column");

        // 空格关闭补全，不自动插入
        k.TypeChars(" a");
        WaitPopup(() => view.CompletionPopup is not null, 3000);
        k.TypeChars(" ");
        Kit.Settle(5);
        k.Check(view.CompletionPopup is null && editor.Text.EndsWith("u.name a "), $"输入空格关闭补全且不插入候选（{editor.Text}）");

        // Ctrl+Space 手动补全：WHERE 后给字段 + 表 + 关键字
        SetText("select * from users where ");
        k.Key(Key.Space, KeyModifiers.Control);
        shown = WaitPopup(() => Items().Count > 0);
        var list = Items();
        k.Check(shown && list.Contains("age") && list.Contains("users") && list.Contains("AND") && list.IndexOf("age") < list.IndexOf("AND"),
            $"Ctrl+Space 手动补全，字段排在关键字前（共 {list.Count} 项）");
        k.Key(Key.Escape);

        // INSERT 列
        SetText("insert into users (");
        k.Key(Key.Space, KeyModifiers.Control);
        shown = WaitPopup(() => Items().Contains("email"));
        k.Check(shown && !Items().Contains("SELECT"), "INSERT INTO t ( 只给该表字段");
        k.Key(Key.Escape);

        // 字符串里不弹
        SetText("select * from users where name = 'us");
        k.TypeChars("e");
        Kit.Settle(20);
        k.Check(view.CompletionPopup is null, "字符串里输入不弹补全");

        // ---------- 美化 SQL / 注释 ----------
        var raw = "select id,name from users where age>30 and name like 'a%' order by id";
        SetText(raw);
        k.Click(editor.TextArea);
        k.Key(Key.F, KeyModifiers.Control | KeyModifiers.Shift);
        var expected = new SqlFormatter(SqlDialect.For(users.Profile!.Engine)).Format(raw);
        k.Check(editor.Text == expected && editor.Text.StartsWith("SELECT\n    id,\n    name\nFROM"), $"Ctrl+Shift+F 美化 SQL\n{editor.Text}");
        k.Shot("03-beautify");
        editor.Undo();
        Kit.Settle(3);
        k.Check(editor.Text == raw, "美化后一次撤销恢复原文");

        SetText("select 1;\nselect 2;\nselect 3;");
        editor.Select(0, "select 1;\nselect 2;".Length);
        k.Key(Key.Oem2, KeyModifiers.Control);
        k.Check(editor.Text == "-- select 1;\n-- select 2;\nselect 3;", $"Ctrl+/ 注释选中的两行（{editor.Text.Replace("\n", "⏎")}）");
        k.Key(Key.Oem2, KeyModifiers.Control);
        k.Check(editor.Text == "select 1;\nselect 2;\nselect 3;", "再按 Ctrl+/ 取消注释");

        // ---------- 运行当前语句 ----------
        SetText("select 1 as first_col;\n\nselect 2 as second_col;\nselect 3 as third_col;");
        editor.CaretOffset = editor.Text.IndexOf("2 as", StringComparison.Ordinal);
        k.Key(Key.R, KeyModifiers.Control | KeyModifiers.Shift);
        WaitPopup(() => !tab.IsBusy && tab.Outputs.OfType<ResultPane>().Any(), 15000);
        var panes = tab.Outputs.OfType<ResultPane>().ToList();
        k.Check(panes.Count == 1 && panes[0].Columns[0].Name == "second_col", $"Ctrl+Shift+R 只运行光标所在语句（{string.Join(",", panes.Select(p => p.Columns[0].Name))}）");

        // ---------- 结果网格：区域复制、复制为 INSERT ----------
        SetText($"select id, name from {q("users")} where id <= 3 order by id");
        k.Key(Key.R, KeyModifiers.Control);
        WaitPopup(() => !tab.IsBusy && tab.Outputs.OfType<ResultPane>().FirstOrDefault()?.Rows.Count == 3, 15000);
        Kit.Settle(20);
        var pane = tab.Outputs.OfType<ResultPane>().First();
        var grid = view.GetVisualDescendants().OfType<DataGrid>().First(g => g.DataContext == pane);
        k.Drag(k.CellOf(grid, pane.Rows[0], 0)!, k.CellOf(grid, pane.Rows[2], 1)!);
        k.Key(Key.C, KeyModifiers.Control);
        k.Check(view.LastClipboardText == string.Join(Environment.NewLine, pane.Rows.Select(r => $"{r[0]}\t{(r.IsNull(1) ? "" : r[1])}")) + Environment.NewLine,
            $"结果网格拖选后 Ctrl+C（{view.LastClipboardText?.Split('\n')[0]}）");
        k.Click(k.CellOf(grid, pane.Rows[1], 1)!, button: MouseButton.Right);
        k.MenuClick(view.LastContextMenu, "复制为", "INSERT 语句");
        k.Check(view.LastClipboardText?.StartsWith($"INSERT INTO {q("users")} ({q("id")}, {q("name")}) VALUES (1, ") == true,
            $"结果复制为 INSERT（按查询里的表名）：{view.LastClipboardText?.Split('\n')[0]}");
        k.Shot("04-result-copy");

        // ---------- 编辑器查找替换 ----------
        SetText("select a from t where a = 1");
        k.Click(editor.TextArea);
        k.Key(Key.F, KeyModifiers.Control);
        k.Check(editor.SearchPanel.IsOpened, "Ctrl+F 打开编辑器查找面板");
        k.Shot("05-editor-find");
        editor.SearchPanel.Close();
        editor.Select(7, 1);
        k.Key(Key.H, KeyModifiers.Control);
        k.Check(editor.SearchPanel.IsOpened && editor.SearchPanel.IsReplaceMode && editor.SearchPanel.SearchPattern == "a", "Ctrl+H 打开替换并带入选中文本");
        editor.SearchPanel.ReplacePattern = "b";
        editor.SearchPanel.ReplaceAll();
        Kit.Settle(5);
        k.Check(editor.Text == "select b from t where b = 1", $"全部替换（{editor.Text}）");
        editor.SearchPanel.Close();

        // ---------- 保存 / 打开文件（GBK） ----------
        var dir = Path.Combine(outDir, "files");
        Directory.CreateDirectory(dir);
        var gbkFile = Path.Combine(dir, $"{tag}-中文查询.sql");
        var gbk = Oarloom.Core.Import.TextEncodings.Get("GBK");
        File.WriteAllText(gbkFile, "-- 查询用户\nselect * from users where name like '用户%';\n", gbk);
        tab.OpenFrom(gbkFile);
        Kit.Settle(5);
        k.Check(editor.Text.Contains("查询用户") && tab.FileEncoding == "GBK" && tab.Title.StartsWith($"{tag}-中文查询.sql") && !tab.IsDirty,
            $"打开 GBK 编码的 SQL 文件自动识别编码（{tab.FileEncoding}，标题 {tab.Title}）");
        k.Click(editor.TextArea);
        editor.CaretOffset = editor.Text.Length;
        k.Type("-- 追加");
        k.Check(tab.IsDirty && tab.Title.EndsWith(" *"), $"修改后标题带 *（{tab.Title}）");
        tab.PickSavePath = _ => Task.FromResult<string?>(gbkFile);
        k.Key(Key.S, KeyModifiers.Control);
        Kit.Settle(10);
        var saved = File.ReadAllText(gbkFile, gbk);
        k.Check(!tab.IsDirty && saved.EndsWith("-- 追加") && saved.Contains("查询用户") && !tab.Title.EndsWith("*"), "Ctrl+S 按原编码 GBK 保存");

        var utf8File = Path.Combine(dir, $"{tag}-另存.sql");
        tab.PickSavePath = _ => Task.FromResult<string?>(utf8File);
        tab.FileEncoding = "UTF-8";
        Kit.Wait(tab.SaveAsync(saveAs: true));
        k.Check(File.Exists(utf8File) && File.ReadAllText(utf8File, Encoding.UTF8).Contains("查询用户") && tab.FilePath == utf8File, "另存为 UTF-8");

        // ---------- 保存到树上的「查询」节点 ----------
        var container = users.Container!;
        Kit.Wait(vm.NewQueryAsync(container));
        Kit.Settle(10);
        var storeTab = (QueryTab)vm.SelectedTab!;
        storeTab.Sql = "SELECT 1 AS saved_query";
        var savedName = $"{tag}-保存的查询";
        var storePath = Oarloom.App.Services.QueryStore.PathFor(users.Profile!, container.Database, container.Schema, savedName);
        if (File.Exists(storePath)) File.Delete(storePath);
        vm.Prompt = (_, _, _) => Task.FromResult<string?>(savedName);
        Kit.Wait(storeTab.SaveAsync());
        Kit.Settle(20);
        var queryFolder = container.Children.FirstOrDefault(c => c.Kind == Oarloom.Core.Abstractions.DbObjectKind.QueryFolder);
        if (queryFolder is not null) Kit.Wait(queryFolder.RefreshAsync());
        Kit.Settle(10);
        var queryNode = queryFolder?.Children.FirstOrDefault(c => c.Name == savedName);
        k.Check(File.Exists(storePath) && queryNode is not null, $"Ctrl+S 保存到树上的「查询」（{queryFolder?.Children.Count} 项）");
        Kit.Wait(vm.CloseTabAsync(storeTab));
        if (queryNode is not null)
        {
            Kit.Wait(vm.ActivateNodeAsync(queryNode));
            Kit.Settle(20);
            k.Check(vm.SelectedTab is QueryTab reopened && reopened.Sql.Contains("saved_query") && reopened.FilePath == storePath,
                "双击「查询」里的项重新打开");
            Kit.Wait(vm.CloseTabAsync(vm.SelectedTab));
            Kit.Wait(vm.DeleteSavedQueryAsync(queryNode));
            Kit.Settle(10);
            k.Check(!File.Exists(storePath), "右键删除查询");
        }

        // ---------- 历史日志 ----------
        var history = HistoryLog.Snapshot();
        k.Check(history.Any(h => h.Sql.Contains("second_col")) && history.Any(h => h.Sql.Contains("id <= 3")), $"查询执行记入历史日志（{history.Count} 条）");

        tab.Confirm = (_, _) => Task.FromResult(false);
        Kit.Wait(vm.CloseTabAsync(tab));
        return k.Failures;
    }
}
