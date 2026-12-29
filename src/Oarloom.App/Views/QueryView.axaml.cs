using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.CodeCompletion;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Highlighting;
using Oarloom.App.Controls;
using Oarloom.App.ViewModels.Tabs;
using Oarloom.Core.Query;

namespace Oarloom.App.Views;

/// <summary>
/// 查询编辑器视图。AvaloniaEdit 的文本不是可绑定属性，这里手工和 QueryTab.Sql 双向同步。
/// 注意 TabControl 会复用同一个视图承载不同的查询页，切页时 DataContext 变，要把文本换过来。
///
/// 快捷键：Ctrl+R 运行、Ctrl+Shift+R 运行当前语句、Ctrl+/ 注释、Ctrl+S 保存、Ctrl+O 打开、
/// Ctrl+F / Ctrl+H 查找替换（AvaloniaEdit 自带搜索面板）、Ctrl+Space 补全、Ctrl+Shift+F 美化 SQL。
/// </summary>
public partial class QueryView : UserControl
{
    private readonly TextEditor _editor;
    private QueryTab? _tab;
    private bool _syncing;
    private CompletionWindow? _completion;
    private int _completionRequest;

    public QueryView()
    {
        AvaloniaXamlLoader.Load(this);
        _editor = this.FindControl<TextEditor>("Editor")!;
        _editor.SyntaxHighlighting = HighlightingManager.Instance.GetDefinition("TSQL");
        _editor.Options.ConvertTabsToSpaces = true;
        _editor.Options.IndentationSize = 4;
        _editor.TextArea.Options.CompletionAcceptAction = CompletionAcceptAction.DoubleTapped;
        // 选中色用浅蓝（Fluent 默认的强调色太刺眼），选中的文字保持原来的语法高亮颜色
        _editor.TextArea.SelectionBrush = new SolidColorBrush(Color.Parse("#CCE0FA"));
        _editor.TextArea.SelectionForeground = null;
        _editor.TextArea.SelectionBorder = null;
        _editor.TextArea.SelectionCornerRadius = 0;

        _editor.TextChanged += (_, _) =>
        {
            if (_syncing || _tab is null) return;
            _tab.Sql = _editor.Text;
        };
        _editor.TextArea.SelectionChanged += (_, _) =>
        {
            if (_tab is not null) _tab.SelectedSql = _editor.SelectedText;
        };
        _editor.AddHandler(KeyDownEvent, OnEditorKeyDown, RoutingStrategies.Tunnel);
        _editor.TextArea.TextEntering += OnTextEntering;
        _editor.TextArea.TextEntered += OnTextEntered;

        this.FindControl<Button>("RunCurrentButton")!.Click += (_, _) => RunCurrent();
        this.FindControl<Button>("SaveButton")!.Click += (_, _) => _ = _tab?.SaveAsync();
        this.FindControl<Button>("OpenButton")!.Click += (_, _) => _ = _tab?.OpenAsync();
        this.FindControl<Button>("BeautifyButton")!.Click += (_, _) => Beautify();

        // 结果网格：右键菜单、Ctrl+C
        AddHandler(ContextRequestedEvent, OnResultContextRequested, RoutingStrategies.Bubble);
        AddHandler(KeyDownEvent, OnResultKeyDown, RoutingStrategies.Tunnel);

        DataContextChanged += (_, _) =>
        {
            if (_tab is not null) _tab.PropertyChanged -= OnTabPropertyChanged;
            _tab = DataContext as QueryTab;
            if (_tab is not null) _tab.PropertyChanged += OnTabPropertyChanged;
            _completion?.Close();
            PushTextToEditor();
        };
    }

    /// <summary>供无头测试使用。</summary>
    public TextEditor SqlEditor => _editor;
    public CompletionWindow? CompletionPopup => _completion;
    public ContextMenu? LastContextMenu { get; private set; }
    public string? LastClipboardText { get; private set; }

