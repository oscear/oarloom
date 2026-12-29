using System;
using System.Globalization;
using Avalonia.Data.Converters;
using Oarloom.Core.Abstractions;

namespace Oarloom.App.Converters;

/// <summary>DbEngine 枚举 -> 中文显示名，用于连接对话框的下拉框。</summary>
public sealed class EngineNameConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is DbEngine e ? e.DisplayName() : value?.ToString();

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
