using System.Data.Common;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;
using Oarloom.App;
using Oarloom.App.Views;
using Oarloom.App.ViewModels;
using Oarloom.Core.Abstractions;
using Oarloom.Core.Drivers;
using Oarloom.App.Models;
using Oarloom.App.Services;
using System.Xml.Linq;
using Oarloom.App.ViewModels.Tabs;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;

// 无头渲染截图工具：在没有显示器的机器上真实渲染窗口并存成 PNG，
// 用于开发期检查界面效果，不属于发布产物。

var parent = args.Length > 0 ? Path.GetFullPath(args[0]) : Path.GetTempPath();
Directory.CreateDirectory(parent);
var outDir = Path.Combine(parent, "shot-" + Guid.NewGuid().ToString("N"));
Environment.SetEnvironmentVariable("OARLOOM_CONFIG_DIR", Path.Combine(outDir, "profile"));
Environment.SetEnvironmentVariable("OARLOOM_SQL_HISTORY", null);
Environment.SetEnvironmentVariable("OARLOOM_ERROR_LOG", "1");
Console.WriteLine($"测试输出目录 {outDir}");
// 第二个参数 pg=host:port / mysql=host:port 时改测对应的本地服务器（需先准备好 shop / crm 两个库）
var serverArg = args.Length > 1 && args[1].Contains('=') ? args[1].Split('=') : null;
var pgTarget = serverArg?[1];
if (pgTarget != null && Environment.GetEnvironmentVariable("OARLOOM_ALLOW_TEST_DB") != "1")
    throw new InvalidOperationException("集成测试会写入并删除数据，请仅对专用测试库设置 OARLOOM_ALLOW_TEST_DB=1。");
var serverEngine = serverArg?[0] == "mysql" ? 0 : 1;
Directory.CreateDirectory(outDir);

// ---- redis 模式：本地起一台 Garnet（Redis 兼容服务端）跑 Redis 那套检查 ----
if (args.Contains("redis"))
{
    var redisPort = 6390 + Random.Shared.Next(60);
    var garnet = RedisChecks.StartServer(redisPort);
    var redisCfgDir = AppPaths.Root;
    Directory.CreateDirectory(redisCfgDir);
    File.WriteAllText(Path.Combine(redisCfgDir, "connections.json"), $$"""
    [ { "Id": "33333333-3333-3333-3333-333333333333", "Name": "本地Redis", "Engine": 5, "Host": "127.0.0.1", "Port": {{redisPort}},
        "User": "", "PasswordCipher": null, "Database": "", "ColorTag": null, "Extra": {} } ]
    """);

    AppBuilder.Configure<App>()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
        .UseSkia()
        .SetupWithoutStarting();

    var vmR = new MainViewModel();
    var winR = new MainWindow { DataContext = vmR, Width = 1400, Height = 820 };
    vmR.Alert = (t, m) => { Console.WriteLine($"   [弹框] {t}: {m}"); return Task.CompletedTask; };
    vmR.Confirm = (_, _) => Task.FromResult(true);
    vmR.Prompt = (_, _, initial) => Task.FromResult<string?>(initial);
    winR.Show();
    Pump(6);

    var failuresR = RedisChecks.Run(vmR, winR, outDir, redisPort);
    Console.WriteLine(failuresR == 0 ? "[redis] 检查全部通过" : $"!! [redis] 检查 {failuresR} 项未通过");
    garnet.Dispose();
    Environment.Exit(failuresR == 0 ? 0 : 1);
}

// ---- 先造一个演示用 SQLite 库，让界面上有真实数据 ----
var demoDb = Path.Combine(outDir, "demo.db");
// 测试密码只供内存使用，保存连接时不得写入配置。
var session = new ConnectionDialogViewModel { Name = "ephemeral", Password = Guid.NewGuid().ToString() }.ToProfile();
var store = new ProfileStore();
session.Extra["tag"] = Guid.NewGuid().ToString("N");
store.Save(new[] { session });
if (store.Load().Single().Extra["tag"] != session.Extra["tag"] ||
    File.ReadAllText(Path.Combine(AppPaths.Root, "connections.json")).Contains(session.Extra["tag"]))
    throw new InvalidOperationException("附加参数保护检查失败");
if (session.Password.Length == 0 || store.Load().Single().Password != "" ||
    File.ReadAllText(Path.Combine(AppPaths.Root, "connections.json")).Contains(session.Password))
    throw new InvalidOperationException("会话密码持久化检查失败");
session.SavePassword = true;
store.Save(new[] { session });
if (store.Load().Single().Password != session.Password ||
    File.ReadAllText(Path.Combine(AppPaths.Root, "connections.json")).Contains(session.Password))
    throw new InvalidOperationException("已保存密码往返检查失败");
if (pgTarget is null) SeedAsync(demoDb).GetAwaiter().GetResult();

// 把演示连接写进配置，应用启动就能看到树
var cfgDir = AppPaths.Root;
Directory.CreateDirectory(cfgDir);
if (pgTarget is null)
{
File.WriteAllText(Path.Combine(cfgDir, "connections.json"), $$"""
[
  {
    "Id": "11111111-1111-1111-1111-111111111111",
    "Name": "本地演示库",
    "Engine": 4,
    "Host": "",
    "Port": 0,
    "User": "",
    "PasswordCipher": null,
    "Database": {{System.Text.Json.JsonSerializer.Serialize(demoDb)}},
    "ColorTag": null,
    "Extra": {}
  }
]
""");
}
else
{
    var (pgHost, pgPort) = (pgTarget.Split(':')[0], int.Parse(pgTarget.Split(':')[1]));
    var (name, user, initDb) = serverEngine == 0 ? ("本地MySQL", "root", "") : ("本地PG", "postgres", "postgres");
    File.WriteAllText(Path.Combine(cfgDir, "connections.json"), $$"""
    [ { "Id": "22222222-2222-2222-2222-222222222222", "Name": "{{name}}", "Engine": {{serverEngine}}, "Host": "{{pgHost}}", "Port": {{pgPort}},
        "User": "{{user}}", "PasswordCipher": null, "Database": "{{initDb}}", "ColorTag": null, "Extra": {} } ]
    """);
}

AppBuilder.Configure<App>()
    .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
    .UseSkia()
    .SetupWithoutStarting();

if (args.Contains("features"))
{
    var vmF = new MainViewModel();
    var winF = new MainWindow { DataContext = vmF, Width = 1400, Height = 820 };
    vmF.Alert = (t, m) => { Console.WriteLine($"   [弹框] {t}: {m}"); return Task.CompletedTask; };
    vmF.Confirm = (_, _) => Task.FromResult(true);
    winF.Show();
    Pump(6);
    var tagF = pgTarget is null ? "sqlite" : serverEngine == 0 ? "mysql" : "pg";
    var usersF = Kit.FindNode(vmF.Tree, DbObjectKind.Table, "users", pgTarget is null ? null : "shop");
    var failuresF = 0;
    var only = args.FirstOrDefault(a => a.StartsWith("only="))?[5..];
    if (only == "stress")
    {
        var f = StressChecks.Run(vmF, winF, outDir, tagF);
        Environment.ExitCode = f == 0 ? 0 : 1;
        Console.WriteLine(f == 0 ? $"[{tagF}] 压力检查全部通过" : $"!! [{tagF}] 压力检查 {f} 项未通过");
        return;
    }
    if (usersF is null) { Console.WriteLine("!! 找不到 users 表"); failuresF++; }
    else
    {
        if (only is null or "data") failuresF += DataPageChecks.Run(vmF, winF, outDir, tagF, usersF);
        if (only is null or "query") failuresF += QueryPageChecks.Run(vmF, winF, outDir, tagF, usersF);
        if (only is null or "tools") failuresF += ToolChecks.Run(vmF, winF, outDir, tagF, usersF);
    }
    Environment.ExitCode = failuresF == 0 ? 0 : 1;
    Console.WriteLine(failuresF == 0 ? $"[{tagF}] 新功能检查全部通过" : $"!! [{tagF}] 新功能检查 {failuresF} 项未通过");
    return;
}
if (pgTarget is not null && args.Length > 2 && args[2] == "ui")
{
    RunRealInputRepro(outDir);
    return;
}
if (pgTarget is not null)
{
    RunServer(outDir, serverEngine == 0);
    return;
}

var vm = new MainViewModel();
var win = new MainWindow { DataContext = vm, Width = 1400, Height = 820 };
// 截图工具里对话框一律自动确认，重命名输入固定值
vm.Confirm = (_, _) => Task.FromResult(true);
vm.Prompt = (_, _, initial) => Task.FromResult<string?>(initial + "_new");
vm.Alert = (t, m) => { Console.WriteLine($"   [弹框] {t}: {m}"); return Task.CompletedTask; };
win.Show();
Pump(6);

var failures = 0;
void Check(bool ok, string what) { Console.WriteLine($"   {(ok ? "OK " : "FAIL")} {what}"); if (!ok) failures++; }
ObjectNode? Find(string name) => Flatten(vm.Tree).FirstOrDefault(n => n.Name == name && !n.IsPlaceholder);

// 场景 1：双击连接 -> 展开；展开库和「表」分组；单击 users
var conn = vm.Tree[0];
Check(!conn.IsConnected && conn.IconBrushKey == "IconClosedBrush", "未打开的连接图标为灰色");
conn.IsExpanded = true; Settle();
Check(conn.IsConnected && conn.IconBrushKey == "IconConnectionBrush", "展开后连接变为已打开（彩色图标）");
var db = conn.Children.First();
db.IsExpanded = true; Settle();
Check(db.IsConnected && db.Children.Select(c => c.Name).SequenceEqual(new[] { "表", "视图", "查询" }), "库下出现 表/视图/查询 分组");
var tableFolder = db.Children.First(); tableFolder.IsExpanded = true; Settle();
db.Children[1].IsExpanded = true; Settle();

vm.SelectedNode = Find("users"); Settle(30);
Check(vm.Objects.Items.Count == 5, $"单击表：对象页列出 5 张表（实际 {vm.Objects.Items.Count}）");
Check(vm.Objects.Selected?.Name == "users", "单击表：对象页选中 users");
Check(vm.Info.Title == "users" && vm.Info.HasDdl, "单击表：信息窗格显示 users");
Save(win, Path.Combine(outDir, "01-single-click.png"));

// 场景 2：信息窗格 DDL 页
vm.ShowInfoPane = true;
vm.Info.SelectedTabIndex = 1; Settle(30);
Check(vm.Info.Ddl.Contains("CREATE TABLE"), "信息窗格 DDL 页取到建表语句");
Save(win, Path.Combine(outDir, "02-info-ddl.png"));
vm.Info.SelectedTabIndex = 0;

// 场景 3：单击「视图」分组 -> 对象页切到视图，工具栏「视图」按下
vm.SelectedNode = db.Children[1]; Settle(30);
Check(vm.Objects.IsViews && vm.Objects.Items.Count == 1, "单击视图分组：对象页切到视图");
vm.SelectedNode = tableFolder; Settle(30);

// 场景 4：导航窗格搜索
vm.NavFilter = "order"; Settle();
var visible = Flatten(vm.Tree).Where(n => n.IsVisible && n.Kind == DbObjectKind.Table).Select(n => n.Name).ToList();
Check(visible.SequenceEqual(new[] { "order_items", "orders" }), $"搜索 order 只剩 order_items/orders（实际 {string.Join(",", visible)}）");
Save(win, Path.Combine(outDir, "03-nav-search.png"));
vm.NavFilter = ""; Settle();
Check(Flatten(vm.Tree).Count(n => n.IsVisible && n.Kind == DbObjectKind.Table) == 5, "清空搜索恢复全部表");

// 对象页搜索
vm.Objects.Filter = "pro"; Settle();
Check(vm.Objects.Items.Count == 1 && vm.Objects.Items[0].Name == "products", "对象页搜索 pro 只剩 products");
vm.Objects.Filter = ""; Settle();

// 场景 5：右键菜单（树上 users）
var tree = win.FindControl<TreeView>("ObjectTree")!;
var usersItem = tree.GetVisualDescendants().OfType<TreeViewItem>().FirstOrDefault(i => (i.DataContext as ObjectNode)?.Name == "users");
if (usersItem is not null)
{
    usersItem.RaiseEvent(new ContextRequestedEventArgs { RoutedEvent = Control.ContextRequestedEvent, Source = usersItem });
    Settle(20);
    var menu = win.LastContextMenu;
    Check(menu is { IsOpen: true }, "右键 users 弹出菜单");
    if (menu is not null)
    {
        var headers = menu.Items.OfType<MenuItem>().Select(m => $"{m.Header}{(m.IsEnabled ? "" : "(灰)")}");
        Console.WriteLine($"   菜单项: {string.Join(" | ", headers)}");
        if (TopLevel.GetTopLevel(menu) is { } popupRoot) SaveTop(popupRoot, Path.Combine(outDir, "04-context-menu.png"));
    }
    Save(win, Path.Combine(outDir, "04-context-menu-window.png"));
    menu?.Close();
    Settle();
}
else Check(false, "找到树上 users 的容器");

