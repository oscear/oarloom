using System;
using System.Globalization;
using Avalonia.Data.Converters;

namespace Oarloom.App.Converters;

/// <summary>字符串非空判断，用于「有副文本才显示」这类场景。</summary>
public sealed class NotEmptyConverter : IValueConverter
{
    public static readonly NotEmptyConverter Instance = new();
    public object Convert(object? v, Type t, object? p, CultureInfo c) => !string.IsNullOrEmpty(v as string);
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
}

/// <summary>布尔值转成固定文本。</summary>
public static class BoolToText
{
    /// <summary>值为 NULL 的输入框里灰字提示 (Null)。</summary>
    public static readonly IValueConverter NullHint = new FuncValueConverter<bool, string>(isNull => isNull ? "(Null)" : "");
}
