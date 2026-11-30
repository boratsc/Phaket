using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Phaket.Services;

public interface IProfileSnapshotClient
{
    Task<JsonDocument> FetchAsync(ProfileLink link, CancellationToken cancellationToken = default);
}

public sealed class HttpProfileSnapshotClient : IProfileSnapshotClient
{
    public async Task<JsonDocument> FetchAsync(ProfileLink link, CancellationToken cancellationToken = default)
    {
        string endpoint = CatalogSettings.Load();
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var apiEndpoint))
            throw new UriFormatException("A valid HTTP or HTTPS API endpoint is required.");
        using var client = DeviceIdentityServices.Current?.CreateHttpClient(endpoint) ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var address = DeviceIdentityServices.NormalizeEndpoint(apiEndpoint);
        var requestUri = new Uri(address, $"packages/{Uri.EscapeDataString(link.Slug)}/versions/{link.Version}");
        using var response = await client.GetAsync(requestUri, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var limited = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (limited.Length + read > 1_048_576) throw new InvalidDataException("Snapshot too large.");
            await limited.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        var bytes = limited.ToArray();
        Phaket.Core.Catalog.ModCatalogSigning.Verify(response, System.Text.Encoding.UTF8.GetString(bytes), requestUri); // PAK-153
        return JsonDocument.Parse(bytes);
    }
}

public sealed record ProfileLink(string Slug, int Version)
{
    private static readonly Regex Format = new("^phaket://profile/([a-z0-9]+(?:-[a-z0-9]+)*)/([1-9][0-9]*)$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public string ToUri() => $"phaket://profile/{Slug}/{Version}";

    public static bool TryParse(string? value, out ProfileLink? link)
    {
        link = null;
        if (value is null || value.Length > 256) return false;
        var match = Format.Match(value);
        if (!match.Success || match.Groups[1].Value.Length > 80 ||
            !int.TryParse(match.Groups[2].Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var version))
            return false;
        link = new ProfileLink(match.Groups[1].Value, version);
        return true;
    }
}