    /// <summary>SQL 被代码改写（不是用户在编辑器里敲的）时，把新文本推回编辑器。</summary>
    private void OnTabPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(QueryTab.Sql) && _tab is not null && _tab.Sql != _editor.Text)
            PushTextToEditor();
    }

    private void PushTextToEditor()
    {
        _syncing = true;
        _editor.Text = _tab?.Sql ?? "";
        _syncing = false;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _editor.Focus();
    }

    // ================= 编辑器命令 =================

    private void OnEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (_tab is null) return;
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        switch (e.Key)
        {
            case Key.R when ctrl && shift:
                RunCurrent();
                break;
            case Key.R when ctrl:
            case Key.F5:
                if (_tab.RunCommand.CanExecute(null)) _tab.RunCommand.Execute(null);
                break;
            case Key.Oem2 or Key.Divide when ctrl:          // Ctrl+/
                ToggleComment();
                break;
            case Key.S when ctrl:
                _ = _tab.SaveAsync(saveAs: shift);
                break;
            case Key.O when ctrl:
                _ = _tab.OpenAsync();
                break;
            case Key.F when ctrl && shift:
                Beautify();
                break;
            case Key.H when ctrl:
                _editor.SearchPanel.Open();
                _editor.SearchPanel.IsReplaceMode = true;
                if (_editor.SelectionLength > 0 && !_editor.SelectedText.Contains('\n')) _editor.SearchPanel.SearchPattern = _editor.SelectedText;
                break;
            case Key.Space when ctrl:
                _ = ShowCompletionAsync(manual: true);
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    public void RunCurrent()
    {
        if (_tab is null) return;
        _ = _tab.RunStatementAtAsync(_editor.CaretOffset);
    }

    /// <summary>对选中的行（没选中时是光标所在行）切换行注释，一次撤销即可还原。</summary>
    public void ToggleComment()
    {
        var doc = _editor.Document;
        var startLine = doc.GetLineByOffset(_editor.SelectionLength > 0 ? _editor.SelectionStart : _editor.CaretOffset);
        var endOffset = _editor.SelectionLength > 0 ? _editor.SelectionStart + _editor.SelectionLength : _editor.CaretOffset;
        var endLine = doc.GetLineByOffset(endOffset);
        // 选区恰好停在下一行行首时，那一行不算选中
        if (_editor.SelectionLength > 0 && endLine.LineNumber > startLine.LineNumber && endOffset == endLine.Offset)
            endLine = endLine.PreviousLine;
        var start = startLine.Offset;
        var end = endLine.EndOffset;
        var text = doc.GetText(start, end - start);
        var toggled = SqlCommenter.ToggleLineComments(text);
        if (toggled == text) return;
        var hadSelection = _editor.SelectionLength > 0;
        var caret = _editor.CaretOffset;
        doc.Replace(start, end - start, toggled);
        // 注释完不要把整段刷成选中态：原来没选中就只留光标，原来选中的按行恢复
        if (hadSelection) _editor.Select(start, toggled.Length);
        else _editor.CaretOffset = Math.Clamp(caret + (toggled.Length - text.Length), start, start + toggled.Length);
    }

    /// <summary>美化 SQL：选中了就只美化选中部分，否则全文。</summary>
    public void Beautify()
    {
        if (_tab is null) return;
        try
        {
            if (_editor.SelectionLength > 0)
            {
                var (start, length) = (_editor.SelectionStart, _editor.SelectionLength);
                var formatted = _tab.Beautify(_editor.SelectedText);
                _editor.Document.Replace(start, length, formatted);
                _editor.Select(start, formatted.Length);
            }
            else
            {
                var formatted = _tab.Beautify(_editor.Text);
                if (formatted != _editor.Text) _editor.Document.Replace(0, _editor.Document.TextLength, formatted);
            }
        }
        catch (Exception ex)
        {
            _tab.StatusText = $"美化失败：{ex.Message}";
            Services.AppLog.Error("美化 SQL", ex);
        }
    }

    // ================= 补全 =================

    private void OnTextEntering(object? sender, TextInputEventArgs e)
    {
        // 补全窗口开着时输入了非标识符字符（空格、逗号、括号…）：只关窗口，不自动插入候选
        if (_completion is null || string.IsNullOrEmpty(e.Text)) return;
        if (!SqlCompletionAnalyzer.IsIdentChar(e.Text[0])) _completion.Close();
    }

    private void OnTextEntered(object? sender, TextInputEventArgs e)
    {
        // 只有单个 ASCII 字母、下划线或点触发自动补全；中文输入法一次上屏多个字时不弹，需要时按 Ctrl+Space
        if (e.Text is not { Length: 1 } t) return;
        var c = t[0];
        if (_completion is not null) return;
        if (c == '.' || c == '_' || c < 128 && char.IsLetter(c))
            _ = ShowCompletionAsync(manual: false);
    }

    public async Task ShowCompletionAsync(bool manual)
    {
        if (_tab is null) return;
        var request = ++_completionRequest;
        var caret = _editor.CaretOffset;
        var text = _editor.Text;
        CompletionResult? result;
        try
        {
            result = await _tab.GetCompletionsAsync(text, caret, manual);
        }
        catch (Exception ex)
        {
            Services.AppLog.Error("SQL 补全", ex);
            return;
        }
        // 元数据是异步取的：取回来时用户已经继续输入或移动了光标，就作废这次结果
        if (result is null || request != _completionRequest || _editor.CaretOffset != caret || _editor.Text.Length != text.Length) return;

        _completion?.Close();
        var window = new CompletionWindow(_editor.TextArea)
        {
            CloseWhenCaretAtBeginning = manual,
            StartOffset = result.Start,
            MinWidth = 320
        };
        foreach (var item in result.Items) window.CompletionList.CompletionData.Add(new SqlCompletionData(item));
        window.Closed += (_, _) => { if (_completion == window) _completion = null; };
        _completion = window;
        window.Show();
        if (result.Prefix.Length > 0) window.CompletionList.SelectItem(result.Prefix);
        else window.CompletionList.SelectedItem = window.CompletionList.CompletionData.FirstOrDefault();
    }

    private sealed class SqlCompletionData(CompletionItem item) : ICompletionData
    {
        private static readonly IBrush DetailBrush = new SolidColorBrush(Color.Parse("#8A8F96"));
        private static readonly IBrush KeywordBrush = new SolidColorBrush(Color.Parse("#0000C8"));

        public IImage? Image => null;
        public string Text => item.Display;
        public double Priority => 5 - (int)item.Kind;
        public object Description => item.Detail;

        public object Content => new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children =
            {
                new TextBlock
                {
                    Text = item.Kind switch
                    {
                        CompletionItemKind.Column => "▪",
                        CompletionItemKind.Table => "▦",
                        CompletionItemKind.View => "◉",
                        CompletionItemKind.Schema => "◆",
                        CompletionItemKind.Alias => "≡",
                        _ => "  "
                    },
                    Foreground = DetailBrush, Width = 12
                },
                new TextBlock { Text = item.Display, Foreground = item.Kind == CompletionItemKind.Keyword ? KeywordBrush : Brushes.Black },
                new TextBlock { Text = item.Detail, Foreground = DetailBrush, FontSize = 11, VerticalAlignment = VerticalAlignment.Center }
            }
        };

        public void Complete(TextArea textArea, ISegment completionSegment, EventArgs insertionRequestEventArgs) =>
            textArea.Document.Replace(completionSegment, item.Text);
    }

    // ================= 结果网格 =================

    private DataGrid? ResultGridOf(object? source) =>
        (source as Visual)?.FindAncestorOfType<DataGrid>(includeSelf: true) is { DataContext: ResultPane } grid ? grid : null;

    private async Task SetClipboardAsync(string text)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb) await cb.SetTextAsync(text);
        LastClipboardText = text;
    }

    private (List<GridRow> Rows, List<int> Cols) ScopeOf(DataGrid grid, ResultPane pane)
    {
        var selector = GridColumns.GetSelector(grid);
        if (selector is { IsMulti: true }) return (selector.RangeRows.ToList(), selector.Columns.ToList());
        var rows = grid.SelectedItems.OfType<GridRow>().OrderBy(r => pane.Rows.IndexOf(r)).ToList();
        return (rows, Enumerable.Range(0, pane.Columns.Count).Where(i => grid.Columns[i].IsVisible).ToList());
    }

    public async Task CopyResultAsync(DataGrid grid)
    {
        if (grid.DataContext is not ResultPane pane) return;
        var selector = GridColumns.GetSelector(grid);
        if (selector is { IsMulti: true })
        {
            await SetClipboardAsync(GridCopy.TabSeparated(pane.Columns, selector.RangeRows, selector.Columns, false, true));
            return;
        }
        var col = grid.CurrentColumn is { } c ? grid.Columns.IndexOf(c) : -1;
        if (grid.SelectedItem is GridRow row && col >= 0) await SetClipboardAsync(row.IsNull(col) ? "" : row[col]);
    }

    public async Task CopyResultAsAsync(DataGrid grid, string kind)
    {
        if (grid.DataContext is not ResultPane pane || _tab is null) return;
        var (rows, cols) = ScopeOf(grid, pane);
        if (rows.Count == 0 || cols.Count == 0) return;
        var target = GridCopy.GuessTable(pane.Sql);
        var (schema, table) = target is { } t ? (t.Schema, t.Table) : (null, "表名");
        var text = kind switch
        {
            "insert" => GridCopy.Insert(_tab.Driver, schema, table, pane.Columns, rows, cols),
            "update" => GridCopy.Update(_tab.Driver, schema, table, pane.Columns, null, rows, cols),
            "names" => GridCopy.TabSeparated(pane.Columns, rows, cols, true, false),
            "namesdata" => GridCopy.TabSeparated(pane.Columns, rows, cols, true, true),
            _ => GridCopy.TabSeparated(pane.Columns, rows, cols, false, true)
        };
        await SetClipboardAsync(text);
        _tab.StatusText = target is null && kind is "insert" or "update" ? "已复制（查询涉及多张表，语句里的表名请自行替换）" : "已复制";
    }

    private void OnResultContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (ResultGridOf(e.Source) is not { } grid) return;
        e.Handled = true;
        var hasRow = grid.SelectedItem is GridRow;

        MenuItem Item(string header, Action action, bool enabled = true, string? gesture = null)
        {
            var mi = new MenuItem { Header = header, IsEnabled = enabled, InputGesture = gesture is null ? null : KeyGesture.Parse(gesture) };
            mi.Click += (_, _) => action();
            return mi;
        }

        LastContextMenu = new ContextMenu
        {
            ItemsSource = new List<Control>
            {
                Item("复制", () => _ = CopyResultAsync(grid), hasRow, "Ctrl+C"),
                new MenuItem
                {
                    Header = "复制为",
                    IsEnabled = hasRow,
                    ItemsSource = new List<Control>
                    {
                        Item("INSERT 语句", () => _ = CopyResultAsAsync(grid, "insert")),
                        Item("UPDATE 语句", () => _ = CopyResultAsAsync(grid, "update")),
                        new Separator(),
                        Item("制表符分隔值（仅数据）", () => _ = CopyResultAsAsync(grid, "data")),
                        Item("制表符分隔值（仅字段名）", () => _ = CopyResultAsAsync(grid, "names")),
                        Item("制表符分隔值（字段名和数据）", () => _ = CopyResultAsAsync(grid, "namesdata"))
                    }
                },
                Item("全选", () => GridColumns.GetSelector(grid)?.SelectAll(), true, "Ctrl+A")
            }
        };
        LastContextMenu.Open(grid);
    }

    private void OnResultKeyDown(object? sender, KeyEventArgs e)
    {
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control) || ResultGridOf(e.Source) is not { } grid) return;
        if (e.Key == Key.C) { _ = CopyResultAsync(grid); e.Handled = true; }
        else if (e.Key == Key.A) { GridColumns.GetSelector(grid)?.SelectAll(); e.Handled = true; }
    }
}