// 场景 6：双击表 -> 数据页；打开筛选
PumpUntil(vm.ActivateNodeAsync(Find("users"))); Settle(30);
var dataTab = vm.SelectedTab as TableDataTab;
Check(dataTab is not null && dataTab.Rows.Count == 1000 && dataTab.HasMore, "双击表：打开数据页，首页 1000 行且有下一页");
if (dataTab is not null)
{
    dataTab.ShowFilterSort = true;
    dataTab.FilterSqlMode = true;
    dataTab.WhereClause = "age > 55";
    PumpUntil(dataTab.ApplyFilterCommand.ExecuteAsync(null)); Settle(20);
    Check(dataTab.Rows.Count > 0 && dataTab.SqlText.Contains("age > 55"), $"筛选 age > 55 生效（{dataTab.Rows.Count} 行）");
    Save(win, Path.Combine(outDir, "05-table-data.png"));
    PumpUntil(dataTab.LastPageCommand.ExecuteAsync(null)); Settle(20);
    Check(!dataTab.HasMore && dataTab.PageNumber >= 1, $"末页：第 {dataTab.PageNumber} 页，{dataTab.RecordText}");
}
PumpUntil(vm.ActivateNodeAsync(Find("users"))); Settle();
Check(vm.Tabs.OfType<TableDataTab>().Count() == 1, "再次双击同一张表不重复开页签");

// 场景 7：设计表
PumpUntil(vm.DesignTableAsync(Find("users"))); Settle(30);
var design = vm.SelectedTab as DesignTableTab;
Check(design is not null && design.Columns.Count == 5, $"设计表：5 个字段（实际 {design?.Columns.Count}）");
Save(win, Path.Combine(outDir, "06-design-table.png"));

// 场景 8：新建查询
PumpUntil(vm.NewQueryAsync(Find("users"))); Settle(20);
if (vm.SelectedTab is QueryTab q)
{
    Check(q.SelectedDatabase == "main", $"查询页默认选中当前库（{q.SelectedDatabase}）");
    q.Sql = "SELECT u.id, u.name, u.email, u.age, u.created_at\n"
          + "FROM users u\n"
          + "WHERE u.age > 30\n"
          + "ORDER BY u.id;\n\n"
          + "UPDATE products SET price = price WHERE 1 = 0;";
    Settle();
    PumpUntil(q.RunCommand.ExecuteAsync(null)); Settle(30);
    Check(q.Outputs.OfType<ResultPane>().Count() == 1 && q.Messages.Text.Contains("受影响的行"), "查询：1 个结果页 + 信息页有影响行数");
    Save(win, Path.Combine(outDir, "07-query.png"));
    q.SelectedSql = "SELECT COUNT(*) AS n FROM orders";
    PumpUntil(q.RunCommand.ExecuteAsync(null)); Settle(10);
    var only = q.Outputs.OfType<ResultPane>().ToList();
    Check(only.Count == 1 && only[0].Columns[0].Name == "n", "只运行选中的 SQL");
    q.SelectedSql = "";
    q.Sql = "SELECT * FROM not_exists";
    PumpUntil(q.RunCommand.ExecuteAsync(null)); Settle(10);
    Check(q.SelectedOutput == q.Messages && q.Messages.Text.Contains("no such table"), "出错时停在信息页显示错误");
}
else Check(false, "新建查询打开查询页");

// 场景 8.5：表数据增删改
failures += RunDesignerCoreChecks(conn.Profile!, "main", null);
failures += RunDesignerUiChecks(vm, win, outDir, "sqlite", db, new[] { "users", "orders", "dup_rows" });
failures += RunEditChecks(vm, win, outDir, "sqlite", Find("users")!, Find("dup_rows")!, Find("v_user_orders")!);
failures += RunFilterExportChecks(vm, win, outDir, "sqlite", Find("users")!, db);

// 场景 9：右键动作 —— 重命名 / 清空 / 截断 / 删除
vm.SelectedTab = vm.Objects;
PumpUntil(vm.RenameObjectAsync(Find("products"))); Settle(30);
Check(Find("products_new") is not null && Find("products") is null, $"重命名 products -> products_new，树已刷新（{vm.Status}）");
PumpUntil(vm.EmptyTableAsync(Find("order_items"))); Settle();
PumpUntil(vm.TruncateTableAsync(Find("orders"))); Settle();
Check(vm.Status.Contains("截断"), $"清空/截断执行成功（{vm.Status}）");
PumpUntil(vm.DropObjectAsync(Find("v_user_orders"))); Settle(30);
Check(Find("v_user_orders") is null, "删除视图后树上消失");
PumpUntil(vm.CopyNameAsync(Find("users"))); Settle();
Check(vm.Status.Contains("已复制"), "复制名称");

// 场景 10：关闭连接 -> 关闭该连接下的页签，图标变灰
vm.SelectedNode = conn;
// 查询页有未保存的 SQL，关闭时会问要不要保存：这里选「否」直接关
vm.Confirm = (title, _) => Task.FromResult(title != "保存查询");
PumpUntil(vm.CloseConnectionAsync(conn)); Settle(20);
vm.Confirm = (_, _) => Task.FromResult(true);
Check(!conn.IsConnected && vm.Tabs.Count == 1 && conn.IconBrushKey == "IconClosedBrush", $"关闭连接：只剩对象页（{vm.Tabs.Count}），图标变灰");
Save(win, Path.Combine(outDir, "08-closed.png"));
Check(!Directory.Exists(HistoryLog.Directory) && HistoryLog.Snapshot().Count > 0,
    "SQL 历史默认仅保存在会话内存中");

Environment.ExitCode = failures == 0 ? 0 : 1;
Console.WriteLine(failures == 0 ? "全部交互检查通过" : $"!! {failures} 项检查未通过");
Console.WriteLine($"截图已输出到 {outDir}");
Console.WriteLine($"进程内存: {Environment.WorkingSet / 1024 / 1024} MB");

static void RunServer(string outDir, bool mysql)
{
    var tag = mysql ? "mysql" : "pg";
    // MySQL 没有模式层：库下面直接是 表/视图/函数
    string[] P(params string[] rest) => mysql ? rest : new[] { "public" }.Concat(rest).ToArray();
    var vm = new MainViewModel();
    var win = new MainWindow { DataContext = vm, Width = 1400, Height = 820 };
    vm.Confirm = (_, _) => Task.FromResult(true);
    vm.Prompt = (_, _, initial) => Task.FromResult<string?>(initial + "_new");
    vm.Alert = (t, m) => { Console.WriteLine($"   [弹框] {t}: {m}"); return Task.CompletedTask; };
    win.Show();
    Pump(6);

    var failures = 0;
    void Check(bool ok, string what) { Console.WriteLine($"   {(ok ? "OK " : "FAIL")} {what}"); if (!ok) failures++; }
    ObjectNode? Under(ObjectNode root, params string[] path)
    {
        var n = root;
        root.IsExpanded = true;
        Settle(25);
        foreach (var name in path)
        {
            n = n.Children.FirstOrDefault(c => c.Name == name);
            if (n is null) return null;
            n.IsExpanded = true;
            Settle(25);
        }
        return n;
    }

    var conn = vm.Tree[0];
    conn.IsExpanded = true; Settle(40);
    var dbs = conn.Children.Select(c => c.Name).ToList();
    Check(dbs.Contains("shop") && dbs.Contains("crm"), $"列出数据库：{string.Join(",", dbs)}");

    var shop = conn.Children.First(c => c.Name == "shop");
    shop.IsExpanded = true; Settle(40);
    Check(shop.IsConnected && (mysql ? shop.Children.Any(c => c.Name == "表") : shop.Children.Any(c => c.Name == "public") && shop.Children.Any(c => c.Name == "sales")),
        $"打开 shop 库：{string.Join(",", shop.Children.Select(c => c.Name))}");

    var tables = Under(shop, P("表"))!;
    var users = tables.Children.FirstOrDefault(c => c.Name == "users");
    Check(users is not null && tables.Children.Count == 4, $"4 张表（{string.Join(",", tables.Children.Select(c => c.Name))}）");
    if (users is null) throw new InvalidOperationException("测试表 users 不存在");
    vm.SelectedNode = users; Settle(40);
    Check(vm.Objects.Items.Count == 4 && vm.Objects.Selected?.Name == "users", "单击表：对象页列出并选中 users");
    var usersRow = vm.Objects.Items.First(i => i.Name == "users");
    Check(usersRow.RowCountText.Length > 0 && usersRow.Comment == "用户表", $"对象页行数估算与注释（{usersRow.RowCountText} / {usersRow.Comment}）");
    vm.Info.SelectedTabIndex = 1; Settle(40);
    Check(vm.Info.Ddl.Contains("CREATE TABLE") && vm.Info.Ddl.Contains("email"), $"信息窗格 DDL{(vm.Info.Ddl.Contains("CREATE TABLE") ? "" : vm.Info.Ddl)}");
    Save(win, Path.Combine(outDir, $"{tag}-01-table.png"));

    var view = Under(shop, P("视图"))!.Children.FirstOrDefault(c => c.Name == "v_paid");
    vm.SelectedNode = view; Settle(40);
    Check(vm.Info.Ddl.Contains("VIEW") && vm.Info.Ddl.Contains("sum(", StringComparison.OrdinalIgnoreCase), $"视图 DDL {vm.Info.Ddl[..Math.Min(80, vm.Info.Ddl.Length)]}");

    var funcs = Under(shop, P("函数"))!;
    Check(funcs.Children.Any(c => c.Name == "f_total" && c.Kind == DbObjectKind.Function)
          && funcs.Children.Any(c => c.Name == "p_close" && c.Kind == DbObjectKind.Procedure), $"函数分组：{string.Join(",", funcs.Children.Select(c => $"{c.Name}({c.KindName})"))}");
    vm.SelectedNode = funcs.Children.First(c => c.Name == "f_total"); Settle(40);
    Check(vm.Info.Ddl.Contains("FUNCTION") && vm.Info.Ddl.Contains("f_total"), $"函数定义 {vm.Info.Ddl[..Math.Min(80, vm.Info.Ddl.Length)]}");
    Save(win, Path.Combine(outDir, $"{tag}-02-function.png"));
    vm.Info.SelectedTabIndex = 0;

    // 另一个库：PG 的连接绑定在库上，这里验证能跨库看表
    var crm = conn.Children.First(c => c.Name == "crm");
    var crmTables = Under(crm, P("表"));
    Check(crmTables?.Children.Any(c => c.Name == "customers") == true, $"打开第二个库 crm 能看到 customers（跨库）{(crmTables is null ? $"crm 子节点: {string.Join(",", crm.Children.Select(c => c.Name))} 状态: {vm.Status}" : string.Join(",", crmTables.Children.Select(c => c.Name)))}");

    if (!mysql)
    {
        var sales = Under(shop, "sales", "表");
        Check(sales?.Children.Any(c => c.Name == "targets") == true, "非 public 模式 sales 下的表");
        PumpUntil(vm.OpenTableAsync(sales!.Children.First())); Settle(30);
        Check(vm.SelectedTab is TableDataTab { Rows.Count: 2 }, "打开 sales.targets 数据");
    }
    PumpUntil(vm.OpenTableAsync(crmTables!.Children.First(c => c.Name == "customers"))); Settle(30);
    Check(vm.SelectedTab is TableDataTab { Rows.Count: 2 }, $"打开另一个库的表 crm.customers（{(vm.SelectedTab as TableDataTab)?.StatusText}）");

    PumpUntil(vm.OpenTableAsync(users)); Settle(40);
    var data = (TableDataTab)vm.SelectedTab!;
    Check(data.Rows.Count == 1000 && data.HasMore, "users 首页 1000 行");
    {
        var dataGrid = win.GetVisualDescendants().OfType<TableDataView>().First(v => v.DataContext == data).GetVisualDescendants().OfType<DataGrid>().First();
        var h0 = dataGrid.Columns.FirstOrDefault()?.Header;
        var texts = h0 is StackPanel hp ? string.Join("/", hp.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text)) : $"{h0?.GetType().Name}:{h0}";
        var cellText = dataGrid.GetVisualDescendants().OfType<DataGridCell>().Select(c => c.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault()).FirstOrDefault(t => t?.Text?.Length > 0);
        // 默认列头只有字段名（带主键钥匙），类型那一行要在「查看 → 显示列类型」里打开
        Check(texts.Contains("🔑") && !texts.Contains("int"), $"列头默认只显示字段名和主键（{texts}）");
        vm.ToggleColumnTypesCommand.Execute(null);
        Settle(20);
        var h1 = dataGrid.Columns.FirstOrDefault()?.Header;
        texts = h1 is StackPanel hp1 ? string.Join("/", hp1.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text)) : $"{h1}";
        Check(texts.Contains("int"), $"打开「显示列类型」后列头多一行类型（{texts}）");
        vm.ToggleColumnTypesCommand.Execute(null);
        Settle(10);
        Check(cellText?.Foreground is Avalonia.Media.ISolidColorBrush { Color.A: > 0 }, $"单元格文字可见（{cellText?.Text}）");
    }
    PumpUntil(data.NextPageCommand.ExecuteAsync(null)); Settle(20);
    PumpUntil(data.LastPageCommand.ExecuteAsync(null)); Settle(20);
    Check(data.PageNumber == 3 && data.Rows.Count == 500 && !data.HasMore, $"翻到末页：{data.RecordText}");
    Save(win, Path.Combine(outDir, $"{tag}-03-data.png"));

    PumpUntil(vm.DesignTableAsync(users)); Settle(40);
    var design = (DesignTableTab)vm.SelectedTab!;
    Check(design.Columns.Count == 5 && design.Draft.PrimaryKey.Count == 1 && design.Indexes.Count == 1 && design.Columns.Any(f => f.Comment == "姓名"), $"设计表：字段 {design.Columns.Count} 索引 {design.Indexes.Count} {design.StatusText}");
    PumpUntil(vm.DesignTableAsync(tables.Children.First(c => c.Name == "orders"))); Settle(40);
    Check(((DesignTableTab)vm.SelectedTab!).ForeignKeys.Count == 1, "orders 外键");

    // 查询页切库
    PumpUntil(vm.NewQueryAsync(users)); Settle(30);
    var q = (QueryTab)vm.SelectedTab!;
    Check(q.Databases.Contains("crm") && q.SelectedDatabase == "shop", $"查询页库列表 {string.Join(",", q.Databases)}，当前 {q.SelectedDatabase}");
    q.Sql = mysql ? "SELECT database() AS db" : "SELECT current_database() AS db";
    PumpUntil(q.RunCommand.ExecuteAsync(null)); Settle(20);
    var r1 = q.Outputs.OfType<ResultPane>().FirstOrDefault()?.Rows.FirstOrDefault()?[0];
    q.SelectedDatabase = "crm";
    PumpUntil(q.RunCommand.ExecuteAsync(null)); Settle(20);
    var r2 = q.Outputs.OfType<ResultPane>().FirstOrDefault()?.Rows.FirstOrDefault()?[0];
    Check(r1 == "shop" && r2 == "crm", $"查询页切库生效（{r1} -> {r2}）");
    q.Sql = "SELECT * FROM customers";
    PumpUntil(q.ExplainCommand.ExecuteAsync(null)); Settle(20);
    Check(q.Outputs.OfType<ResultPane>().Any(), "解释（EXPLAIN）");
    Save(win, Path.Combine(outDir, $"{tag}-04-query.png"));

    failures += RunDesignerCoreChecks(users.Profile!, users.Database!, users.Schema);
    failures += RunDesignerUiChecks(vm, win, outDir, tag, users.Container!, new[] { "users", "orders", "dup_rows", "tmp_drop_me" });
    failures += RunEditChecks(vm, win, outDir, tag, users, tables.Children.First(c => c.Name == "dup_rows"), view!);
    failures += RunFilterExportChecks(vm, win, outDir, tag, users, users.Container!);

    // 维护动作
    vm.SelectedTab = vm.Objects;
    var drop = tables.Children.First(c => c.Name == "tmp_drop_me");
    PumpUntil(vm.RenameObjectAsync(drop)); Settle(40);
    var renamed = tables.Children.FirstOrDefault(c => c.Name == "tmp_drop_me_new");
    Check(renamed is not null, "重命名表");
    PumpUntil(vm.TruncateTableAsync(renamed!)); Settle(20);
    PumpUntil(vm.DropObjectAsync(renamed!)); Settle(40);
    Check(tables.Children.All(c => c.Name != "tmp_drop_me_new"), "截断并删除表");

    PumpUntil(vm.CloseDatabaseAsync(crm)); Settle(20);
    Check(!crm.IsConnected && crm.IconBrushKey == "IconClosedBrush", "关闭数据库 crm，图标变灰");
    crm.IsExpanded = true; Settle(40);
    Check(crm.IsConnected, "关闭后双击可重新打开");

    Environment.ExitCode = failures == 0 ? 0 : 1;
    Console.WriteLine(failures == 0 ? $"{tag} 全部检查通过" : $"!! {tag} {failures} 项检查未通过");
    Console.WriteLine($"进程内存: {Environment.WorkingSet / 1024 / 1024} MB");
}

