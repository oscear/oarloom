using Avalonia.Controls;
using Oarloom.App.Models;
using Oarloom.App.Services;
using Oarloom.App.ViewModels;
using Oarloom.App.ViewModels.Tabs;
using Oarloom.Core.Abstractions;
using Garnet;
using StackExchange.Redis;

/// <summary>
/// Redis 功能检查：本地起一台 Garnet（微软的 Redis 兼容服务端，走的是真 RESP 协议），
/// 灌进五种类型的键，再用界面上的那套流程（展开连接 → 双击库 → 键列表 → 值编辑 → 命令行）逐项核对。
/// 这样测的是真实协议交互，不是打桩。
/// </summary>
static class RedisChecks
{
    public static int Run(MainViewModel vm, Window win, string outDir, int port)
    {
        var kit = new Kit(win, outDir, "redis");
        var conn = vm.Tree.FirstOrDefault(n => n.Profile?.Engine == DbEngine.Redis);
        if (conn is null) { Console.WriteLine("!! 树上没有 Redis 连接"); return 1; }

        // ---- 场景 1：展开连接列出 db ----
        kit.Check(!conn.IsConnected, "未打开的 Redis 连接显示为未连接");
        conn.IsExpanded = true;
        Kit.Settle(40);
        kit.Check(conn.IsConnected, "展开后连接变为已打开");
        var db0 = conn.Children.FirstOrDefault();
        kit.Check(conn.Children.Count >= 1 && db0?.Name.StartsWith("db0") == true,
            $"列出库节点（{conn.Children.Count} 个，首个 {db0?.Name}）");
        kit.Check(db0?.Name.Contains('(') == true, $"库节点带键数（{db0?.Name}）");
        if (db0 is null) return kit.Failures + 1;

        // ---- 场景 1.5：单击库节点，信息窗格与工具栏切到键值库那一套 ----
        vm.SelectedNode = conn.Children[0];
        Kit.Settle(20);
        kit.Check(vm.IsRedisContext && !vm.IsSqlContext, "选中 Redis 节点后工具栏切到键值库模式");
        kit.Check(vm.Info.Title == conn.Children[0].Name && vm.Info.Items.Any(i => i.Label == "键数"),
            "信息窗格显示库的键数");

        // ---- 场景 2：双击库打开键列表 ----
        Kit.Wait(vm.ActivateNodeAsync(db0));
        Kit.Settle(40);
        var tab = vm.SelectedTab as RedisKeysTab;
        kit.Check(tab is not null, "双击库打开键浏览页");
        if (tab is null) return kit.Failures + 1;
        kit.Check(tab.Keys.Count == 7, $"列出全部 7 个键（实际 {tab.Keys.Count}）");
        kit.Check(tab.ErrorMessage.Length == 0, "键列表没有报错");
        var types = tab.Keys.ToDictionary(k => k.Key, k => k.Type);
        kit.Check(types.GetValueOrDefault("user:1") == "string" && types.GetValueOrDefault("user:profile") == "hash" &&
                  types.GetValueOrDefault("queue:jobs") == "list" && types.GetValueOrDefault("tags") == "set" &&
                  types.GetValueOrDefault("rank") == "zset",
            "五种类型都识别正确：" + string.Join(" ", types.Select(t => $"{t.Key}={t.Value}")));
        var ttlRow = tab.Keys.First(k => k.Key == "session:abc");
        kit.Check(ttlRow.TtlText != "永不过期", $"带过期时间的键显示剩余时间（{ttlRow.TtlText}）");
        kit.Check(tab.Keys.First(k => k.Key == "queue:jobs").Length == 3, "列表键显示长度 3");
        var jobs = tab.Keys.First(k => k.Key == "queue:jobs");
        kit.Check(jobs.Preview == "[job-a, job-b, job-c]", $"值预览按键列表的样子排（{jobs.Preview}）");
        kit.Check(tab.Keys.First(k => k.Key == "user:1").Preview == "alice", "字符串键的预览就是值本身");
        kit.Check(jobs.BytesText.EndsWith("B"), $"大小列显示占用字节（{jobs.BytesText}）");
        kit.Shot("01-keys");

        // ---- 场景 3：按模式过滤 ----
        tab.Pattern = "user:*";
        Kit.Wait(tab.ApplyPatternCommand.ExecuteAsync(null));
        Kit.Settle(20);
        kit.Check(tab.Keys.Count == 2 && tab.Keys.All(k => k.Key.StartsWith("user:")),
            $"模式 user:* 只剩 2 个键（实际 {tab.Keys.Count}）");
        tab.Pattern = "";
        Kit.Wait(tab.ApplyPatternCommand.ExecuteAsync(null));
        Kit.Settle(20);
        kit.Check(tab.Keys.Count == 7, "清空模式恢复全部键");

        // ---- 场景 4：读五种类型的值 ----
        tab.SelectedKey = tab.Keys.First(k => k.Key == "user:1");
        Kit.Settle(25);
        kit.Check(tab.IsStringValue && tab.StringValue == "alice", $"字符串值读到 alice（实际 {tab.StringValue}）");

        tab.SelectedKey = tab.Keys.First(k => k.Key == "user:profile");
        Kit.Settle(25);
        kit.Check(tab.IsCollectionValue && tab.IsHash && tab.Values.Count == 3 &&
                  tab.Values.Any(v => v.Field == "city" && v.Value == "上海"),
            $"哈希读到 3 个字段且中文正常（{tab.Values.Count} 行）");

        tab.SelectedKey = tab.Keys.First(k => k.Key == "queue:jobs");
        Kit.Settle(25);
        kit.Check(tab.Values.Count == 3 && tab.Values[0].Field == "0" && tab.Values[0].Value == "job-a",
            "列表按下标读出，0 号是 job-a");

        tab.SelectedKey = tab.Keys.First(k => k.Key == "tags");
        Kit.Settle(25);
        kit.Check(tab.Values.Count == 3 && tab.Values.Any(v => v.Value == "vip"), "集合读到 3 个成员");

        tab.SelectedKey = tab.Keys.First(k => k.Key == "rank");
        Kit.Settle(25);
        kit.Check(tab.IsSorted && tab.Values.Count == 3 && tab.Values.Any(v => v.Value == "tom" && v.Score == "10"),
            "有序集读到成员和分值");
        kit.Shot("02-zset");

        // 说明：Garnet 2.1 还没实现 stream（XADD 返回 unknown command），
        // 所以流类型这里测不了，只能等接真 Redis 时再验。

        // ---- 场景 5：改值写回 ----
        using var probe = ConnectionMultiplexer.Connect($"127.0.0.1:{port},allowAdmin=true");
        var raw = probe.GetDatabase(0);

        tab.SelectedKey = tab.Keys.First(k => k.Key == "user:1");
        Kit.Settle(20);
        tab.StringValue = "alice-改过";
        Kit.Wait(tab.SaveStringCommand.ExecuteAsync(null));
        Kit.Settle(15);
        kit.Check(raw.StringGet("user:1") == "alice-改过", "字符串改完真的写进了 Redis");

        tab.SelectedKey = tab.Keys.First(k => k.Key == "user:profile");
        Kit.Settle(25);
        var cityRow = tab.Values.First(v => v.Field == "city");
        cityRow.Value = "北京";
        Kit.Wait(tab.SaveValuesCommand.ExecuteAsync(null));
        Kit.Settle(15);
        kit.Check(raw.HashGet("user:profile", "city") == "北京", "哈希字段改完真的写进了 Redis");

        tab.SelectedKey = tab.Keys.First(k => k.Key == "queue:jobs");
        Kit.Settle(25);
        tab.Values[1].Value = "job-b2";
        Kit.Wait(tab.SaveValuesCommand.ExecuteAsync(null));
        Kit.Settle(15);
        kit.Check(raw.ListGetByIndex("queue:jobs", 1) == "job-b2", "列表按下标改完真的写进了 Redis");

        tab.SelectedKey = tab.Keys.First(k => k.Key == "rank");
        Kit.Settle(25);
        var tom = tab.Values.First(v => v.Value == "tom");
        tom.Score = "99";
        Kit.Wait(tab.SaveValuesCommand.ExecuteAsync(null));
        Kit.Settle(15);
        kit.Check(Math.Abs((raw.SortedSetScore("rank", "tom") ?? 0) - 99) < 0.001, "有序集分值改完真的写进了 Redis");

        // ---- 场景 6：新建 / 重命名 / 过期 / 删除 ----
        var prompts = new Queue<string>(new[] { "temp:key", "string" });
        tab.Prompt = (_, _, initial) => Task.FromResult<string?>(prompts.Count > 0 ? prompts.Dequeue() : initial);
        Kit.Wait(tab.NewKeyCommand.ExecuteAsync(null));
        Kit.Settle(25);
        kit.Check(raw.KeyExists("temp:key"), "新建键成功");
        kit.Check(tab.SelectedKey?.Key == "temp:key", "新建后自动选中新键");

        prompts.Enqueue("temp:renamed");
        Kit.Wait(tab.RenameKeyCommand.ExecuteAsync(null));
        Kit.Settle(25);
        kit.Check(!raw.KeyExists("temp:key") && raw.KeyExists("temp:renamed"), "重命名键成功");

        prompts.Enqueue("120");
        Kit.Wait(tab.SetTtlCommand.ExecuteAsync(null));
        Kit.Settle(20);
        var ttl = raw.KeyTimeToLive("temp:renamed");
        kit.Check(ttl is { TotalSeconds: > 100 and <= 120 }, $"设置过期时间生效（{ttl?.TotalSeconds:F0} 秒）");
        kit.Check(tab.SelectedKey?.TtlText.Contains('分') == true || tab.SelectedKey?.TtlText.Contains('秒') == true,
            $"列表里的过期时间同步刷新（{tab.SelectedKey?.TtlText}）");

        prompts.Clear();
        tab.Confirm = (_, _) => Task.FromResult(true);
        Kit.Wait(tab.DeleteKeyCommand.ExecuteAsync(null));
        Kit.Settle(20);
        kit.Check(!raw.KeyExists("temp:renamed"), "删除键成功");
        kit.Check(tab.Keys.All(k => k.Key != "temp:renamed"), "删除后列表里也没有了");

        // ---- 场景 7：命令行 ----
        vm.SelectedNode = db0;
        vm.OpenRedisConsoleCommand.Execute(db0);
        Kit.Settle(25);
        var console = vm.SelectedTab as RedisConsoleTab;
        kit.Check(console is not null, "打开 Redis 命令行页");
        if (console is not null)
        {
            console.Command = "SET cli:key hello";
            Kit.Wait(console.RunCommand.ExecuteAsync(null));
            Kit.Settle(15);
            kit.Check(console.Output.Contains("OK") && raw.StringGet("cli:key") == "hello", "命令行 SET 执行成功");

            console.Command = "GET cli:key";
            Kit.Wait(console.RunCommand.ExecuteAsync(null));
            Kit.Settle(15);
            kit.Check(console.Output.TrimEnd().EndsWith("\"hello\""), $"命令行 GET 输出带引号的值");

            console.Command = "HGETALL user:profile";
            Kit.Wait(console.RunCommand.ExecuteAsync(null));
            Kit.Settle(15);
            kit.Check(console.Output.Contains("1) ") && console.Output.Contains("北京"), "命令行多行结果按 redis-cli 编号排版");

            console.Command = "NOSUCHCOMMAND";
            Kit.Wait(console.RunCommand.ExecuteAsync(null));
            Kit.Settle(15);
            kit.Check(console.Output.Contains("(error)"), "命令行出错显示 (error)");

            console.HistoryStep(-1);
            kit.Check(console.Command == "NOSUCHCOMMAND", "上方向键翻出上一条命令");
            kit.Shot("03-console");
        }

        // ---- 场景 7.5：SQL 专属功能在 Redis 上被挡住 ----
        vm.SelectedNode = db0;
        Kit.Settle(10);
        var tabsBefore = vm.Tabs.Count;
        vm.FindInDatabaseCommand.Execute(db0);
        Kit.Wait(vm.RunSqlFileCommand.ExecuteAsync(db0));
        Kit.Wait(vm.ImportWizardCommand.ExecuteAsync(db0));
        Kit.Settle(15);
        kit.Check(vm.Tabs.Count == tabsBefore && vm.Status.Contains("键值库"),
            $"在库中查找 / 运行 SQL 文件 / 导入向导在 Redis 上被挡住（{vm.Status}）");
        Kit.Wait(vm.NewQueryCommand.ExecuteAsync(db0));
        Kit.Settle(15);
        kit.Check(vm.SelectedTab is RedisConsoleTab, "Redis 下「新建查询」打开的是命令行");

        // ---- 场景 8：历史日志记到了 Redis 命令 ----
        var history = HistoryLog.Snapshot();
        kit.Check(history.Any(h => h.Sql.Contains("SET cli:key")) && history.Any(h => h.Engine == "Redis"),
            "Redis 的执行记录进了历史日志");
        kit.Check(history.Any(h => h.IsError && h.Sql == "NOSUCHCOMMAND"), "出错的命令在历史里标成了错误");

        // ---- 场景 8.5：新建连接对话框对 Redis 的适配 ----
        var dlg = new ConnectionDialogViewModel { Engine = DbEngine.Redis, Host = "127.0.0.1", Port = port.ToString() };
        kit.Check(dlg.Port == port.ToString() && !dlg.HasInitialDatabase && dlg.IsServerBased,
            "选 Redis 后隐藏初始数据库、保留主机端口");
        Kit.Wait(dlg.TestCommand.ExecuteAsync(null));
        Kit.Settle(15);
        kit.Check(dlg.TestOk && dlg.TestResult.Contains("连接成功"), $"测试连接通过（{dlg.TestResult.ReplaceLineEndings(" ")}）");

        // ---- 场景 9：关闭连接 ----
        Kit.Wait(vm.CloseConnectionAsync(conn));
        Kit.Settle(25);
        kit.Check(!conn.IsConnected && conn.Children.Count <= 1, "关闭连接后树折叠、页签关掉");
        kit.Check(!RedisConnections.IsOpen(conn.Profile!.Id), "关闭连接后底层 Redis 连接也断开了");

        return kit.Failures;
    }

