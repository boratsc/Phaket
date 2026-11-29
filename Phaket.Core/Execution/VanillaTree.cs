using Phaket.Core.Omrl;

namespace Phaket.Core.Execution;

// PAK-146 D: the verified vanilla a package is built from.
//
// A cache entry is trusted only when its marker names a version, its recorded tree hash is
// the tree on disk, and — when a build is being looked for — the marker names that same
// build (an entry tagged "unknown" or with another build never matches a known one).
//
// The installation itself is checked, never guessed. Vanilla files the cache holds may be
// missing from it (the user switched a branch); a differing byte means "not this build". A
// file the cache does not hold is only acceptable when it is a file Phaket itself wrote there
// (an in-place install's mod loader), which the caller passes in.
//
// A cache entry is a plain tree: a link in it (or an unreadable one) refuses the whole
// question instead of being read through, since a link addresses a file the entry does not
// own. Consumers translate that refusal into "not this build".
public static class VanillaTree
{
    // Game content only: the marker and the hash sidecar are Phaket metadata (same rule as
    // VanillaCache.ComputeTreeHash, which reads through BareTree too). A link is refused.
    public static IReadOnlyList<string> Content(string directory) =>
        BareTree.PackageFiles(directory).ToArray();

    // The cache's tree hash when the entry is verified, else null. The marker names the game
    // VERSION the entry was fetched for, never a build id: an entry is the labelled version's
    // tree, and the caller's installation facts already chose that version (buildId keys the
    // label, not the marker). An entry without a marker or a matching hash is not trusted.
    public static string? Verify(string? buildId, string cacheDirectory) =>
        buildId is not null && cacheDirectory.Length == 0 ? null : Inspect(cacheDirectory)?.Hash;

    // PAK-146: a verified entry must also be the one the caller means. A tree whose marker names
    // another store, version or manifest is not this build, even when its own hash is consistent.
    public static string? Verify(string cacheDirectory, string store, string version, string? manifestId = null) =>
        Inspect(cacheDirectory) is not { } inspected ? null
        : inspected.Marker.Store == store && inspected.Marker.Version == version
            && (manifestId is null || inspected.Marker.ManifestId == manifestId)
            ? inspected.Hash
            : null;

    // The entry's marker and tree hash, when the recorded hash is the tree on disk. A tree the
    // hash cannot be computed for (a link inside it) is not trusted: null, never a throw.
    public static (VanillaCacheMarker Marker, string Hash)? Inspect(string cacheDirectory)
    {
        if (!Directory.Exists(cacheDirectory)) return null;
        if (VanillaCache.ReadMarker(cacheDirectory) is not { } marker) return null;
        if (VanillaCache.ReadTreeHash(cacheDirectory) is not { } recorded) return null;
        var hash = VanillaCache.ComputeTreeHash(cacheDirectory);
        return hash is null || hash != recorded ? null : (marker, hash);
    }

    // The installation must be exactly the cached build: the cached files may be missing from
    // it, but nothing on disk may differ from them or be a game file the cache lacks. ignored:
    // absolute paths that are the plan's own writes (see PackageMaterializer.Matches). A link
    // in the cache throws (nothing was read through it); a link in the INSTALLATION is a file
    // the cache does not hold, so it is answered by `ignored` like any other extra file.
    public static bool Matches(string cacheDirectory, string installationDirectory, IEnumerable<string>? ignored = null,
        CancellationToken ct = default)
    {
        foreach (var file in Content(cacheDirectory))
        {
            ct.ThrowIfCancellationRequested();
            var other = Path.Combine(installationDirectory, Path.GetRelativePath(cacheDirectory, file));
            if (File.Exists(other) && !SameBytes(file, other)) return false;
        }
        var allowed = (ignored ?? []).Select(path => Path.GetFullPath(path)).ToHashSet(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var file in Content(installationDirectory))
            if (!File.Exists(Path.Combine(cacheDirectory, Path.GetRelativePath(installationDirectory, file)))
                && !allowed.Contains(Path.GetFullPath(file)))
                return false;
        return true;
    }

    // Fills the files the installation lacks from the cache; never overwrites one it has.
    public static IReadOnlyList<string> Complete(string cacheDirectory, string installationDirectory,
        CancellationToken ct = default)
    {
        var written = new List<string>();
        foreach (var file in Content(cacheDirectory))
        {
            ct.ThrowIfCancellationRequested();
            var destination = Path.Combine(installationDirectory, Path.GetRelativePath(cacheDirectory, file));
            if (File.Exists(destination) || BareTree.IsLink(destination)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            BareTree.CopyFile(file, destination, ErrorCodes.ArtifactMissing, cacheDirectory);
            written.Add(destination);
        }
        return written;
    }

    private static bool SameBytes(string left, string right)
    {
        // Links are refused before a byte is read (the enumeration above lists them).
        if (new FileInfo(left).Length != new FileInfo(right).Length) return false;
        using var first = File.OpenRead(left);
        using var second = File.OpenRead(right);
        var buffer = new byte[81920];
        var other = new byte[81920];
        while (true)
        {
            var read = first.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            if (read != second.ReadAtLeast(other, other.Length, throwOnEndOfStream: false)) return false;
            if (read == 0) return true;
            if (!buffer.AsSpan(0, read).SequenceEqual(other.AsSpan(0, read))) return false;
        }
    }
}