/// <summary>表数据增删改：改、增、删、失败回滚、放弃、翻页提醒、无主键定位、视图只读。</summary>
static int RunEditChecks(MainViewModel vm, MainWindow win, string outDir, string tag, ObjectNode users, ObjectNode dup, ObjectNode view)
{
    var failures = 0;
    void Check(bool ok, string what) { Console.WriteLine($"   {(ok ? "OK " : "FAIL")} [编辑] {what}"); if (!ok) failures++; }

    // 用独立连接查库里的真实值，验证确实落库而不是只改了界面
    string Q(string sql)
    {
        async Task<string> Run()
        {
            await using var c = await ConnectionManager.OpenDedicatedAsync(users.Profile!, users.Database);
            await using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            var v = await cmd.ExecuteScalarAsync();
            return new GridRow(new[] { v is DBNull ? null : v })[0];
        }
        var t = Run();
        PumpUntil(t);
        return t.IsFaulted ? $"!!{t.Exception!.GetBaseException().Message}" : t.Result;
    }
    void Apply(TableDataTab t) { PumpUntil(t.ApplyChangesCommand.ExecuteAsync(null)); Settle(20); }

    PumpUntil(vm.OpenTableAsync(users)); Settle(30);
    var tab = (TableDataTab)vm.SelectedTab!;
    // 前面的场景可能已把这个数据页翻到末页（再次打开会复用同一页签），先回到第一页
    tab.FilterSqlMode = false;
    tab.ShowFilterSort = false;
    PumpUntil(tab.ClearFilterSortCommand.ExecuteAsync(null));
    PumpUntil(tab.FirstPageCommand.ExecuteAsync(null)); Settle(20);
    Check(tab.IsEditable && tab.LocatorNote.Contains("主键"), $"表可编辑：{tab.LocatorNote}");

    // ---- 改 ----
    string id0 = tab.Rows[0][0], id1 = tab.Rows[1][0], id2 = tab.Rows[2][0];
    tab.Rows[0][1] = "改名测试";                 // 走索引器 setter，和网格里编辑单元格同一路径
    tab.Rows[1][3] = "99";
    tab.SetCell(tab.Rows[2], 2, null);          // 右键「设置为 NULL」
    tab.Rows[3][1] = tab.Rows[3][1];            // 进出编辑没改内容，不应算修改
    Check(tab.HasChanges && tab.Rows[0].State == RowState.Modified && tab.Rows[3].State == RowState.Unchanged, "修改后行标记为已修改，未改的行不受影响");
    Apply(tab);
    Check(!tab.HasChanges && tab.StatusText.StartsWith("已保存"), $"应用修改：{tab.StatusText}");
    Check(Q($"SELECT name FROM users WHERE id = {id0}") == "改名测试", "库里 name 已更新");
    Check(Q($"SELECT age FROM users WHERE id = {id1}") == "99", "库里 age 已更新（数字列）");
    Check(Q($"SELECT email FROM users WHERE id = {id2}") == GridRow.NullText, "库里 email 已设为 NULL");

    // ---- 走真实界面：网格里编辑单元格、右键「设置为 NULL」 ----
    var view0 = win.GetVisualDescendants().OfType<TableDataView>().First(v => v.DataContext == tab);
    var grid = view0.GetVisualDescendants().OfType<DataGrid>().First();
    var r9 = tab.Rows[9]; string id9 = r9[0];
    grid.SelectedItem = r9;
    grid.ScrollIntoView(r9, grid.Columns[1]);
    grid.CurrentColumn = grid.Columns[1];
    grid.Focus();
    Settle(5);
    grid.BeginEdit(); Settle(10);
    var editor = grid.GetVisualDescendants().OfType<TextBox>().FirstOrDefault();
    if (editor is not null) editor.Text = "界面编辑";
    grid.CommitEdit(); Settle(10);
    Check(editor is not null && r9.State == RowState.Modified && r9[1] == "界面编辑", $"网格里编辑单元格写回数据行（{r9[1]}）");

    var r10 = tab.Rows[10]; string id10 = r10[0];
    var rowView = grid.GetVisualDescendants().OfType<DataGridRow>().FirstOrDefault(r => r.DataContext == r10);
    var emailCell = rowView?.GetVisualDescendants().OfType<DataGridCell>().OrderBy(c => c.Bounds.X).ElementAtOrDefault(2);
    if (emailCell is not null)
    {
        var pt = emailCell.TranslatePoint(new Avalonia.Point(emailCell.Bounds.Width / 2, emailCell.Bounds.Height / 2), win)!.Value;
        win.MouseDown(pt, Avalonia.Input.MouseButton.Right);
        win.MouseUp(pt, Avalonia.Input.MouseButton.Right);
        Settle(10);
    }
    var cellMenu = view0.LastContextMenu;
    Check(grid.Columns.IndexOf(grid.CurrentColumn!) == 2 && cellMenu is { IsOpen: true }, $"右键 email 格：当前列 {grid.Columns.IndexOf(grid.CurrentColumn!)}，菜单 {(cellMenu?.IsOpen == true ? "已弹出" : "未弹出")}");
    var setNull = cellMenu?.Items.OfType<MenuItem>().FirstOrDefault(m => (string?)m.Header == "设置为 NULL");
    setNull?.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
    cellMenu?.Close();
    Settle(10);
    Check(r10.IsNull(2) && r10[1] != GridRow.NullText, "右键「设置为 NULL」只作用在点中的 email 列");
    Apply(tab);
    Check(Q($"SELECT name FROM users WHERE id = {id9}") == "界面编辑" && Q($"SELECT email FROM users WHERE id = {id10}") == GridRow.NullText, "界面操作的修改已落库");

    // ---- 时间列 ----
    var idxOfId0 = tab.Rows.ToList().FindIndex(r => r[0] == id0);
    tab.Rows[idxOfId0][4] = "2025-12-31 23:59:59";
    Apply(tab);
    Check(Q($"SELECT created_at FROM users WHERE id = {id0}") == "2025-12-31 23:59:59", $"时间列更新（{Q($"SELECT created_at FROM users WHERE id = {id0}")}）");

    // ---- 增 + 删 + 改 一起提交 ----
    var before = long.Parse(Q("SELECT COUNT(*) FROM users"));
    var added = tab.AddRecord()!;
    added[1] = "新用户";
    added[2] = "new_user@example.com";
    added[3] = "28";
    string del5 = tab.Rows[5][0], del6 = tab.Rows[6][0];
    tab.DeleteRecords(new[] { tab.Rows[5], tab.Rows[6] });
    tab.Rows[4][1] = "一起保存";
    string id4 = tab.Rows[4][0];
    Check(added.State == RowState.New && tab.Rows[5].State == RowState.Deleted, "新增行和待删除行标记正确");
    Settle(20);
    // 界面上单元格要立即显示新值（右键「设置为 NULL」等代码改值的路径靠这个）
    var shown = win.GetVisualDescendants().OfType<DataGridRow>().FirstOrDefault(r => r.DataContext == tab.Rows[4])?
        .GetVisualDescendants().OfType<DataGridCell>().OrderBy(c => c.Bounds.X).Select(c => c.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault()?.Text).ToList();
    Check(shown is not null && shown.Count > 1 && shown[1] == "一起保存", $"代码改值后单元格立即刷新（显示 {(shown is null ? "未找到行" : string.Join("|", shown))}）");
    Save(win, Path.Combine(outDir, $"{tag}-edit-pending.png"));
    Apply(tab);
    Check(long.Parse(Q("SELECT COUNT(*) FROM users")) == before + 1 - 2, $"增 1 删 2 后行数正确：{tab.StatusText}");
    Check(Q("SELECT name FROM users WHERE email = 'new_user@example.com'") == "新用户", "新记录已插入");
    Check(Q($"SELECT age FROM users WHERE email = 'new_user@example.com'") == "28", "新记录未填的列取数据库默认值之外，填了的列值正确");
    Check(Q($"SELECT COUNT(*) FROM users WHERE id IN ({del5}, {del6})") == "0", "两条记录已删除");
    Check(Q($"SELECT name FROM users WHERE id = {id4}") == "一起保存", "同批次的修改已保存");

    // ---- 失败回滚：同一批里一条合法修改 + 一条违反 NOT NULL ----
    string id7 = tab.Rows[7][0], name7 = tab.Rows[7][1];
    tab.Rows[7][1] = "应当回滚";
    tab.SetCell(tab.Rows[8], 1, null);
    Apply(tab);
    Check(tab.HasChanges && tab.StatusText.StartsWith("保存失败"), $"违反约束时报错且保留修改：{tab.StatusText}");
    Check(Q($"SELECT name FROM users WHERE id = {id7}") == name7, "同批次的合法修改已回滚，库里没变");
    PumpUntil(tab.DiscardChangesCommand.ExecuteAsync(null)); Settle(20);
    Check(!tab.HasChanges && tab.Rows.First(r => r[0] == id7)[1] == name7, "放弃更改后恢复原值");

    // ---- 有未保存修改时翻页 ----
    tab.Rows[0][1] = "不该保存";
    string idFirst = tab.Rows[0][0];
    var keepConfirm = tab.Confirm;
    tab.Confirm = (_, _) => Task.FromResult(false);
    PumpUntil(tab.NextPageCommand.ExecuteAsync(null)); Settle(10);
    Check(tab.PageNumber == 1 && tab.HasChanges, $"翻页时选「不放弃」则停留在本页，修改还在（页 {tab.PageNumber} 改动 {tab.HasChanges} 下一页 {tab.HasMore} 行 {tab.Rows.Count} {tab.StatusText}）");
    tab.Confirm = (_, _) => Task.FromResult(true);
    PumpUntil(tab.NextPageCommand.ExecuteAsync(null)); Settle(20);
    Check(tab.PageNumber == 2 && !tab.HasChanges && Q($"SELECT name FROM users WHERE id = {idFirst}") != "不该保存", "选「放弃」后翻页，修改未落库");
    tab.Confirm = keepConfirm;
    PumpUntil(tab.FirstPageCommand.ExecuteAsync(null)); Settle(10);

    // ---- 无主键、有完全相同的行 ----
    vm.SelectedNode = dup;
    vm.Status = string.Empty;
    Settle(10);
    PumpUntil(vm.OpenTableAsync(dup)); Settle(30);
    var d = (TableDataTab)vm.SelectedTab!;
    Check(d.IsEditable && d.LocatorNote.Contains("全部字段"), $"无主键表：{d.LocatorNote}");
    d.Rows.First(r => r[0] == "1")[1] = "z";
    Apply(d);
    Save(win, Path.Combine(outDir, $"{tag}-duplicate.png"));
    Check(d.HasChanges && d.StatusText.Contains("匹配到 2 行") && Q("SELECT COUNT(*) FROM dup_rows WHERE b = 'z'") == "0", $"重复行无法唯一定位时拒绝修改：{d.StatusText}");
    PumpUntil(d.DiscardChangesCommand.ExecuteAsync(null)); Settle(10);
    d.Rows.First(r => r[0] == "2")[1] = "w";
    Apply(d);
    Check(Q("SELECT COUNT(*) FROM dup_rows WHERE b = 'w'") == "1", "无主键表里唯一的行可以正常修改");

    // ---- 视图只读 ----
    PumpUntil(vm.OpenTableAsync(view)); Settle(30);
    var v = (TableDataTab)vm.SelectedTab!;
    Check(!v.IsEditable && v.AddRecord() is null, "视图只读");

    foreach (var t in vm.Tabs.OfType<TableDataTab>().ToList()) PumpUntil(vm.CloseTabAsync(t));
    return failures;
}