    /// <summary>起一台只在内存里跑的 Garnet，灌好测试数据。</summary>
    public static GarnetServer StartServer(int port)
    {
        var server = new GarnetServer(new[]
        {
            "--port", port.ToString(), "--bind", "127.0.0.1",
            "--memory", "64m", "--index", "8m", "--no-obj", "false"
        });
        server.Start();
        Thread.Sleep(600);

        using var mux = ConnectionMultiplexer.Connect($"127.0.0.1:{port},allowAdmin=true");
        var db = mux.GetDatabase(0);
        db.KeyDelete(new RedisKey[] { "user:1", "user:profile", "queue:jobs", "tags", "rank", "session:abc", "counter" });
        db.StringSet("user:1", "alice");
        db.HashSet("user:profile", new[]
        {
            new HashEntry("name", "alice"), new HashEntry("city", "上海"), new HashEntry("level", "3")
        });
        db.ListRightPush("queue:jobs", new RedisValue[] { "job-a", "job-b", "job-c" });
        db.SetAdd("tags", new RedisValue[] { "vip", "new", "beta" });
        db.SortedSetAdd("rank", new[]
        {
            new SortedSetEntry("tom", 10), new SortedSetEntry("jerry", 20), new SortedSetEntry("spike", 30)
        });
        db.StringSet("session:abc", "token-xyz", TimeSpan.FromMinutes(30));
        db.StringSet("counter", "42");
        return server;
    }
}
