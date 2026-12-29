using Avalonia.Controls;
using Avalonia.VisualTree;
using Oarloom.App.Models;
using Oarloom.App.ViewModels;
using Oarloom.App.ViewModels.Tabs;
using Oarloom.Core.Abstractions;

/// <summary>内存与大表压力检查：模拟用户环境（几十个库、几百张表、60+ 列的宽表），量每一步的内存。</summary>
static class StressChecks
{
    public static int Run(MainViewModel vm, Window win, string outDir, string tag)
    {
        var k = new Kit(win, outDir, tag + "-stress");
        long Managed() { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); return GC.GetTotalMemory(true) / 1024 / 1024; }
        long Working() => Environment.WorkingSet / 1024 / 1024;
        void Report(string step) => Console.WriteLine($"   [内存] {step,-28} 托管堆 {Managed(),5} MB   进程 {Working(),5} MB");

        Report("启动");
        var conn = vm.Tree[0];
        Kit.Wait(conn.LoadAsync());
        Kit.Settle(10);
        Report($"展开连接（{conn.Children.Count} 个库）");

        var db = conn.Children.FirstOrDefault(c => c.Name == "bigdb");
        if (db is null) { Console.WriteLine("   !! 没有 bigdb 库，先跑 bigdata.sh"); return 1; }
        Kit.Wait(db.LoadAsync());
        Kit.Settle(10);
        k.Check(db.Children.Count >= 2 && db.Children.Any(c => c.Name == "表"), $"展开库后有分组（{string.Join(",", db.Children.Select(c => c.Name))}）");

        var folder = db.Children.First(c => c.Kind == DbObjectKind.TableFolder);
        Kit.Wait(folder.LoadAsync());
        Kit.Settle(10);
        Report($"展开「表」（{folder.Children.Count} 张表）");

        // 树过滤：搜索库名后展开，子节点必须还在
        vm.NavFilter = "bigdb";
        Kit.Settle(10);
        var visibleChildren = db.Children.Count(c => c.IsVisible);
        k.Check(db.IsVisible && visibleChildren == db.Children.Count && folder.Children.All(c => c.IsVisible),
            $"搜索库名后展开，分组和表仍然可见（分组 {visibleChildren}/{db.Children.Count}，表 {folder.Children.Count(c => c.IsVisible)}/{folder.Children.Count}）");
        vm.NavFilter = "wide";
        Kit.Settle(10);
        k.Check(db.IsVisible && folder.IsVisible && folder.Children.Count(c => c.IsVisible) == 1, "搜索表名时只显示命中的表，父节点保留");
        vm.NavFilter = "";
        Kit.Settle(5);

        // 重复加载：同时触发两次不会把子节点加两遍
        var before = conn.Children.Count;
        var t1 = conn.RefreshAsync();
        var t2 = conn.LoadAsync();
        Kit.Wait(t1); Kit.Wait(t2);
        Kit.Settle(10);
        k.Check(conn.Children.Count == before, $"并发触发两次加载不会重复（{before} → {conn.Children.Count}）");

        // 对象页：85 张表的列表
        Kit.Wait(vm.ActivateNodeAsync(folder));
        Kit.Settle(20);
        Report("对象页列出全部表");

        // 宽表数据页
        var wide = folder.Children.First(c => c.Name == "wide_orders");
        Kit.Wait(vm.OpenTableAsync(wide));
        Kit.Settle(30);
        var tab = (TableDataTab)vm.SelectedTab!;
        k.Check(tab.Rows.Count == 1000 && tab.Columns.Count == 62, $"打开 62 列宽表首页（{tab.Rows.Count} 行 {tab.Columns.Count} 列）");
        Report("宽表第 1 页（1000 行 × 62 列）");

        for (var i = 0; i < 5; i++) { Kit.Wait(tab.NextPageAsync()); Kit.Settle(5); }
        Report("翻到第 6 页");

        Kit.Wait(tab.LastPageAsync());
        Kit.Settle(10);
        Report("跳到末页");

        // 每页 5000 条
        tab.PageSizeInput = 5000;
        Kit.Wait(tab.ApplyPageSettingsAsync());
        Kit.Settle(20);
        Report($"每页 5000 条（{tab.Rows.Count} 行）");

        // 查询页查 5000 行
        Kit.Wait(vm.NewQueryAsync(db));
        Kit.Settle(10);
        var q = (QueryTab)vm.SelectedTab!;
        q.Sql = "SELECT * FROM wide_orders LIMIT 5000";
        Kit.Wait(q.RunAsync());
        Kit.Settle(20);
        Report("查询 5000 行 × 62 列");

        Kit.Wait(vm.CloseTabAsync(q));
        Kit.Wait(vm.CloseTabAsync(tab));
        Kit.Settle(20);
        var after = Managed();
        Console.WriteLine($"   [内存] 关掉数据页和查询页后        托管堆 {after,5} MB   进程 {Working(),5} MB");

        // 反复开关同一张宽表：托管堆不应该一次比一次高，关掉的页签必须能被回收
        var refs = new List<WeakReference>();
        long firstRound = 0;
        for (var round = 1; round <= 3; round++)
        {
            Kit.Wait(vm.OpenTableAsync(wide));
            Kit.Settle(20);
            var t = (TableDataTab)vm.SelectedTab!;
            refs.Add(new WeakReference(t));
            Kit.Wait(vm.CloseTabAsync(t));
            Kit.Settle(20);
            var m = Managed();
            if (round == 1) firstRound = m;
            Console.WriteLine($"   [内存] 第 {round} 次开关宽表后             托管堆 {m,5} MB   进程 {Working(),5} MB");
        }
        var live = refs.Count(r => r.IsAlive);
        var last = Managed();
        // 最后关掉的那个页签还会被复用的视图引用一小会儿（切到别的页签就放掉），只要不是每次都留就没问题
        k.Check(live <= 1, $"关掉的数据页被回收（还活着 {live}/{refs.Count} 个）");
        k.Check(last <= firstRound + 20, $"反复开关不涨内存（第 1 次 {firstRound} MB → 第 3 次 {last} MB）");
        return k.Failures;
    }
}
