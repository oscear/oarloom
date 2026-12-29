using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using Oarloom.Core.Query;

namespace Oarloom.App.ViewModels.Tabs;

/// <summary>筛选面板上的一行：[✓] [并且/或者] [字段] [运算符] [值] [值2]。</summary>
public partial class FilterRow : ObservableObject
{
    public static IReadOnlyList<FilterOperator> Operators { get; } = Enum.GetValues<FilterOperator>();
    public static IReadOnlyList<string> Connectors { get; } = new[] { "并且", "或者" };

    public required IReadOnlyList<string> ColumnNames { get; init; }

    [ObservableProperty] private bool _enabled = true;
    [ObservableProperty] private bool _isFirst;
    [ObservableProperty] private string _connector = "并且";
    [ObservableProperty] private string _column = "";
    [ObservableProperty] private string _value = "";
    [ObservableProperty] private string _value2 = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowValue), nameof(ShowValue2), nameof(ValueHint))]
    private FilterOperator _operator = FilterOperator.Equal;

    public bool ShowValue => Operator.ValueCount() >= 1;
    public bool ShowValue2 => Operator.ValueCount() == 2;
    public string ValueHint => Operator is FilterOperator.InList or FilterOperator.NotInList ? "多个值用逗号分隔" : "值";

    public FilterCondition ToCondition() => new(Enabled, Connector == "或者", Column, Operator, Value, Value2);
}

/// <summary>排序面板上的一行：[字段] [升序/降序]。</summary>
public partial class SortRow : ObservableObject
{
    public static IReadOnlyList<string> Directions { get; } = new[] { "升序", "降序" };

    public required IReadOnlyList<string> ColumnNames { get; init; }

    [ObservableProperty] private string _column = "";
    [ObservableProperty] private string _direction = "升序";

    public SortItem ToSortItem() => new(Column, Direction == "降序");
}

/// <summary>运算符枚举在下拉框里显示中文名。</summary>
public sealed class FilterOperatorNameConverter : Avalonia.Data.Converters.IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
        => value is FilterOperator op ? op.DisplayName() : value;

    public object? ConvertBack(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
        => throw new NotSupportedException();
}
