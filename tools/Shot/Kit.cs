using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Oarloom.App.Models;
using Oarloom.Core.Abstractions;

/// <summary>无头界面测试的公共小工具：泵消息、真实鼠标键盘输入、截图、断言计数。</summary>
sealed class Kit(Window win, string outDir, string tag)
{
    public int Failures;
    public Window Win => win;

    public void Check(bool ok, string what)
    {
        Console.WriteLine($"   {(ok ? "OK " : "FAIL")} [{tag}] {what}");
        if (!ok) Failures++;
    }

    public static void Settle(int rounds = 20)
    {
        for (var i = 0; i < rounds; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(30);
        }
    }

    /// <summary>headless 下不能在主线程 await，只能反复泵消息直到任务完成。</summary>
    public static void Wait(Task t, int maxMs = 60000)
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

    public static T Wait<T>(Task<T> t, int maxMs = 60000)
    {
        Wait((Task)t, maxMs);
        return t.IsCompletedSuccessfully ? t.Result : default!;
    }

    public Point Center(Visual c) => c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), win)!.Value;

    public void Click(Visual c, KeyModifiers mods = KeyModifiers.None, MouseButton button = MouseButton.Left)
    {
        var pt = Center(c);
        var raw = ToRaw(mods);
        win.MouseMove(pt, raw);
        win.MouseDown(pt, button, raw | (button == MouseButton.Right ? RawInputModifiers.RightMouseButton : RawInputModifiers.LeftMouseButton));
        win.MouseUp(pt, button, raw);
        Settle(10);
    }

    public void DoubleClick(Visual c)
    {
        var pt = Center(c);
        win.MouseDown(pt, MouseButton.Left);
        win.MouseUp(pt, MouseButton.Left);
        win.MouseDown(pt, MouseButton.Left);
        win.MouseUp(pt, MouseButton.Left);
        Settle(10);
    }

    public void Drag(Visual from, Visual to)
    {
        var a = Center(from);
        var b = Center(to);
        win.MouseMove(a);
        win.MouseDown(a, MouseButton.Left);
        Settle(3);
        win.MouseMove(new Point((a.X + b.X) / 2, (a.Y + b.Y) / 2), RawInputModifiers.LeftMouseButton);
        Settle(3);
        win.MouseMove(b, RawInputModifiers.LeftMouseButton);
        Settle(3);
        win.MouseUp(b, MouseButton.Left);
        Settle(10);
    }

    public void Key(Key key, KeyModifiers mods = KeyModifiers.None)
    {
        win.KeyPress(key, ToRaw(mods), PhysicalKey.None, null);
        win.KeyRelease(key, ToRaw(mods), PhysicalKey.None, null);
        Settle(10);
    }

    /// <summary>逐字输入，每个字符一个文本输入事件（和真实键盘一样，补全只对单字符输入触发）。</summary>
    public void TypeChars(string text)
    {
        foreach (var c in text)
        {
            win.KeyTextInput(c.ToString());
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(15);
        }
        Settle(3);
    }

    public void Type(string text)
    {
        win.KeyTextInput(text);
        Settle(5);
    }

    public void MenuClick(ContextMenu? menu, params string[] path)
    {
        IEnumerable<object>? items = menu?.Items.OfType<object>();
        MenuItem? item = null;
        foreach (var p in path)
        {
            item = items?.OfType<MenuItem>().FirstOrDefault(m => (m.Header as string) == p);
            if (item is null) { Console.WriteLine($"   !! 菜单里没有「{p}」：{string.Join(" | ", items?.OfType<MenuItem>().Select(m => m.Header) ?? [])}"); menu?.Close(); return; }
            items = item.Items.OfType<object>();
        }
        item!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        menu?.Close();
        Settle(15);
    }

    /// <summary>截弹出层（右键菜单等）：它们是独立的顶层窗口，不在主窗口的画面里。</summary>
    public void ShotPopup(Visual inPopup, string name)
    {
        Settle(5);
        if (TopLevel.GetTopLevel(inPopup as Control) is not { } top) return;
        var frame = Avalonia.Headless.HeadlessWindowExtensions.CaptureRenderedFrame(top);
        if (frame is null) return;
        using var fs = File.Create(Path.Combine(outDir, $"{tag}-{name}.png"));
        frame.Save(fs, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
    }

    public void Shot(string name)
    {
        Dispatcher.UIThread.RunJobs();
        var frame = win.CaptureRenderedFrame();
        if (frame is null) return;
        using var fs = File.Create(Path.Combine(outDir, $"{tag}-{name}.png"));
        frame.Save(fs, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
    }

    private static RawInputModifiers ToRaw(KeyModifiers m)
    {
        var r = RawInputModifiers.None;
        if (m.HasFlag(KeyModifiers.Control)) r |= RawInputModifiers.Control;
        if (m.HasFlag(KeyModifiers.Shift)) r |= RawInputModifiers.Shift;
        if (m.HasFlag(KeyModifiers.Alt)) r |= RawInputModifiers.Alt;
        return r;
    }

    /// <summary>逐层展开对象树，找到指定种类和名字的节点（只展开容器，不碰其他表）。</summary>
    public static ObjectNode? FindNode(IEnumerable<ObjectNode> roots, DbObjectKind kind, string name, string? database = null)
    {
        foreach (var n in roots.ToList())
        {
            if (n.Kind == kind && n.Name == name && (database is null || n.Database == database)) return n;
            if (n.Kind is DbObjectKind.Table or DbObjectKind.View or DbObjectKind.Function or DbObjectKind.Procedure) continue;
            if (n.IsPlaceholder || n.IsError) continue;
            if (database is not null && n.Kind == DbObjectKind.Database && n.Name != database) continue;
            if (n.Kind is DbObjectKind.ViewFolder or DbObjectKind.FunctionFolder or DbObjectKind.ProcedureFolder or DbObjectKind.SequenceFolder && kind == DbObjectKind.Table) continue;
            Wait(n.LoadAsync());
            var hit = FindNode(n.Children, kind, name, database);
            if (hit is not null) return hit;
        }
        return null;
    }

    public DataGridRow? RowOf(DataGrid grid, object item) =>
        grid.GetVisualDescendants().OfType<DataGridRow>().FirstOrDefault(r => r.DataContext == item && r.IsVisible);

    public DataGridCell? CellOf(DataGrid grid, object item, int column) =>
        RowOf(grid, item) is { } row ? grid.Columns[column].GetCellContent(row)?.FindAncestorOfType<DataGridCell>() : null;
}
