using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Markup.Xaml;
using AvaloniaEdit;
using AvaloniaEdit.Highlighting;
using Oarloom.App.ViewModels.Tabs;

namespace Oarloom.App.Views;

/// <summary>历史日志视图：只读 SQL 编辑器，文本跟随 HistoryTab.Text，追加时滚到末尾。</summary>
public partial class HistoryView : UserControl
{
    private readonly TextEditor _editor;
    private HistoryTab? _tab;

    public HistoryView()
    {
        AvaloniaXamlLoader.Load(this);
        _editor = this.FindControl<TextEditor>("LogEditor")!;
        _editor.SyntaxHighlighting = HighlightingManager.Instance.GetDefinition("TSQL");
        this.FindControl<Button>("CopyButton")!.Click += async (_, _) =>
        {
            var text = _editor.SelectionLength > 0 ? _editor.SelectedText : _editor.Text;
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb) await cb.SetTextAsync(text);
        };
        _editor.WordWrap = false;
        DataContextChanged += (_, _) =>
        {
            if (_tab is not null) _tab.PropertyChanged -= OnTabChanged;
            _tab = DataContext as HistoryTab;
            if (_tab is not null) _tab.PropertyChanged += OnTabChanged;
            Show();
        };
    }

    public string EditorText => _editor.Text;

    private void OnTabChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(HistoryTab.Text)) Show();
        else if (e.PropertyName == nameof(HistoryTab.WordWrap) && _tab is not null) _editor.WordWrap = _tab.WordWrap;
    }

    private void Show()
    {
        var text = _tab?.Text ?? "";
        // 只是在末尾追加时增量写入，避免大日志每条都整体重排
        if (text.StartsWith(_editor.Text) && _editor.Text.Length > 0)
            _editor.Document.Insert(_editor.Document.TextLength, text[_editor.Text.Length..]);
        else
            _editor.Text = text;
        _editor.ScrollToEnd();
    }
}
