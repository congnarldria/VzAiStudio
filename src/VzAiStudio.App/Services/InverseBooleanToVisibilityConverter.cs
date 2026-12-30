using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace VzAiStudio.App.Services;

/// <summary>true 時隱藏，false 時顯示。供圖庫詳細模式與小圖模式互斥顯示。</summary>
public sealed class InverseBooleanToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is Visibility.Collapsed;
}
