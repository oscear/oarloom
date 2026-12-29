using System.ComponentModel;

namespace Oarloom.App.ViewModels.Tabs;

/// <summary>表单视图里的一个字段：左边字段名和类型，右边值；改值等同在网格里改这一格。</summary>
public sealed class FormField : INotifyPropertyChanged
{
    private readonly TableDataTab _tab;
    private readonly GridRow _row;
    private readonly int _column;

    public FormField(TableDataTab tab, GridRow row, int column, string name, string type, bool isKey, bool readOnly)
    {
        _tab = tab;
        _row = row;
        _column = column;
        Name = name;
        Type = type;
        IsKey = isKey;
        IsReadOnly = readOnly || row.State == RowState.Deleted;
    }

    public string Name { get; }
    public string Type { get; }
    public bool IsKey { get; }
    public bool IsReadOnly { get; }
    public bool IsNull => _row.IsNull(_column);

    public string Value
    {
        get => IsNull ? "" : _row[_column];
        set
        {
            if (IsReadOnly || (!IsNull && value == _row[_column])) return;
            _tab.SetCell(_row, _column, value);
        }
    }

    public void SetNull()
    {
        if (!IsReadOnly) _tab.SetCell(_row, _column, null);
    }

    public void Refresh()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsNull)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
