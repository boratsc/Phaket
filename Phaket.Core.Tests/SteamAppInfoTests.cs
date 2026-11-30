using System.Text;
using Phaket.Core.Platforms;

namespace Phaket.Core.Tests;

// PAK-150: the Steam library comes from the client's own cache, offline and without a Web API key.
public class SteamAppInfoTests
{
    // Writes appinfo.vdf v29: header, entries with binary KeyValues keyed by a string table.
    private static void WriteAppInfo(string path, params (uint Id, string Name, string Type)[] apps)
    {
        string[] table = ["appinfo", "common", "name", "type", "appid"];
        using var body = new MemoryStream();
        var w = new BinaryWriter(body);
        void Key(byte kind, string key) { w.Write(kind); w.Write((uint)Array.IndexOf(table, key)); }
        void Str(string key, string value) { Key(1, key); w.Write(Encoding.UTF8.GetBytes(value)); w.Write((byte)0); }
        foreach (var app in apps)
        {
            using var kv = new MemoryStream();
            var outer = w;
            w = new BinaryWriter(kv);
            Key(0, "appinfo"); Key(2, "appid"); w.Write(app.Id); Key(0, "common"); Str("name", app.Name); Str("type", app.Type); w.Write((byte)8); w.Write((byte)8); w.Write((byte)8);
            var payload = kv.ToArray();
            w = outer;
            w.Write(app.Id);
            w.Write((uint)(4 + 4 + 8 + 20 + 4 + 20 + payload.Length));
            w.Write(new byte[4 + 4 + 8 + 20 + 4 + 20]);
            w.Write(payload);
        }
        w.Write(0u);
        var entries = body.ToArray();
        using var file = new BinaryWriter(File.Create(path));
        file.Write(0x07564429u); file.Write(1u); file.Write((long)(16 + entries.Length));
        file.Write(entries);
        file.Write((uint)table.Length);
        foreach (var s in table) { file.Write(Encoding.UTF8.GetBytes(s)); file.Write((byte)0); }
    }

    [Fact]
    public void Owned_games_are_cached_library_apps_of_type_game_with_their_local_art()
    {
        var root = Directory.CreateTempSubdirectory("phaket-steam-root-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "appcache"));
            WriteAppInfo(Path.Combine(root, "appcache", "appinfo.vdf"),
                (945360, "Among Us", "Game"), (1493710, "Proton Experimental", "Tool"), (500, "Some DLC", "DLC"), (440, "Team Fortress 2", "game"), (999, "Not owned", "game"));
            var cache = Path.Combine(root, "appcache", "librarycache");
            foreach (var id in new[] { "945360", "1493710", "500", "440" }) Directory.CreateDirectory(Path.Combine(cache, id));
            Directory.CreateDirectory(Path.Combine(cache, "440", "abc"));
            File.WriteAllBytes(Path.Combine(cache, "440", "abc", "library_600x900.jpg"), [1]);

            var owned = SteamAppInfo.OwnedGames(root).OrderBy(o => o.App.AppId).ToArray();
            Assert.Equal(["440", "945360"], owned.Select(o => o.App.AppId));
            Assert.Equal("Team Fortress 2", owned[0].App.Name);
            Assert.EndsWith(Path.Combine("abc", "library_600x900.jpg"), owned[0].Cover);
            Assert.Null(owned[1].Cover);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void An_unknown_or_cut_file_gives_no_list_instead_of_a_crash()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, [1, 2, 3, 4, 5, 6, 7, 8, 9]);
            Assert.Empty(SteamAppInfo.Read(path));
            WriteAppInfo(path, (440, "Team Fortress 2", "game"));
            var bytes = File.ReadAllBytes(path);
            File.WriteAllBytes(path, bytes[..40]);
            Assert.Empty(SteamAppInfo.Read(path));
        }
        finally { File.Delete(path); }
    }
}
