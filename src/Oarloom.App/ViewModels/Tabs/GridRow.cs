using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;

namespace Oarloom.App.ViewModels.Tabs;

/// <summary>表数据页里一行的编辑状态，对应行首的标记。</summary>
public enum RowState { Unchanged, Modified, New, Deleted }

/// <summary>
/// 数据网格的一行。内部就是原始 object?[]，不做任何复制或装箱成字典，
/// 保持「一行一个数组」的最小内存形态；格式化在取值时即时做，不预先生成字符串。
/// 只有被改过的单元格才额外记一份新值。
/// </summary>
public sealed class GridRow : INotifyPropertyChanged
{
    public const string NullText = "(Null)";

    /// <summary>Avalonia 12 的索引器绑定按属性名 "Item" 监听变更（不是 WPF 的 "Item[]"），实测确认。</summary>
    private const string IndexerChanged = "Item";

    private Dictionary<int, string?>? _edits;
    private RowState _state;

    public GridRow(object?[] cells, RowState state = RowState.Unchanged)
    {
        Cells = cells;
        _state = state;
    }

    public object?[] Cells { get; }

    public event PropertyChangedEventHandler? PropertyChanged;

    public RowState State
    {
        get => _state;
        private set
        {
            if (_state == value) return;
            _state = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(State)));
        }
    }

    /// <summary>按列序号记录的新值；值为 null 表示设为 NULL。</summary>
    public IReadOnlyDictionary<int, string?> Edits => _edits ?? (IReadOnlyDictionary<int, string?>)EmptyEdits;
    private static readonly Dictionary<int, string?> EmptyEdits = new();

    public bool IsEdited(int index) => _edits?.ContainsKey(index) == true;

    /// <summary>XAML 里用 Binding "[0]" 绑到这个索引器；网格里编辑单元格时走 setter。</summary>
    public string this[int index]
    {
        get
        {
            if (_edits is not null && _edits.TryGetValue(index, out var edited)) return edited ?? NullText;
            if (_state == RowState.New) return "";      // 新行未填的格留空，提交时不写这一列，由数据库取默认值
            return index >= 0 && index < Cells.Length ? Format(Cells[index]) : "";
        }
        set
        {
            if (value == this[index]) return;          // 进出编辑但没改内容，不算修改
            SetValue(index, value);
        }
    }

    /// <summary>设置单元格新值；null 表示 NULL（右键「设置为 NULL」）。</summary>
    public void SetValue(int index, string? value)
    {
        if (_state == RowState.Deleted) return;
        _edits ??= new Dictionary<int, string?>();
        _edits[index] = value;
        if (_state == RowState.Unchanged) State = RowState.Modified;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(IndexerChanged));
    }

    public void MarkDeleted()
    {
        if (_state == RowState.New) return;            // 新行直接从网格移除，不走这里
        _edits = null;
        State = RowState.Deleted;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(IndexerChanged));
    }

    public bool IsNull(int index) => IsEdited(index) ? _edits![index] is null : index >= 0 && index < Cells.Length && Cells[index] is null;

    /// <summary>按常见显示习惯格式化：NULL 显示 (Null)，时间不带多余毫秒，字节显示十六进制。</summary>
    private static string Format(object? v) => v switch
    {
        null            => NullText,
        DateTime dt     => dt.TimeOfDay == TimeSpan.Zero
                             ? dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                             : dt.ToString(dt.Ticks % TimeSpan.TicksPerSecond == 0 ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd HH:mm:ss.FFFFFF", CultureInfo.InvariantCulture),
        byte[] bytes    => $"0x{Convert.ToHexString(bytes[..Math.Min(bytes.Length, 16)])}" +
                           (bytes.Length > 16 ? "…" : ""),
        bool b          => b ? "1" : "0",
        decimal d       => d.ToString(CultureInfo.InvariantCulture),
        double db       => db.ToString(CultureInfo.InvariantCulture),
        float f         => f.ToString(CultureInfo.InvariantCulture),
        _               => v.ToString() ?? ""
    };
}
