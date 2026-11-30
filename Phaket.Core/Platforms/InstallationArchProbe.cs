using System.Diagnostics;
using System.Reflection.PortableExecutable;
using Phaket.Core.Execution;
using Phaket.Core.Omrl;

namespace Phaket.Core.Platforms;

public static class InstallationArchProbe
{
    public static string? Probe(string gameRoot, GameDefinition definition)
    {
        // A native build (Valheim on Linux) is an ELF binary: its header names the machine.
        foreach (var native in definition.NativeExecutables?.Values ?? [])
        {
            try
            {
                var path = PathBoundary.Resolve(gameRoot, native);
                if (File.Exists(path) && ElfArch(path) is { } elf) return elf;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PhaketException or ArgumentException)
            {
                Trace.TraceWarning("Cannot probe ELF architecture for {0}: {1}", native, ex.Message);
            }
        }
        var candidates = new[] { definition.MainExecutable, "GameAssembly.dll", "UnityPlayer.dll" };
        foreach (var candidate in candidates.Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var path = PathBoundary.Resolve(gameRoot, candidate!);
                if (!File.Exists(path)) continue;
                using var stream = File.OpenRead(path);
                using var pe = new PEReader(stream);
                var headers = pe.PEHeaders;
                var optional = headers.PEHeader;
                if (optional is null) throw new BadImageFormatException("Missing PE optional header");
                // Any CLR directory makes Machine unreliable for managed binaries.
                if (optional.CorHeaderTableDirectory.Size != 0 || optional.CorHeaderTableDirectory.RelativeVirtualAddress != 0)
                    continue;
                var machine = headers.CoffHeader.Machine;
                if (machine == Machine.I386 && optional.Magic == PEMagic.PE32) return "x86";
                if (machine == Machine.Amd64 && optional.Magic == PEMagic.PE32Plus) return "x64";
                Trace.TraceWarning("Unrecognized PE architecture in {0}", path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or PhaketException or ArgumentException)
            {
                Trace.TraceWarning("Cannot probe PE architecture for {0}: {1}", candidate, ex.Message);
            }
        }
        return null;
    }

    // ELF: magic, class (1 = 32-bit, 2 = 64-bit) at byte 4, little-endian e_machine at byte 18.
    internal static string? ElfArch(string path)
    {
        Span<byte> header = stackalloc byte[20];
        using var stream = File.OpenRead(path);
        if (stream.Read(header) < 20 || header[0] != 0x7F || header[1] != (byte)'E' || header[2] != (byte)'L' || header[3] != (byte)'F'
            || header[5] != 1) return null;
        var machine = header[18] | header[19] << 8;
        return (header[4], machine) switch { (2, 0x3E) => "x64", (1, 0x03) => "x86", _ => null };
    }
}
