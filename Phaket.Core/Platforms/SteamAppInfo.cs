using System.Text;

namespace Phaket.Core.Platforms;

// The Steam client's own cache (appcache/appinfo.vdf, binary KeyValues v28/v29) names every app it
// knows with its type (game, tool, dlc, config). Together with appcache/librarycache/<appid>, which the
// client fills for the apps in the user's library, it lists owned games offline and without a Web API key.
public static class SteamAppInfo
{
    public sealed record App(string AppId, string Name, string Type);

    public static IReadOnlyDictionary<string, App> Read(string appInfoPath)
    {
        var apps = new Dictionary<string, App>(StringComparer.Ordinal);
        var data = File.ReadAllBytes(appInfoPath);
        if (data.Length < 8) return apps;
        uint magic = BitConverter.ToUInt32(data, 0);
        if (magic is not (0x07564428 or 0x07564429)) return apps; // unknown format: no list rather than a wrong one
        int offset = 8;
        string[]? strings = null;
        if (magic == 0x07564429)
        {
            long tableAt = BitConverter.ToInt64(data, offset);
            offset += 8;
            if (tableAt < 0 || tableAt + 4 > data.Length) return apps;
            int count = (int)BitConverter.ToUInt32(data, (int)tableAt);
            strings = new string[count];
            int q = (int)tableAt + 4;
            for (int i = 0; i < count; i++) strings[i] = CString(data, ref q);
        }
        while (offset + 8 <= data.Length)
        {
            uint appId = BitConverter.ToUInt32(data, offset);
            if (appId == 0) break;
            int size = (int)BitConverter.ToUInt32(data, offset + 4);
            int start = offset + 8, end = start + size;
            if (size < 0 || end > data.Length) break;
            offset = end;
            try
            {
                // infoState, lastUpdated, picsToken, sha1, changeNumber, binary sha1
                int q = start + 4 + 4 + 8 + 20 + 4 + 20;
                var root = Node(data, ref q, end, strings);
                if (root.GetValueOrDefault("appinfo") is Dictionary<string, object> info && info.GetValueOrDefault("common") is Dictionary<string, object> common)
                    apps[appId.ToString(System.Globalization.CultureInfo.InvariantCulture)] =
                        new(appId.ToString(System.Globalization.CultureInfo.InvariantCulture), common.GetValueOrDefault("name") as string ?? "", (common.GetValueOrDefault("type") as string ?? "").ToLowerInvariant());
            }
            catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException or InvalidDataException) { /* one broken entry skips only itself */ }
        }
        return apps;
    }

    // Owned games: apps in the library cache whose appinfo type is "game".
    public static IReadOnlyList<(App App, string? Cover)> OwnedGames(string steamRoot)
    {
        var appInfo = Path.Combine(steamRoot, "appcache", "appinfo.vdf");
        var cache = Path.Combine(steamRoot, "appcache", "librarycache");
        if (!File.Exists(appInfo) || !Directory.Exists(cache)) return [];
        var apps = Read(appInfo);
        var result = new List<(App, string?)>();
        foreach (var dir in Directory.EnumerateDirectories(cache))
        {
            var id = Path.GetFileName(dir);
            if (!apps.TryGetValue(id, out var app) || app.Type != "game" || app.Name.Length == 0) continue;
            var cover = Directory.EnumerateFiles(dir, "library_600x900*.jpg", SearchOption.AllDirectories).Order(StringComparer.Ordinal).FirstOrDefault();
            result.Add((app, cover));
        }
        return result;
    }

    private static Dictionary<string, object> Node(byte[] data, ref int q, int end, string[]? strings)
    {
        var node = new Dictionary<string, object>(StringComparer.Ordinal);
        while (q < end)
        {
            byte type = data[q++];
            if (type == 8) return node;
            string key;
            if (strings is null) key = CString(data, ref q);
            else
            {
                int index = (int)BitConverter.ToUInt32(data, q);
                q += 4;
                if ((uint)index >= strings.Length) throw new InvalidDataException("key index");
                key = strings[index];
            }
            object value;
            switch (type)
            {
                case 0: value = Node(data, ref q, end, strings); break;
                case 1: value = CString(data, ref q); break;
                case 2: case 3: case 4: case 6: value = BitConverter.ToUInt32(data, q); q += 4; break;
                case 7: case 10: value = BitConverter.ToUInt64(data, q); q += 8; break;
                default: throw new InvalidDataException("type " + type);
            }
            node[key] = value;
        }
        throw new InvalidDataException("unterminated");
    }

    private static string CString(byte[] data, ref int q)
    {
        int zero = Array.IndexOf(data, (byte)0, q);
        if (zero < 0) throw new InvalidDataException("string");
        var value = Encoding.UTF8.GetString(data, q, zero - q);
        q = zero + 1;
        return value;
    }
}