/// <summary>筛选 / 排序、导出向导五种格式、转储 SQL 文件并回放。</summary>
static int RunFilterExportChecks(MainViewModel vm, MainWindow win, string outDir, string tag, ObjectNode users, ObjectNode container)
{
    var failures = 0;
    void Check(bool ok, string what) { Console.WriteLine($"   {(ok ? "OK " : "FAIL")} [筛选导出] {what}"); if (!ok) failures++; }
    var profile = users.Profile!;
    var driver = DriverRegistry.Get(profile.Engine);

    string Q(string sql, string? database = null)
    {
        async Task<string> Run()
        {
            await using var c = await ConnectionManager.OpenDedicatedAsync(profile, database ?? users.Database);
            await using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            var v = await cmd.ExecuteScalarAsync();
            return new GridRow(new[] { v is DBNull ? null : v })[0];
        }
        var t = Run();
        PumpUntil(t);
        return t.IsFaulted ? $"!!{t.Exception!.GetBaseException().Message}" : t.Result;
    }
    void Exec(string sql, string? database = null) => Q(sql, database);

    PumpUntil(vm.OpenTableAsync(users)); Settle(30);
    var tab = (TableDataTab)vm.SelectedTab!;
    PumpUntil(tab.FirstPageCommand.ExecuteAsync(null)); Settle(10);
    void Apply() { PumpUntil(tab.ApplyFilterCommand.ExecuteAsync(null)); Settle(15); }
    long Total()
    {
        // 界面上的记录总数：翻到末页算出来，和库里的 COUNT 对比
        PumpUntil(tab.LastPageCommand.ExecuteAsync(null)); Settle(5);
        var total = tab.Offset + tab.Rows.Count;
        PumpUntil(tab.FirstPageCommand.ExecuteAsync(null)); Settle(5);
        return total;
    }

    // ---- 可视化筛选：两条条件 并且 ----
    tab.ShowFilterSort = true; Settle(5);
    Check(tab.Filters.Count == 1, "打开筛选面板自动给出一行条件");
    var f1 = tab.Filters[0];
    f1.Column = "age"; f1.Operator = Oarloom.Core.Query.FilterOperator.Greater; f1.Value = "60";
    tab.AddFilter();
    var f2 = tab.Filters[1];
    f2.Column = "name"; f2.Operator = Oarloom.Core.Query.FilterOperator.Contains; f2.Value = "1";
    Settle(10);
    Save(win, Path.Combine(outDir, $"{tag}-filter-panel.png"));
    Apply();
    var expect = Q($"SELECT COUNT(*) FROM users WHERE age > 60 AND name LIKE '%1%'");
    Check(Total().ToString() == expect && tab.ActiveWhere.Contains("AND"), $"并且：age > 60 且 name 包含 1 → {expect} 条（{tab.ActiveWhere}）");

    f2.Connector = "或者"; Apply();
    expect = Q($"SELECT COUNT(*) FROM users WHERE age > 60 OR name LIKE '%1%'");
    Check(Total().ToString() == expect, $"或者 → {expect} 条");

    f2.Enabled = false; Apply();
    Check(Total().ToString() == Q("SELECT COUNT(*) FROM users WHERE age > 60"), "取消勾选的条件不生效");

    tab.Filters.Clear(); tab.AddFilter();
    var f = tab.Filters[0];
    f.Column = "id"; f.Operator = Oarloom.Core.Query.FilterOperator.InList; f.Value = "1, 2, 3";
    Apply();
    Check(Total().ToString() == Q("SELECT COUNT(*) FROM users WHERE id IN (1,2,3)"), "在列表 1,2,3");

    f.Column = "age"; f.Operator = Oarloom.Core.Query.FilterOperator.Between; f.Value = "20"; f.Value2 = "22";
    Apply();
    Check(Total().ToString() == Q("SELECT COUNT(*) FROM users WHERE age BETWEEN 20 AND 22"), "介于 20 和 22");

    f.Column = "email"; f.Operator = Oarloom.Core.Query.FilterOperator.IsNull;
    Apply();
    Check(Total().ToString() == Q("SELECT COUNT(*) FROM users WHERE email IS NULL"), $"是 null（{Q("SELECT COUNT(*) FROM users WHERE email IS NULL")} 条）");

    f.Column = "age"; f.Operator = Oarloom.Core.Query.FilterOperator.BeginsWith; f.Value = "3";
    Apply();
    Check(!tab.StatusText.StartsWith("载入失败") && Total().ToString() == Q($"SELECT COUNT(*) FROM users WHERE {driver.AsText("age")} LIKE '3%'"),
        $"数字列上用「开始以」（PG 需转文本）：{tab.StatusText}");

    f.Column = "name"; f.Operator = Oarloom.Core.Query.FilterOperator.Equal; f.Value = "x' OR '1'='1";
    Apply();
    Check(!tab.StatusText.StartsWith("载入失败") && tab.Rows.Count == 0, $"值里带引号不会被当成 SQL：{tab.StatusText}");
    f.Value = @"a\' OR 1=1 -- ";
    Apply();
    Check(!tab.StatusText.StartsWith("载入失败") && tab.Rows.Count == 0, $"值里带反斜杠加引号也安全：{tab.StatusText}");

    tab.FilterSqlMode = true;
    tab.WhereClause = "age = 30";
    Apply();
    Check(Total().ToString() == Q("SELECT COUNT(*) FROM users WHERE age = 30"), "SQL 模式手写 WHERE");
    tab.FilterSqlMode = false;

    // ---- 排序 ----
    PumpUntil(tab.ClearFilterSortCommand.ExecuteAsync(null)); Settle(10);
    Check(tab.ActiveWhere == "", "清除筛选");
    tab.ShowFilterSort = true;
    tab.AddSort();
    Settle(5);
    tab.Sorts[0].Column = "age"; tab.Sorts[0].Direction = "降序";
    tab.AddSort();
    tab.Sorts[1].Column = "id"; tab.Sorts[1].Direction = "升序";
    Apply();
    Check(tab.Rows[0][3] == Q("SELECT MAX(age) FROM users") && tab.Rows[0][0] == Q($"SELECT MIN(id) FROM users WHERE age = {Q("SELECT MAX(age) FROM users")}"),
        $"多字段排序 age 降序、id 升序（{tab.ActiveOrder}）");
    var view = win.GetVisualDescendants().OfType<TableDataView>().First(v => v.DataContext == tab);
    var grid = view.GetVisualDescendants().OfType<DataGrid>().First();
    Settle(10);
    var ageHeader = grid.Columns[3].Header is StackPanel ahp ? string.Join("/", ahp.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text)) : grid.Columns[3].Header?.ToString();
    Check(ageHeader?.StartsWith("age ↓") == true, $"列头显示排序箭头（{ageHeader}）");
    Save(win, Path.Combine(outDir, $"{tag}-sort-panel.png"));

    PumpUntil(tab.ToggleSortByColumnAsync("name")); Settle(10);
    var asc = tab.ActiveOrder;
    PumpUntil(tab.ToggleSortByColumnAsync("name")); Settle(10);
    var desc = tab.ActiveOrder;
    PumpUntil(tab.ToggleSortByColumnAsync("name")); Settle(10);
    Check(asc.EndsWith("ASC") && desc.EndsWith("DESC") && tab.ActiveOrder == "", $"点列头：升序 → 降序 → 取消（{asc} / {desc}）");

    // ---- 快捷筛选（单元格右键「筛选 → 等于此值」） ----
    tab.SelectedIndex = 5;
    var age5 = tab.Rows[5][3];
    PumpUntil(tab.QuickFilterAsync(3, Oarloom.Core.Query.FilterOperator.Equal)); Settle(10);
    Check(tab.Rows.Count > 0 && tab.Rows.All(r => r[3] == age5), $"快捷筛选 age 等于 {age5}");
    PumpUntil(tab.ClearFilterSortCommand.ExecuteAsync(null)); Settle(10);

    // ---- 导出：表数据页带筛选导出，五种格式 ----
    tab.Filters.Clear(); tab.AddFilter();
    tab.Filters[0].Column = "age"; tab.Filters[0].Operator = Oarloom.Core.Query.FilterOperator.GreaterOrEqual; tab.Filters[0].Value = "50";
    Apply();
    var filtered = long.Parse(Q("SELECT COUNT(*) FROM users WHERE age >= 50"));

    ExportWizardViewModel? wizard = null;
    vm.ShowExportWizard = w => { wizard = w; return Task.CompletedTask; };
    var exportDir = Path.Combine(outDir, $"export-{tag}");
    if (Directory.Exists(exportDir)) Directory.Delete(exportDir, true);

    PumpUntil(vm.ExportTableDataAsync(tab));
    Check(wizard is not null && wizard.Items.Count == 1 && wizard.Items[0].Where.Contains("50"), "表数据页「导出」带上当前筛选条件");
    foreach (var fmt in Enum.GetValues<Oarloom.Core.Export.ExportFormat>())
    {
        wizard!.OutputFolder = exportDir;
        wizard.Format = fmt;
        PumpUntil(wizard.StartAsync(), 120000);
        var file = Path.Combine(exportDir, wizard.Items[0].FileName);
        var ok = File.Exists(file) && !File.Exists(file + ".part");
        long rows = -1;
        try
        {
            switch (fmt)
            {
                case Oarloom.Core.Export.ExportFormat.Csv:
                    var bytes = File.ReadAllBytes(file);
                    var csv = File.ReadAllLines(file);
                    ok &= bytes.Length > 3 && bytes[0] == 0xEF && csv[0] == "id,name,email,age,created_at";
                    rows = csv.Length - 1;
                    break;
                case Oarloom.Core.Export.ExportFormat.Txt:
                    var txt = File.ReadAllLines(file);
                    ok &= txt[0] == "id\tname\temail\tage\tcreated_at";
                    rows = txt.Length - 1;
                    break;
                case Oarloom.Core.Export.ExportFormat.Json:
                    using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file)))
                    {
                        rows = doc.RootElement.GetArrayLength();
                        ok &= doc.RootElement[0].GetProperty("age").ValueKind == System.Text.Json.JsonValueKind.Number;
                    }
                    break;
                case Oarloom.Core.Export.ExportFormat.Excel:
                    using (var zip = System.IO.Compression.ZipFile.OpenRead(file))
                    using (var sheet = zip.GetEntry("xl/worksheets/sheet1.xml")!.Open())
                    {
                        var xml = System.Xml.Linq.XDocument.Load(sheet);
                        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
                        rows = xml.Descendants(ns + "row").Count() - 1;
                        ok &= zip.GetEntry("xl/workbook.xml") is not null;
                    }
                    break;
                case Oarloom.Core.Export.ExportFormat.Sql:
                    var sql = File.ReadAllText(file);
                    rows = sql.Split('\n').Count(l => l.StartsWith("("));
                    ok &= sql.StartsWith("INSERT INTO");
                    break;
            }
        }
        catch (Exception ex) { ok = false; Console.WriteLine($"   解析失败：{ex.Message}"); }
        Check(ok && rows == filtered, $"导出 {fmt}：{rows} 行（应为 {filtered}）{wizard.ProgressText}");
    }

    // ---- 导出向导：整库的表和视图 ----
    PumpUntil(vm.ExportObjectsAsync(container.Children.FirstOrDefault(c => c.Kind == DbObjectKind.TableFolder) ?? container)); Settle(10);
    Check(wizard is not null && wizard.Items.Count >= 4 && wizard.Items.All(i => i.Checked), $"对象页导出向导列出全部表和视图（{wizard?.Items.Count} 个）");
    wizard!.OutputFolder = Path.Combine(exportDir, "all");
    wizard.Format = Oarloom.Core.Export.ExportFormat.Csv;
    var ew = new ExportWizard(wizard) { Width = 680, Height = 500 };
    ew.Show(); Pump(5);
    wizard.Step = 1; Settle(10);
    Save(ew, Path.Combine(outDir, $"{tag}-export-step2.png"));
    PumpUntil(wizard.StartAsync(), 120000); Settle(10);
    Save(ew, Path.Combine(outDir, $"{tag}-export-log.png"));
    ew.Close();
    var usersCsv = Path.Combine(wizard.OutputFolder, "users.csv");
    Check(wizard.Items.All(i => i.State.StartsWith("完成")) && File.ReadAllLines(usersCsv).Length - 1 == long.Parse(Q("SELECT COUNT(*) FROM users")),
        $"批量导出全部完成，users.csv 行数与库一致（{wizard.ProgressText}）");

    // ---- 转储 SQL 文件并回放到新库 ----
    var dumpFile = Path.Combine(exportDir, "dump.sql");
    vm.PickSaveSqlFile = _ => Task.FromResult<string?>(dumpFile);
    vm.Alert = (_, _) => Task.CompletedTask;
    PumpUntil(vm.DumpStructureAndDataAsync(container), 120000); Settle(10);
    Check(File.Exists(dumpFile) && vm.Status.StartsWith("转储完成"), $"转储 SQL 文件：{vm.Status}");

    var tableNames = new[] { "users", "orders", "dup_rows" }.Where(t => Q($"SELECT COUNT(*) FROM {driver.QuoteIdentifier(t)}").All(char.IsDigit)).ToList();
    string? restoreDb = null;
    ConnectionProfile restoreProfile = profile;
    switch (profile.Engine)
    {
        case DbEngine.Sqlite:
            restoreProfile = profile.Clone();
            restoreProfile.Database = Path.Combine(exportDir, "restore.db");
            SqliteDriver.CreateDatabaseFile(restoreProfile.Database);
            break;
        case DbEngine.MySql:
            Exec("DROP DATABASE IF EXISTS shop_restore"); Exec("CREATE DATABASE shop_restore DEFAULT CHARSET utf8mb4");
            restoreDb = "shop_restore";
            break;
        case DbEngine.PostgreSql:
            Exec("DROP DATABASE IF EXISTS shop_restore", "postgres"); Exec("CREATE DATABASE shop_restore", "postgres");
            restoreDb = "shop_restore";
            break;
    }
    async Task<string> Replay()
    {
        await using var c = await ConnectionManager.OpenDedicatedAsync(restoreProfile, restoreDb);
        var outcome = await new Oarloom.Core.Query.QueryExecutor().ExecuteScriptAsync(c, File.ReadAllText(dumpFile));
        return outcome.Error ?? "";
    }
    var replay = Replay(); PumpUntil(replay, 120000);
    Check(replay.Result == "", $"转储文件在空库里回放成功 {replay.Result}");
    foreach (var t in tableNames)
    {
        async Task<string> Count()
        {
            await using var c = await ConnectionManager.OpenDedicatedAsync(restoreProfile, restoreDb);
            await using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT COUNT(*) FROM {driver.QuoteIdentifier(t)}";
            return Convert.ToString(await cmd.ExecuteScalarAsync())!;
        }
        var cnt = Count(); PumpUntil(cnt);
        Check(!cnt.IsFaulted && cnt.Result == Q($"SELECT COUNT(*) FROM {driver.QuoteIdentifier(t)}"), $"回放后 {t} 行数一致（{(cnt.IsFaulted ? cnt.Exception!.GetBaseException().Message : cnt.Result)}）");
    }
    async Task<string> InsertAfterRestore()
    {
        await using var c = await ConnectionManager.OpenDedicatedAsync(restoreProfile, restoreDb);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO users (name, email, age) VALUES ('回放后新增', 'restore_new@example.com', 1)";
        return (await cmd.ExecuteNonQueryAsync()).ToString();
    }
    var ins = InsertAfterRestore(); PumpUntil(ins);
    Check(!ins.IsFaulted, $"回放后自增主键可继续插入 {(ins.IsFaulted ? ins.Exception!.GetBaseException().Message : "")}");

    PumpUntil(vm.CloseTabAsync(tab));
    return failures;
}

