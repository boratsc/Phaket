using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Phaket.Services;

public sealed class AssetImageConverter : IValueConverter
{
    public static AssetImageConverter Instance { get; } = new();
    private readonly Dictionary<string, Bitmap> images = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string path || path.Length == 0) return null;
        // Downloaded box art (CoverCache) is a local file; it is decoded at the width it is
        // drawn at (ConverterParameter), a full 1200x1600 bitmap per tile would cost gigabytes.
        if (Path.IsPathRooted(path))
        {
            int width = int.TryParse(parameter as string, NumberStyles.Integer, CultureInfo.InvariantCulture, out var w) && w > 0 ? w : 400;
            var key = path + "|" + width;
            if (images.TryGetValue(key, out var cached)) return cached;
            try
            {
                using var file = File.OpenRead(path);
                return images[key] = Bitmap.DecodeToWidth(file, width);
            }
            catch { return null; } // a broken cache file keeps the placeholder
        }
        if (!Uri.TryCreate(path, UriKind.Absolute, out var uri) || !AssetLoader.Exists(uri)) return null;
        if (!images.TryGetValue(path, out var image))
        {
            using var stream = AssetLoader.Open(uri);
            images[path] = image = new Bitmap(stream);
        }
        return image;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
