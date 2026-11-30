using Phaket.Core.Omrl;
using Phaket.Core.Platforms;

namespace Phaket.Core.Tests;

// Live run 2026-11-30: Valheim fetched on Linux is the native build (valheim.x86_64, ELF, no
// executable bit from DepotDownloader); the definition, the arch probe and the launch must know it.
public sealed class Pak146NativeLinuxBuildTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("phaket-native-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    private static GameDefinition Valheim() => GameDefinitionLoader.LoadYaml(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "definitions/games/valheim.yaml")));

    private static byte[] Elf(byte cls, ushort machine)
    {
        var bytes = new byte[64];
        bytes[0] = 0x7F; bytes[1] = (byte)'E'; bytes[2] = (byte)'L'; bytes[3] = (byte)'F';
        bytes[4] = cls; bytes[5] = 1;
        bytes[18] = (byte)machine; bytes[19] = (byte)(machine >> 8);
        return bytes;
    }

    [Fact]
    public void Valheim_definition_names_the_linux_binary_and_the_bepinex_start_script()
    {
        var valheim = Valheim();
        Assert.Equal("valheim.x86_64", valheim.ExecutableFor("linux"));
        Assert.Equal("valheim.exe", valheim.ExecutableFor("windows"));
        Assert.Equal("start_game_bepinex.sh", valheim.LoaderLaunchers!["linux"]);
        // HOME stays the user's so the Steam API finds ~/.steam; saves follow XDG_CONFIG_HOME.
        Assert.DoesNotContain("HOME", valheim.SavesIsolationFor("linux")!.Env!);
    }

    [Fact]
    public void A_native_binary_counts_as_the_game_file_and_probes_as_x64()
    {
        var valheim = Valheim();
        Assert.False(valheim.HasExecutable(root, "linux"));
        File.WriteAllBytes(Path.Combine(root, "valheim.x86_64"), Elf(2, 0x3E));
        Assert.True(valheim.HasExecutable(root, "linux"));
        Assert.Equal("x64", InstallationArchProbe.Probe(root, valheim));
        File.WriteAllBytes(Path.Combine(root, "x86"), Elf(1, 0x03));
        Assert.Equal("x86", InstallationArchProbe.ElfArch(Path.Combine(root, "x86")));
        File.WriteAllText(Path.Combine(root, "text"), "not an elf binary at all");
        Assert.Null(InstallationArchProbe.ElfArch(Path.Combine(root, "text")));
    }

    [Fact]
    public void The_native_binary_of_an_owned_tree_gets_the_executable_bit()
    {
        if (OperatingSystem.IsWindows()) return;
        var valheim = Valheim();
        var binary = Path.Combine(root, "valheim.x86_64");
        File.WriteAllBytes(binary, Elf(2, 0x3E));
        File.SetUnixFileMode(binary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        valheim.MarkNativeExecutable(root, "linux");
        Assert.True(File.GetUnixFileMode(binary).HasFlag(UnixFileMode.UserExecute));
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("bin/game")]
    public void A_native_executable_must_be_a_plain_file_name(string name)
    {
        var yaml = $$"""
            schemaVersion: game-definition/v0alpha1
            slug: fixture
            writableAreas: []
            nativeExecutables:
              linux: "{{name}}"
            """;
        Assert.Throws<PhaketException>(() => GameDefinitionLoader.LoadYaml(yaml));
    }

    // The progress bar stood still during the 3.9 GB fetch (live 2026-11-30): the tool's per-file
    // lines carry the share.
    [Theory]
    [InlineData(" 12.34% valheim_Data/level0", 0.1234)]
    [InlineData("100.00% valheim.x86_64", 1.0)]
    public void A_depot_downloader_file_line_is_progress(string line, double expected) =>
        Assert.Equal(expected, Phaket.Core.Execution.ToolBaseGameSource.DepotPercent(line)!.Value, 6);

    [Theory]
    [InlineData("Connecting to Steam3...")]
    [InlineData("Total downloaded: 3905219789 bytes")]
    [InlineData("250% nonsense")]
    [InlineData(null)]
    public void Other_tool_lines_are_not_progress(string? line) =>
        Assert.Null(Phaket.Core.Execution.ToolBaseGameSource.DepotPercent(line));

    // PAK-154 Epic: the installed version is read from the game's own files (Unity bundle version in
    // globalgamemanagers), never the Unity engine version that sits next to it.
    [Fact]
    public void The_epic_version_probe_reads_the_bundle_version_and_names_its_manifest()
    {
        var amongUs = GameDefinitionLoader.LoadYaml(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "definitions/games/among-us.yaml")));
        Directory.CreateDirectory(Path.Combine(root, "Among Us_Data"));
        var bytes = new List<byte>();
        bytes.AddRange(System.Text.Encoding.ASCII.GetBytes("2022.3.44f1")); bytes.Add(0);
        bytes.AddRange(new byte[] { 1, 2, 3 });
        bytes.AddRange(System.Text.Encoding.ASCII.GetBytes("Innersloth Among Us 2024.11.26")); bytes.Add(0);
        File.WriteAllBytes(Path.Combine(root, "Among Us_Data", "globalgamemanagers"), bytes.ToArray());
        Assert.Equal("2024.11.26", amongUs.ProbeVersion(root));
        Assert.Equal("963137e4c29d4c79a81323b8fab03a40_2024.11.26.manifest", amongUs.EpicManifestFor("2024.11.26"));
        Assert.Null(amongUs.ProbeVersion(Path.Combine(root, "missing")));
        Assert.StartsWith("https://", amongUs.EpicManifestMirror);
    }
}