/// <summary>
/// 表设计器底层：新建表 → 读回比对（脚本应为空）→ 行为验证（自增、默认值、唯一、检查、外键）→
/// 复杂修改 → 读回比对 → 数据保留验证。不经过界面，直接验证读取与生成两端一致。
/// </summary>
static int RunDesignerCoreChecks(ConnectionProfile profile, string database, string? schema)
{
    var failures = 0;
    void Check(bool ok, string what) { Console.WriteLine($"   {(ok ? "OK " : "FAIL")} [设计器] {what}"); if (!ok) failures++; }
    var engine = profile.Engine;
    var driver = DriverRegistry.Get(engine);
    var designer = Oarloom.Core.Design.DesignerRegistry.Get(engine);
    var conn = Sync(() => ConnectionManager.OpenDedicatedAsync(profile, database));
    if (engine == DbEngine.Sqlite) Exec("PRAGMA foreign_keys = ON");

    T Sync<T>(Func<Task<T>> f) { var t = f(); PumpUntil(t, 60000); return t.GetAwaiter().GetResult(); }
    void Exec(string sql) { Sync(async () => { await using var c = conn.CreateCommand(); c.CommandText = sql; return await c.ExecuteNonQueryAsync(); }); }
    string? Scalar(string sql) => Sync(async () => { await using var c = conn.CreateCommand(); c.CommandText = sql; var v = await c.ExecuteScalarAsync(); return v is null or DBNull ? null : Convert.ToString(v); });
    bool Fails(string sql) { try { Exec(sql); return false; } catch { return true; } }
    string T(string name) => driver.QualifiedName(schema, name);
    string Qi(string n) => driver.QuoteIdentifier(n);

    var (tInt, tVarchar, tDecimal, tTime, tText) = engine switch
    {
        DbEngine.MySql => ("int", "varchar", "decimal", "datetime", "text"),
        DbEngine.Sqlite => ("INTEGER", "VARCHAR", "DECIMAL", "DATETIME", "TEXT"),
        DbEngine.Dameng => ("INT", "VARCHAR", "DECIMAL", "DATETIME", "TEXT"),
        _ => ("integer", "varchar", "numeric", "timestamp", "text")
    };

    foreach (var old in new[] { "dd_design_test", "dd_design_test2" })
        try { Exec($"DROP TABLE {T(old)}"); } catch { }

    // ---------- 新建表 ----------
    var draft = designer.NewTable(database, schema);
    draft.Name = "dd_design_test";
    draft.Comment = engine == DbEngine.Sqlite ? "" : "设计器测试";
    Oarloom.Core.Design.ColumnDesign Col(string name, string type, string len = "", string scale = "") =>
        new() { Name = name, Type = type, Length = len, Scale = scale };
    var id = Col("id", tInt); id.NotNull = true; id.AutoIncrement = true;
    var name = Col("name", tVarchar, "64"); name.NotNull = true; name.DefaultKind = Oarloom.Core.Design.DefaultKind.Text; name.DefaultValue = "";
    if (designer.Features.Comments) name.Comment = "名称";
    var price = Col("price", tDecimal, "10", "2"); price.DefaultKind = Oarloom.Core.Design.DefaultKind.Text; price.DefaultValue = "0";
    var created = Col("created", tTime); created.DefaultKind = Oarloom.Core.Design.DefaultKind.Expression; created.DefaultValue = "CURRENT_TIMESTAMP";
    var note = Col("note", tText);
    var refId = Col("ref_id", tInt);
    draft.Columns.AddRange(new[] { id, name, price, created, note, refId });
    draft.PrimaryKey.Add(id.Id);
    draft.Indexes.Add(new Oarloom.Core.Design.IndexDesign { Name = "ux_design_name", Kind = Oarloom.Core.Design.IndexKind.Unique, Columns = { new() { ColumnId = name.Id } } });
    draft.Indexes.Add(new Oarloom.Core.Design.IndexDesign { Name = "ix_design_price_created", Columns = { new() { ColumnId = price.Id }, new() { ColumnId = created.Id } } });
    draft.Checks.Add(new Oarloom.Core.Design.CheckDesign { Name = "ck_design_price", Expression = "price >= 0" });
    draft.ForeignKeys.Add(new Oarloom.Core.Design.ForeignKeyDesign { Name = "fk_design_ref", Columns = { refId.Id }, RefTable = "users", RefColumns = { "id" }, OnDelete = "SET NULL" });

    Check(designer.Validate(draft) is null, $"新表校验通过 {designer.Validate(draft)}");
    var create = designer.BuildScript(null, draft);
    Console.WriteLine("      --- 建表脚本 ---\n      " + create.ToText().Replace("\n", "\n      "));
    try { Sync(async () => { await designer.ExecuteAsync(conn, create); return 0; }); Check(true, "执行建表脚本"); }
    catch (Exception ex) { Check(false, $"执行建表脚本：{ex.GetBaseException().Message}"); conn.Dispose(); return failures; }

    Oarloom.Core.Design.TableDesign Reload(string table) => Sync(() => designer.LoadAsync(conn, database, schema, table));

    // 草稿按名字对到读回来的结构上（Id 不同），再让设计器对比：一致时脚本应为空
    void RoundTrip(Oarloom.Core.Design.TableDesign expected, string label)
    {
        var loaded = Reload(expected.Name);
        var rekeyed = loaded.Clone();
        rekeyed.Comment = expected.Comment;
        var map = new Dictionary<Guid, Guid>();
        rekeyed.Columns = expected.Columns.Select(e =>
        {
            var l = loaded.Columns.FirstOrDefault(c => c.Name == e.Name);
            var c = e.Clone();
            var cid = l?.Id ?? Guid.NewGuid();
            map[e.Id] = cid;
            var copy = new Oarloom.Core.Design.ColumnDesign { Id = cid };
            foreach (var prop in typeof(Oarloom.Core.Design.ColumnDesign).GetProperties().Where(pp => pp.CanWrite && pp.Name != "Id"))
                prop.SetValue(copy, prop.GetValue(c));
            copy.OriginalName = l?.OriginalName;
            copy.SerialSequence = l?.SerialSequence;
            return copy;
        }).ToList();
        if (designer.Features.ReorderColumns == false)
            rekeyed.Columns = rekeyed.Columns.OrderBy(c => loaded.Columns.FindIndex(x => x.Id == c.Id)).ToList();
        rekeyed.PrimaryKey = expected.PrimaryKey.Select(x => map[x]).ToList();
        rekeyed.Indexes = expected.Indexes.Select(e =>
        {
            var cols = e.Columns.Select(c => map[c.ColumnId]).ToList();
            var l = loaded.Indexes.FirstOrDefault(i => (i.Name == e.Name && e.Name != "") || i.Columns.Select(c => c.ColumnId).SequenceEqual(cols));
            var n = e.Clone();
            n = new Oarloom.Core.Design.IndexDesign { Id = l?.Id ?? Guid.NewGuid(), OriginalName = l?.OriginalName, Name = l?.Name ?? e.Name,
                Kind = e.Kind, Method = l?.Method ?? e.Method, Comment = e.Comment, IsConstraint = l?.IsConstraint ?? false,
                Columns = e.Columns.Select(c => new Oarloom.Core.Design.IndexColumn { ColumnId = map[c.ColumnId], Prefix = c.Prefix, Descending = c.Descending }).ToList() };
            return n;
        }).ToList();
        // MySQL 建外键时自动建的同名索引是真实存在的索引，算进预期
        rekeyed.Indexes.AddRange(loaded.Indexes.Where(i => expected.ForeignKeys.Any(f => f.Name == i.Name) && rekeyed.Indexes.All(x => x.Name != i.Name)));
        rekeyed.ForeignKeys = expected.ForeignKeys.Select(e =>
        {
            var cols = e.Columns.Select(c => map[c]).ToList();
            var l = loaded.ForeignKeys.FirstOrDefault(f => f.Columns.SequenceEqual(cols));
            return new Oarloom.Core.Design.ForeignKeyDesign { Id = l?.Id ?? Guid.NewGuid(), OriginalName = l?.OriginalName, Name = l?.Name ?? e.Name,
                Columns = cols, RefSchema = e.RefSchema, RefTable = e.RefTable, RefColumns = e.RefColumns.ToList(), OnDelete = e.OnDelete, OnUpdate = e.OnUpdate };
        }).ToList();
        rekeyed.Checks = expected.Checks.Select(e =>
        {
            var l = loaded.Checks.FirstOrDefault(c => c.Name == e.Name) ?? loaded.Checks.FirstOrDefault();
            return new Oarloom.Core.Design.CheckDesign { Id = l?.Id ?? Guid.NewGuid(), OriginalName = l?.OriginalName, Name = l?.Name ?? e.Name, Expression = l?.Expression ?? e.Expression };
        }).ToList();
        Check(loaded.Checks.Count == expected.Checks.Count, $"{label}：检查约束读回 {loaded.Checks.Count} 个（{string.Join(" | ", loaded.Checks.Select(c => c.Expression))}）");
        var diff = designer.BuildScript(loaded, rekeyed);
        Check(diff.IsEmpty, $"{label}：读回的结构与设计一致{(diff.IsEmpty ? "" : "，多余脚本：\n" + diff.ToText())}");
    }

    RoundTrip(draft, "新建表");

    // ---------- 行为 ----------
    Exec($"INSERT INTO {T("dd_design_test")} ({Qi("note")}) VALUES ('第一行')");
    Check(Scalar($"SELECT {Qi("id")} FROM {T("dd_design_test")}") == "1", "自增主键生成 1");
    Check(Scalar($"SELECT {Qi("price")} FROM {T("dd_design_test")}") is "0" or "0.00", $"数值默认值 0（{Scalar($"SELECT {Qi("price")} FROM {T("dd_design_test")}")}）");
    Check(Scalar($"SELECT {Qi("created")} FROM {T("dd_design_test")}") is not null, "时间默认值 CURRENT_TIMESTAMP 生效");
    Exec($"INSERT INTO {T("dd_design_test")} ({Qi("name")}, {Qi("note")}) VALUES ('b', '第二行')");
    Check(Fails($"INSERT INTO {T("dd_design_test")} ({Qi("name")}) VALUES ('b')"), "唯一索引生效（重复 name 被拒绝）");
    Check(Fails($"INSERT INTO {T("dd_design_test")} ({Qi("name")}, {Qi("price")}) VALUES ('c', -1)"), "检查约束生效（price = -1 被拒绝）");
    Check(Fails($"INSERT INTO {T("dd_design_test")} ({Qi("name")}, {Qi("ref_id")}) VALUES ('d', 99999999)"), "外键生效（引用不存在的 users.id 被拒绝）");
    Exec($"INSERT INTO {T("dd_design_test")} ({Qi("name")}, {Qi("note")}, {Qi("ref_id")}) VALUES ('c', '第三行', 1)");

    // ---------- 复杂修改 ----------
    var original = Reload("dd_design_test");
    var edit = original.Clone();
    var cNote = edit.Columns.First(c => c.Name == "note");
    cNote.Name = "remark";
    var cName = edit.Columns.First(c => c.Name == "name");
    cName.Length = "100";
    if (designer.Features.Comments) cName.Comment = "名称（加长）";
    var cPrice = edit.Columns.First(c => c.Name == "price");
    cPrice.Length = "12"; cPrice.Scale = "3";
    var status = Col("status", tVarchar, "20"); status.NotNull = true; status.DefaultKind = Oarloom.Core.Design.DefaultKind.Text; status.DefaultValue = "new";
    edit.Columns.Insert(edit.Columns.IndexOf(cName) + 1, status);
    var cCreated = edit.Columns.First(c => c.Name == "created");
    edit.Columns.Remove(cCreated);
    var ixPrice = edit.Indexes.First(i => i.Columns.Any(c => c.ColumnId == cCreated.Id));
    ixPrice.Columns.RemoveAll(c => c.ColumnId == cCreated.Id);         // 界面删字段时同步把它从索引里拿掉
    edit.Indexes.RemoveAll(i => i.Name == "ux_design_name" || (i.IsConstraint && i.Columns.Any(c => c.ColumnId == cName.Id)));
    edit.Indexes.Add(new Oarloom.Core.Design.IndexDesign { Name = "ix_design_status", Columns = { new() { ColumnId = status.Id } } });
    edit.ForeignKeys.Clear();
    edit.Checks.Clear();
    edit.Checks.Add(new Oarloom.Core.Design.CheckDesign { Name = "ck_design_price_max", Expression = "price < 100000" });
    edit.Name = "dd_design_test2";
    if (designer.Features.Comments) edit.Comment = "设计器测试（已修改）";

    var alter = designer.BuildScript(original, edit);
    Console.WriteLine("      --- 改表脚本 ---\n      " + alter.ToText().Replace("\n", "\n      "));
    try { Sync(async () => { await designer.ExecuteAsync(conn, alter); return 0; }); Check(true, "执行改表脚本"); }
    catch (Exception ex) { Check(false, $"执行改表脚本：{ex.GetBaseException().Message} {(ex as Oarloom.Core.Design.DesignExecutionException)?.Statement}"); conn.Dispose(); return failures; }

    RoundTrip(edit, "复杂修改后");
    Check(Scalar($"SELECT COUNT(*) FROM {T("dd_design_test2")}") == "3", "修改后 3 行数据都在");
    Check(Scalar($"SELECT {Qi("remark")} FROM {T("dd_design_test2")} WHERE {Qi("name")} = 'c'") == "第三行", "改名的列数据保留");
    Check(Scalar($"SELECT COUNT(*) FROM {T("dd_design_test2")} WHERE {Qi("status")} = 'new'") == "3", "新增的非空列用默认值填充已有行");
    Check(!Fails($"INSERT INTO {T("dd_design_test2")} ({Qi("name")}) VALUES ('b')"), "删掉唯一索引后可以插入重复 name");
    Check(Fails($"INSERT INTO {T("dd_design_test2")} ({Qi("name")}, {Qi("price")}) VALUES ('e', 200000)"), "新检查约束生效");
    Check(!Fails($"INSERT INTO {T("dd_design_test2")} ({Qi("name")}, {Qi("ref_id")}) VALUES ('f', 99999999)"), "删掉外键后不再校验引用");

    // ---------- 主键改为联合主键 ----------
    var before = Reload("dd_design_test2");
    var pkEdit = before.Clone();
    pkEdit.PrimaryKey.Add(pkEdit.Columns.First(c => c.Name == "status").Id);
    if (engine == DbEngine.Sqlite)
    {
        Check(designer.Validate(pkEdit) is { } msg && msg.Contains("自动递增"), "SQLite 联合主键上保留自增会被校验拦下");
        pkEdit.Columns.First(c => c.Name == "id").AutoIncrement = false;   // 界面上改联合主键时由用户去掉自增
    }
    var pkScript = designer.BuildScript(before, pkEdit);
    Console.WriteLine("      --- 改主键脚本 ---\n      " + pkScript.ToText().Replace("\n", "\n      "));
    try
    {
        Sync(async () => { await designer.ExecuteAsync(conn, pkScript); return 0; });
        RoundTrip(pkEdit, "改为联合主键后");
    }
    catch (Exception ex) { Check(false, $"改主键：{ex.GetBaseException().Message}"); }

    // ---------- 调整字段顺序（仅 MySQL / SQLite 支持） ----------
    if (designer.Features.ReorderColumns)
    {
        var b2 = Reload("dd_design_test2");
        var moveEdit = b2.Clone();
        var remark = moveEdit.Columns.First(c => c.Name == "remark");
        moveEdit.Columns.Remove(remark);
        moveEdit.Columns.Insert(1, remark);
        var moveScript = designer.BuildScript(b2, moveEdit);
        try
        {
            Sync(async () => { await designer.ExecuteAsync(conn, moveScript); return 0; });
            var after = Reload("dd_design_test2");
            Check(after.Columns[1].Name == "remark", $"字段上移到第二位（{string.Join(",", after.Columns.Select(c => c.Name))}）");
            Check(Scalar($"SELECT {Qi("remark")} FROM {T("dd_design_test2")} WHERE {Qi("name")} = 'c'") == "第三行", "调整顺序后数据保留");
        }
        catch (Exception ex) { Check(false, $"调整字段顺序：{ex.GetBaseException().Message}"); }
    }

    try { Exec($"DROP TABLE {T("dd_design_test2")}"); } catch { }
    conn.Dispose();
    return failures;
}

