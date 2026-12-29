using System;
using System.Globalization;
using Avalonia;
using Avalonia.Data.Converters;

namespace Oarloom.App.Converters;

/// <summary>
/// 把资源名字符串解析成真正的资源对象。
/// 树节点的图标/配色随节点类型变化，XAML 的 DynamicResource 不接受绑定表达式，
/// 所以让节点暴露资源名，由这个转换器去查资源字典。
/// </summary>
public sealed class ResourceKeyConverter : IValueConverter
{
    public static readonly ResourceKeyConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string key || Application.Current is null) return null;
        return Application.Current.Resources.TryGetResource(key, Application.Current.ActualThemeVariant, out var res) ? res : null;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
