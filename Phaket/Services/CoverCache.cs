using System.Security.Cryptography;
using System.Text;

namespace Phaket.Services;

// PAK-150: store box art (Epic catalog keyImages, Steam's public CDN) once on disk,
// so the library never refetches it. Only known image CDNs over https, size-capped.
public static class CoverCache
{
    private static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly SemaphoreSlim gate = new(4);
    private static readonly HashSet<string> missing = [];
    private const long MaxBytes = 8 * 1024 * 1024;
    private static readonly string[] hosts = ["cdn1.epicgames.com", "cdn2.unrealengine.com", "shared.steamstatic.com", "shared.akamai.steamstatic.com", "shared.cloudflare.steamstatic.com"];

    internal static string Directory { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "phaket", "covers");

    // Tests point this at a fake; the default never goes online under PHAKET_TEST_MODE.
    internal static Func<Uri, CancellationToken, Task<byte[]?>> Download { get; set; } = DownloadAsync;

    public static bool IsAllowed(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && hosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase);

    public static async Task<string?> GetAsync(string url, CancellationToken ct = default)
    {
        if (!IsAllowed(url)) return null;
        var path = Path.Combine(Directory, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(url))) + ".img");
        if (File.Exists(path)) return path;
        lock (missing) if (missing.Contains(url)) return null;
        await gate.WaitAsync(ct);
        try
        {
            if (File.Exists(path)) return path;
            var bytes = await Download(new Uri(url), ct);
            if (bytes is null || bytes.Length == 0)
            {
                lock (missing) missing.Add(url);
                return null;
            }
            System.IO.Directory.CreateDirectory(Directory);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllBytesAsync(temp, bytes, ct);
            File.Move(temp, path, overwrite: true);
            return path;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; } // no art is fine: the tile keeps its placeholder
        finally { gate.Release(); }
    }

    private static async Task<byte[]?> DownloadAsync(Uri uri, CancellationToken ct)
    {
        if (Environment.GetEnvironmentVariable("PHAKET_TEST_MODE") == "1") return null;
        using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType?.StartsWith("image/", StringComparison.Ordinal) != true ||
            response.Content.Headers.ContentLength > MaxBytes) return null;
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxBytes) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }
}