/// <summary>设计表界面：已有表打开无改动、界面新建表、界面修改表、未保存关闭提示。</summary>
static int RunDesignerUiChecks(MainViewModel vm, MainWindow win, string outDir, string tag, ObjectNode container, string[] existingTables)
{
    var failures = 0;
    void Check(bool ok, string what) { Console.WriteLine($"   {(ok ? "OK " : "FAIL")} [设计表界面] {what}"); if (!ok) failures++; }
    var profile = container.Profile!;
    var driver = DriverRegistry.Get(profile.Engine);
    string? Q(string sql)
    {
        async Task<string?> Run()
        {
            await using var c = await ConnectionManager.OpenDedicatedAsync(profile, container.Database);
            await using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            var v = await cmd.ExecuteScalarAsync();
            return v is null or DBNull ? null : Convert.ToString(v);
        }
        var t = Run(); PumpUntil(t);
        return t.IsFaulted ? "!!" + t.Exception!.GetBaseException().Message : t.Result;
    }
    string T(string n) => driver.QualifiedName(container.Schema, n);

    // ---- 已有表打开后不应有「修改」 ----
    foreach (var name in existingTables)
    {
        var node = new ObjectNode { Name = name, Kind = DbObjectKind.Table, Profile = profile, Database = container.Database, Schema = container.Schema, Parent = container };
        PumpUntil(vm.DesignTableAsync(node)); Settle(30);
        var d = vm.SelectedTab as DesignTableTab;
        d?.RefreshPreview();
        Check(d is not null && d.Columns.Count > 0 && !d.HasChanges, $"打开 {name} 无改动（字段 {d?.Columns.Count}，索引 {d?.Indexes.Count}，外键 {d?.ForeignKeys.Count}）{(d?.HasChanges == true ? "\n" + d.SqlPreview : "")}");
        if (name == "orders" && d is not null)
        {
            d.SubTab = 2; Settle(10);
            Save(win, Path.Combine(outDir, $"{tag}-design-fk.png"));
        }
        if (d is not null) PumpUntil(vm.CloseTabAsync(d));
    }

    try { Q($"DROP TABLE {T("dd_ui_table")}"); Q($"DROP TABLE {T("dd_ui_table2")}"); } catch { }

    // ---- 界面新建表 ----
    var keepPrompt = vm.Prompt;
    vm.Prompt = (_, _, _) => Task.FromResult<string?>("dd_ui_table");
    vm.PickColumns = (title, available, selected, _) => Task.FromResult<IReadOnlyList<IndexColumnChoice>?>(
        title == "被引用的字段" ? new[] { new IndexColumnChoice("id", "", false) }
        : title == "外键字段" ? new[] { new IndexColumnChoice("user_id", "", false) }
        : new[] { new IndexColumnChoice("code", "", false), new IndexColumnChoice("amount", "", true) });
    PumpUntil(vm.NewTableAsync(container)); Settle(30);
    var tab = (DesignTableTab)vm.SelectedTab!;
    Check(tab.IsNew && tab.Columns.Count == 1 && tab.Columns[0].Name == "id", "新建表页自动给出第一个字段 id");
    var intType = tab.TypeNames.First(n => n.Equals("int", StringComparison.OrdinalIgnoreCase) || n.Equals("integer", StringComparison.OrdinalIgnoreCase));
    var idRow = tab.Columns[0];
    idRow.Type = intType;
    tab.TogglePrimaryKey();
    idRow.AutoIncrement = true;
    Check(idRow.NotNull && idRow.KeyText == "🔑", "设主键后自动非空并显示钥匙");

    tab.AddColumn();
    var code = tab.SelectedColumn!;
    code.Name = "code";
    code.Type = tab.TypeNames.First(n => n.Equals("varchar", StringComparison.OrdinalIgnoreCase));
    Check(code.Length.Length > 0, $"类型改成 varchar 自动补默认长度（{code.Length}）");
    code.Length = "32";
    code.NotNull = true;
    code.DefaultKindText = "文本";
    code.DefaultValue = "N/A";
    if (tab.Features.Comments) code.Comment = "编码";

    tab.AddColumn();
    var amount = tab.SelectedColumn!;
    amount.Name = "amount";
    amount.Type = tab.TypeNames.First(n => n.Equals("decimal", StringComparison.OrdinalIgnoreCase) || n.Equals("numeric", StringComparison.OrdinalIgnoreCase));
    amount.Length = "10"; amount.Scale = "2";

    tab.AddColumn();
    var userId = tab.SelectedColumn!;
    userId.Name = "user_id";
    userId.Type = intType;
    Check(userId.Length == "" || profile.Engine == DbEngine.MySql, "整数类型不带长度");

    // 中间插一个再删掉：验证插入位置与删除
    tab.SelectedColumn = code;
    tab.InsertColumn();
    Check(tab.Columns.IndexOf(tab.SelectedColumn!) == 1, "插入字段插在选中行之前");
    tab.DeleteColumn();
    Check(tab.Columns.Select(c => c.Name).SequenceEqual(new[] { "id", "code", "amount", "user_id" }), $"删除插入的字段（{string.Join(",", tab.Columns.Select(c => c.Name))}）");

    tab.SubTab = 1;
    PumpUntil(tab.AddIndexCommand.ExecuteAsync(null));
    tab.SelectedIndex!.Name = "ix_ui_code_amount";
    tab.SelectedIndex.KindText = "Unique";
    Check(tab.SelectedIndex.ColumnsText == "code, amount DESC", $"索引字段选择（{tab.SelectedIndex.ColumnsText}）");

    tab.SubTab = 2;
    PumpUntil(tab.AddForeignKeyCommand.ExecuteAsync(null));
    var fk = tab.SelectedForeignKey!;
    fk.Name = "fk_ui_user";
    fk.RefTable = "users";
    PumpUntil(tab.EditRefColumnsCommand.ExecuteAsync(null));
    fk.OnDelete = "CASCADE";
    Check(fk.ColumnsText == "user_id" && fk.RefColumnsText == "id", $"外键：{fk.ColumnsText} → users({fk.RefColumnsText})");
    Settle(10);
    Save(win, Path.Combine(outDir, $"{tag}-design-new-fk.png"));

    tab.SubTab = 0; tab.SelectedColumn = code; Settle(10);
    Save(win, Path.Combine(outDir, $"{tag}-design-new-fields.png"));
    tab.SubTab = 6; Settle(10);
    Check(tab.SqlPreview.Contains("CREATE TABLE"), "SQL 预览显示建表语句");
    Save(win, Path.Combine(outDir, $"{tag}-design-new-sql.png"));

    PumpUntil(tab.SaveCommand.ExecuteAsync(null), 60000); Settle(30);
    Check(!tab.IsNew && !tab.HasChanges && tab.Title.StartsWith("dd_ui_table"), $"保存新表：{tab.StatusText}");
    Check(Q($"SELECT COUNT(*) FROM {T("dd_ui_table")}") == "0", "库里已有新表");
    Q($"INSERT INTO {T("dd_ui_table")} ({driver.QuoteIdentifier("amount")}, {driver.QuoteIdentifier("user_id")}) VALUES (1.5, 1)");
    Check(Q($"SELECT {driver.QuoteIdentifier("code")} FROM {T("dd_ui_table")}") == "N/A" && Q($"SELECT {driver.QuoteIdentifier("id")} FROM {T("dd_ui_table")}") == "1",
        "默认值和自增生效");
    Check(Q($"INSERT INTO {T("dd_ui_table")} ({driver.QuoteIdentifier("user_id")}) VALUES (99999999)")!.StartsWith("!!"), "外键生效");

    // ---- 修改刚建的表（保存后行对象是从库里重新读回来重建的，要重新取） ----
    tab.SubTab = 0;
    tab.SelectedColumn = tab.Columns.First(c => c.Name == "amount");
    tab.AddColumn();
    var remark = tab.SelectedColumn!;
    remark.Name = "remark";
    remark.Type = tab.TypeNames.First(n => n.Equals("varchar", StringComparison.OrdinalIgnoreCase));
    tab.Columns.First(c => c.Name == "code").Length = "64";
    tab.SelectedColumn = tab.Columns.First(c => c.Name == "user_id");
    tab.DeleteColumn();
    Check(tab.ForeignKeys.Count == 0, "删除字段时一并删除引用它的外键");
    if (tab.Features.ReorderColumns)
    {
        tab.SelectedColumn = remark;
        tab.MoveUp();
        Check(tab.Columns[2].Name == "remark", "上移字段");
    }
    tab.SubTab = 6; Settle(5);
    Check(tab.HasChanges && tab.SqlPreview.Contains(profile.Engine == DbEngine.Sqlite ? "INSERT INTO" : "ALTER TABLE"), $"修改后预览为改表语句\n{tab.SqlPreview}");
    Save(win, Path.Combine(outDir, $"{tag}-design-alter-sql.png"));

    // 有未保存修改时关页签：选「不放弃」则保留
    var asked = false;
    tab.Confirm = (_, _) => { asked = true; return Task.FromResult(false); };
    PumpUntil(vm.CloseTabAsync(tab));
    Check(asked && vm.Tabs.Contains(tab), "有未保存修改时关闭会提示，选否则不关");
    tab.Confirm = (_, _) => Task.FromResult(true);

    PumpUntil(tab.SaveCommand.ExecuteAsync(null), 60000); Settle(30);
    Check(!tab.HasChanges && tab.StatusText.StartsWith("已保存"), $"保存修改：{tab.StatusText}");
    Check(Q($"SELECT {driver.QuoteIdentifier("remark")} FROM {T("dd_ui_table")}") is null && !Q($"SELECT COUNT(*) FROM {T("dd_ui_table")}")!.StartsWith("!!"),
        "新字段已加到表里，原有数据还在");
    Check(Q($"SELECT {driver.QuoteIdentifier("user_id")} FROM {T("dd_ui_table")}")!.StartsWith("!!"), "删除的字段已不存在");

    // 重新打开：无改动
    PumpUntil(vm.CloseTabAsync(tab));
    PumpUntil(vm.DesignTableAsync(new ObjectNode { Name = "dd_ui_table", Kind = DbObjectKind.Table, Profile = profile, Database = container.Database, Schema = container.Schema, Parent = container }));
    Settle(30);
    var reopened = (DesignTableTab)vm.SelectedTab!;
    reopened.RefreshPreview();
    Check(!reopened.HasChanges && reopened.Columns.Select(c => c.Name).Contains("remark"), $"重新打开无改动{(reopened.HasChanges ? "\n" + reopened.SqlPreview : "")}");
    PumpUntil(vm.CloseTabAsync(reopened));
    Q($"DROP TABLE {T("dd_ui_table")}");
    vm.Prompt = keepPrompt;
    return failures;
}

