using System.Globalization;
using Avalonia.Data.Converters;

namespace Phaket.Services;

// "pl-PL" → "Polski", "en" → "English": each language in its own words, as pickers show it.
public sealed class LanguageNameConverter : IValueConverter
{
    public static LanguageNameConverter Instance { get; } = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string code || code.Length == 0) return "";
        try
        {
            var info = CultureInfo.GetCultureInfo(code);
            var name = (info.IsNeutralCulture ? info : info.Parent).NativeName;
            return name.Length == 0 ? code : char.ToUpper(name[0], info) + name[1..];
        }
        catch (CultureNotFoundException) { return code; }
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
