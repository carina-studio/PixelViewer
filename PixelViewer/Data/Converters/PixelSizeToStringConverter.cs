using Avalonia;
using Avalonia.Data.Converters;
using System;
using System.Globalization;

namespace Carina.PixelViewer.Data.Converters;

/// <summary>
/// <see cref="IValueConverter"/> which converts <see cref="PixelSize"/> to readable string in the form of "width × height".
/// </summary>
class PixelSizeToStringConverter : IValueConverter
{
	/// <summary>
	/// Default instance.
	/// </summary>
	public static readonly PixelSizeToStringConverter Default = new();


	/// <inheritdoc/>
	public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
		value is PixelSize size ? $"{size.Width} × {size.Height}" : null;


	/// <inheritdoc/>
	public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
		throw new NotSupportedException();
}