/// <summary>
/// 用真实的鼠标、键盘事件复现人工测试发现的问题：点击展开库、筛选面板选字段输入值点应用、排序面板、清除条件、底部 SQL 可选中。
/// </summary>
static void RunRealInputRepro(string outDir)
{
    var vm = new MainViewModel();
    var win = new MainWindow { DataContext = vm, Width = 1400, Height = 820 };
    vm.Alert = (t, m) => { Console.WriteLine($"   [弹框] {t}: {m}"); return Task.CompletedTask; };
    win.Show();
    Pump(6);
    var failures = 0;
    void Check(bool ok, string what) { Console.WriteLine($"   {(ok ? "OK " : "FAIL")} [真实操作] {what}"); if (!ok) failures++; }

    Avalonia.Point Center(Control c) => c.TranslatePoint(new Avalonia.Point(c.Bounds.Width / 2, c.Bounds.Height / 2), win)!.Value;
    void Click(Control c) { var pt = Center(c); win.MouseMove(pt); win.MouseDown(pt, Avalonia.Input.MouseButton.Left); win.MouseUp(pt, Avalonia.Input.MouseButton.Left); Settle(15); }
    void DoubleClick(Control c) { var pt = Center(c); win.MouseDown(pt, Avalonia.Input.MouseButton.Left); win.MouseUp(pt, Avalonia.Input.MouseButton.Left); win.MouseDown(pt, Avalonia.Input.MouseButton.Left, Avalonia.Input.RawInputModifiers.None); win.MouseUp(pt, Avalonia.Input.MouseButton.Left); Settle(15); }
    TreeViewItem? Item(string name) => win.GetVisualDescendants().OfType<TreeViewItem>().FirstOrDefault(i => (i.DataContext as ObjectNode)?.Name == name && i.IsVisible);
    void Expand(string name)
    {
        var item = Item(name);
        var toggle = item?.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().FirstOrDefault();
        if (toggle is null) { Console.WriteLine($"   找不到 {name} 的展开按钮"); return; }
        Click(toggle);
        Settle(40);
    }

    Expand("本地MySQL");
    Check(Item("shop") is not null, "点击展开连接后出现 shop");
    Expand("shop");
    var shopChildren = vm.Tree[0].Children.First(c => c.Name == "shop").Children.Select(c => c.Name).ToList();
    Check(Item("表") is not null, $"点击展开 shop 后出现「表」等分组（节点：{string.Join(",", shopChildren)}；界面可见：{Item("表") is not null}）");
    Save(win, Path.Combine(outDir, "ui-01-expand.png"));

    Expand("表");
    var users = Item("users");
    Check(users is not null, "展开「表」后出现 users");
    if (users is null) { Console.WriteLine($"!! 真实操作 {failures} 项未通过"); return; }
    var header = users.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "users");
    DoubleClick(header);
    Settle(40);
    var tab = vm.SelectedTab as TableDataTab;
    Check(tab is { Rows.Count: > 0 }, $"双击打开 users 数据页（{tab?.Rows.Count} 行）");
    if (tab is null) return;
    var view = win.GetVisualDescendants().OfType<TableDataView>().First(v => v.DataContext == tab);

    // 筛选：点「筛选」→ 字段下拉选 age → 运算符保持「等于」→ 值输入 30 → 点「应用」
    var filterToggle = view.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().First(b => b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "筛选与排序"));
    Click(filterToggle);
    Settle(15);
    var panel = view.FindControl<Border>("FilterPanel")!;
    var combos = panel.GetVisualDescendants().OfType<ComboBox>().Where(c => c.IsVisible).ToList();
    var columnCombo = combos.First(c => c.Items.OfType<string>().Contains("age"));
    Click(columnCombo);
    Settle(15);
    var popupItem = TopLevel.GetTopLevel(columnCombo) is { } _ ? columnCombo.GetLogicalDescendants().OfType<ComboBoxItem>().FirstOrDefault(i => (i.Content as string) == "age") : null;
    if (popupItem is not null) Click(popupItem); else columnCombo.SelectedItem = "age";
    Settle(10);
    var valueBox = panel.GetVisualDescendants().OfType<TextBox>().First(t => t.IsVisible && t.Width == 200);
    Click(valueBox);
    win.KeyTextInput("30");
    Settle(10);
    Console.WriteLine($"   输入后：输入框「{valueBox.Text}」，条件模型 值「{tab.Filters[0].Value}」字段「{tab.Filters[0].Column}」");
    var apply = panel.GetVisualDescendants().OfType<Button>().First(b => b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "应用筛选与排序"));
    Click(apply);
    Settle(40);
    Check(tab.Rows.Count > 0 && tab.Rows.All(r => r[3] == "30"), $"界面操作筛选 age = 30 生效（{tab.Rows.Count} 行，条件：{tab.ActiveWhere}）");
    Save(win, Path.Combine(outDir, "ui-02-filter.png"));

    // 回车应用：改值为 31 后按回车
    Click(valueBox);
    valueBox.SelectAll();
    win.KeyTextInput("31");
    win.KeyPress(Avalonia.Input.Key.Enter, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.Enter, null);
    Settle(40);
    Check(tab.Rows.Count > 0 && tab.Rows.All(r => r[3] == "31"), $"回车应用筛选 age = 31（{tab.Rows.Count} 行，条件：{tab.ActiveWhere}）");

    // 清除：应该清空全部条件并恢复全表
    var clear = panel.GetVisualDescendants().OfType<Button>().First(b => (b.Content as string) == "清除");
    Click(clear);
    Settle(40);
    Check(tab.Filters.Count == 0 && tab.ActiveWhere == "", $"清除后没有任何条件（剩 {tab.Filters.Count} 条，生效条件「{tab.ActiveWhere}」）");

    // 排序：在同一个「筛选与排序」面板里点「添加排序」→ 字段选 age → 方向选 降序 → 应用
    if (!tab.ShowFilterSort) Click(filterToggle);
    Settle(15);
    var sortPanel = view.FindControl<Border>("FilterPanel")!;
    Click(sortPanel.GetVisualDescendants().OfType<Button>().First(b => b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "添加排序")));
    Settle(10);
    var sortCombos = sortPanel.GetVisualDescendants().OfType<ComboBox>().Where(c => c.IsVisible).ToList();
    sortCombos.First(c => c.Items.OfType<string>().Contains("age")).SelectedItem = "age";
    sortCombos.First(c => c.Items.OfType<string>().Contains("降序")).SelectedItem = "降序";
    Settle(5);
    Click(sortPanel.GetVisualDescendants().OfType<Button>().First(b => b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "应用筛选与排序")));
    Settle(40);
    var ages = tab.Rows.Take(5).Select(r => int.Parse(r[3])).ToList();
    Check(ages.Count > 0 && ages.SequenceEqual(ages.OrderByDescending(a => a)) && tab.ActiveOrder.Contains("DESC"), $"界面操作排序 age 降序生效（前几行 {string.Join(",", ages)}，排序「{tab.ActiveOrder}」）");
    Save(win, Path.Combine(outDir, "ui-03-sort.png"));

    // 底部 SQL 能选中复制：真的点进去按 Ctrl+A，看选中的文字
    var sqlBox = view.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(t => t.Name == "SqlBox");
    if (sqlBox is not null)
    {
        Click(sqlBox);
        win.KeyPress(Avalonia.Input.Key.A, Avalonia.Input.RawInputModifiers.Control, Avalonia.Input.PhysicalKey.A, null);
        Settle(10);
    }
    Check(sqlBox is { IsReadOnly: true } && sqlBox.SelectedText.StartsWith("SELECT"), $"底部 SQL 可以选中复制（选中「{sqlBox?.SelectedText}」）");

    // 列头右键：在 age 列头上真实右键 → 点「降序排序」
    var grid = view.GetVisualDescendants().OfType<DataGrid>().First();
    DataGridColumnHeader? AgeHeader() => grid.GetVisualDescendants().OfType<DataGridColumnHeader>()
        .FirstOrDefault(h => h.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text?.StartsWith("age") == true));
    void RightClick(Control c) { var pt = Center(c); win.MouseDown(pt, Avalonia.Input.MouseButton.Right); win.MouseUp(pt, Avalonia.Input.MouseButton.Right); Settle(15); }
    MenuItem? MenuItemOf(string text) => view.LastContextMenu?.Items.OfType<MenuItem>().FirstOrDefault(m => (string?)m.Header == text);
    var ageHeader = AgeHeader();
    Check(ageHeader is not null && ToolTip.GetTip(ageHeader.GetLogicalDescendants().OfType<StackPanel>().First()) is string tip && tip.Contains("类型"), "列头悬停提示字段类型");
    PumpUntil(tab.SortByColumnAsync("age", null)); Settle(20);
    RightClick(AgeHeader()!);
    Check(view.LastContextMenu is { IsOpen: true } && MenuItemOf("降序排序") is not null, $"列头右键弹出菜单（{string.Join(" | ", view.LastContextMenu?.Items.OfType<MenuItem>().Select(m => m.Header) ?? Array.Empty<object>())}）");
    MenuItemOf("降序排序")?.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
    view.LastContextMenu?.Close();
    Settle(40);
    var ages2 = tab.Rows.Take(5).Select(r => int.Parse(r[3])).ToList();
    Check(ages2.Count > 0 && ages2.SequenceEqual(ages2.OrderByDescending(a => a)) && tab.ActiveOrder.Contains("DESC"), $"列头菜单降序排序生效（{string.Join(",", ages2)}）");

    RightClick(AgeHeader()!);
    MenuItemOf("筛选...")?.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
    view.LastContextMenu?.Close();
    Settle(15);
    Check(tab.ShowFilterSort && tab.Filters.LastOrDefault()?.Column == "age", "列头菜单「筛选...」打开筛选面板并带上该列");

    RightClick(AgeHeader()!);
    MenuItemOf("隐藏列")?.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
    view.LastContextMenu?.Close();
    Settle(15);
    Check(grid.Columns.Count(c => !c.IsVisible) == 1, "列头菜单「隐藏列」");
    foreach (var c in grid.Columns) c.IsVisible = true;
    Settle(10);
    Save(win, Path.Combine(outDir, "ui-04-header-menu.png"));

    // 载入失败要看得见：SQL 模式写一个不存在的字段
    tab.Filters.Clear();
    tab.FilterSqlMode = true;
    tab.WhereClause = "no_such_column = 1";
    PumpUntil(tab.ApplyFilterCommand.ExecuteAsync(null)); Settle(20);
    var errorBar = view.GetVisualDescendants().OfType<SelectableTextBlock>().FirstOrDefault(t => t.Text?.Contains("no_such_column") == true && t.IsEffectivelyVisible);
    Check(tab.HasError && errorBar is not null, $"载入失败时表格上方显示红色错误条（{tab.ErrorMessage.Split('\n')[0]}）");
    Save(win, Path.Combine(outDir, "ui-05-error-bar.png"));
    var logFile = Path.Combine(Oarloom.App.Services.AppLog.Directory, $"{DateTime.Now:yyyy-MM-dd}.log");
    Check(File.Exists(logFile) && File.ReadAllText(logFile).Contains("no_such_column"), $"错误写入日志 {logFile}");
    tab.WhereClause = "";
    PumpUntil(tab.ApplyFilterCommand.ExecuteAsync(null)); Settle(20);
    Check(!tab.HasError, "再次成功后错误条消失");

    // 展开失败要看得见：列出库之后把库删掉，再展开
    async Task<int> ExecOn(string sql)
    {
        var profile = vm.Tree[0].Profile!;
        await using var c = await ConnectionManager.OpenDedicatedAsync(profile, null);
        await using var cmd = c.CreateCommand(); cmd.CommandText = sql; return await cmd.ExecuteNonQueryAsync();
    }
    PumpUntil(ExecOn("CREATE DATABASE IF NOT EXISTS gone_db"));
    var connNode = vm.Tree[0];
    PumpUntil(connNode.RefreshAsync()); Settle(30);
    PumpUntil(ExecOn("DROP DATABASE gone_db"));
    Expand("gone_db");
    Settle(30);
    var gone = connNode.Children.FirstOrDefault(c => c.Name == "gone_db");
    Check(gone?.Children.Any(c => c.IsError) == true && Item(gone.Children.First().Name) is not null, $"展开失败时节点下显示错误（{gone?.Children.FirstOrDefault()?.Name}）");
    Save(win, Path.Combine(outDir, "ui-06-expand-error.png"));

    Environment.ExitCode = failures == 0 ? 0 : 1;
    Console.WriteLine(failures == 0 ? "真实操作全部通过" : $"!! 真实操作 {failures} 项未通过");
}

