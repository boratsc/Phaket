using System.Globalization;
using Avalonia.Data.Converters;

namespace Phaket.Services;

// "pl-PL" → "PL", "en" → "EN": the short code on a language card (flag emoji do not render everywhere).
public sealed class LanguageBadgeConverter : IValueConverter
{
    public static LanguageBadgeConverter Instance { get; } = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string code && code.Length >= 2 ? code[..2].ToUpperInvariant() : "";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