static IEnumerable<ObjectNode> Flatten(IEnumerable<ObjectNode> nodes)
{
    foreach (var n in nodes)
    {
        yield return n;
        foreach (var c in Flatten(n.Children)) yield return c;
    }
}

// ---------------- helpers ----------------

static void Pump(int times)
{
    for (var i = 0; i < times; i++)
    {
        Dispatcher.UIThread.RunJobs();
        Thread.Sleep(60);
    }
}

// headless 下主线程没有消息循环：await 的续体会排队到 UI 线程却无人执行，直接死锁。
// 所以一律「不 await，持续泵」——主线程反复 RunJobs 直到任务完成。
static void PumpUntil(Task t, int maxMs = 30000)
{
    var sw = System.Diagnostics.Stopwatch.StartNew();
    while (!t.IsCompleted && sw.ElapsedMilliseconds < maxMs)
    {
        Dispatcher.UIThread.RunJobs();
        Thread.Sleep(15);
    }
    Dispatcher.UIThread.RunJobs();
    if (t.IsFaulted) Console.WriteLine($"   !! {t.Exception?.GetBaseException().Message}");
}

// 给布局和渲染留稳定时间
static void Settle(int rounds = 20)
{
    for (var i = 0; i < rounds; i++)
    {
        Dispatcher.UIThread.RunJobs();
        Thread.Sleep(30);
    }
}

static void SaveTop(TopLevel w, string path)
{
    Dispatcher.UIThread.RunJobs();
    var frame = w.CaptureRenderedFrame();
    if (frame is null) { Console.WriteLine($"!! 无法捕获帧: {path}"); return; }
    using var fs = File.Create(path);
    frame.Save(fs, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
}

static void Save(Avalonia.Controls.Window w, string path)
{
    Dispatcher.UIThread.RunJobs();
    var frame = w.CaptureRenderedFrame();
    if (frame is null) { Console.WriteLine($"!! 无法捕获帧: {path}"); return; }
    using var fs = File.Create(path);
    frame.Save(fs, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
    Console.WriteLine($"   {Path.GetFileName(path)}  {new FileInfo(path).Length / 1024} KB");
}

static async Task SeedAsync(string dbFile)
{
    SqliteDriver.CreateDatabaseFile(dbFile);
    var profile = new ConnectionProfile { Engine = DbEngine.Sqlite, Database = dbFile };
    var drv = DriverRegistry.Get(DbEngine.Sqlite);
    await using DbConnection c = drv.CreateConnection(profile);
    await c.OpenAsync();

    async Task Exec(string sql)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    await Exec("""
        CREATE TABLE users (
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          name VARCHAR(64) NOT NULL,
          email VARCHAR(128),
          age INTEGER DEFAULT 0,
          created_at TEXT
        );
        """);
    await Exec("CREATE TABLE orders (id INTEGER PRIMARY KEY, user_id INTEGER, amount NUMERIC(10,2), status VARCHAR(20));");
    await Exec("CREATE TABLE products (id INTEGER PRIMARY KEY, sku VARCHAR(32), title VARCHAR(200), price NUMERIC(10,2));");
    await Exec("CREATE TABLE order_items (id INTEGER PRIMARY KEY, order_id INTEGER, product_id INTEGER, qty INTEGER);");
    await Exec("CREATE TABLE dup_rows (a INTEGER, b VARCHAR(10));");
    await Exec("INSERT INTO dup_rows VALUES (1,'x'),(1,'x'),(2,'y');");
    await Exec("CREATE VIEW v_user_orders AS SELECT u.name, COUNT(o.id) AS cnt FROM users u LEFT JOIN orders o ON o.user_id=u.id GROUP BY u.name;");

    var names = new[] { "张伟", "王芳", "李娜", "刘洋", "陈静", "杨磊", "赵敏", "黄强", "周涛", "吴倩" };
    await using (var tx = await c.BeginTransactionAsync())
    {
        await using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO users(name,email,age,created_at) VALUES ($n,$e,$a,$c)";
        var pn = cmd.CreateParameter(); pn.ParameterName = "$n"; cmd.Parameters.Add(pn);
        var pe = cmd.CreateParameter(); pe.ParameterName = "$e"; cmd.Parameters.Add(pe);
        var pa = cmd.CreateParameter(); pa.ParameterName = "$a"; cmd.Parameters.Add(pa);
        var pc = cmd.CreateParameter(); pc.ParameterName = "$c"; cmd.Parameters.Add(pc);
        var rnd = new Random(7);
        for (var i = 1; i <= 20000; i++)
        {
            pn.Value = $"{names[i % names.Length]}{i}";
            pe.Value = $"user{i}@example.com";
            pa.Value = 20 + rnd.Next(40);
            pc.Value = new DateTime(2026, 1, 1).AddMinutes(i * 7).ToString("yyyy-MM-dd HH:mm:ss");
            await cmd.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();
    }
}
