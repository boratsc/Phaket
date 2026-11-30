using System.Runtime.InteropServices;
using Phaket.Core.Omrl;

namespace Phaket.Core.Execution;

// PAK-146 (model B): a package tree is materialized from the read-only vanilla cache with
// copy-on-write where the filesystem supports it (reflink) and a full copy otherwise.
// Hard links are never used: two packages sharing an inode would silently write into each
// other, and a clone source is only ever opened read-only.
//
// Per file: Probe -> TryClone -> fallback copy. A failed clone is not an error: it is the
// "filesystem or volume does not support it" answer the fallback exists for.
public interface IFileCloner
{
    // Whether clones are worth attempting for this destination tree.
    bool Probe(string directory);
    bool TryClone(string source, string destination);
}

public enum CloneSupport { None, BtrfsOrXfs, ReFS, Unknown }

// PAK-146, re-enabled in 0.1 (decision 2026-11-30: mods and packages always install into a
// package tree beside the game; the vanilla install is never written). The review's objections
// to the first version and what answers each here:
// - a path race between "target is absent" and the rename into place: the promotion is
//   renameat2(RENAME_NOREPLACE) on Linux and MoveFile (never replaces) on Windows, so a name that
//   appears meanwhile is refused by the kernel, not overwritten;
// - a GUID or a journal proves nothing about who owns a name: nothing beside the target is ever
//   restored, adopted or deleted; cleanup removes only the staging tree this very run created,
//   identified by a random token written into it right after creation;
// - an existing target (someone else's tree) is never replaced or moved aside: it is refused;
// - links: the target's and staging's parents must be plain paths, the source is enumerated
//   without links, and source/target may not nest in each other.
public static class PackageMaterializer
{
    // The refusal of a disabled materialization: its own code, so a caller can say "not available
    // in this build" instead of a missing-artifact cause the user cannot act on.
    public const string DisabledCode = "PACKAGE_MATERIALIZATION_DISABLED";

    public static PhaketException Disabled(string target) =>
        new(DisabledCode, ("path", target));

    public const string PartialSuffix = ".partial";
    // Suffix of a staging tree: "<parent>/.<target>.partial-<guid>". That shape is what a killed
    // run of the closed half leaves behind, so it is the pattern a refusal of it names.
    public const string StagingSuffix = PartialSuffix + "-";
    public const string JournalSuffix = PartialSuffix + ".journal";
    public const string LeftoverSuffix = PartialSuffix + "-";

    // The directory/file name decisions of the closed half: what it would create beside the
    // target, and what it would refuse. Kept (and tested) for the handle-based re-enable, whose
    // staging, journal and leftover names a host may well find on disk by then.
    // shortcut: dead until the build returns; its own test in PackageMaterializerTests holds it.
    internal static string NewStaging(string parent, string targetName)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var candidate = Path.Combine(parent, "." + targetName + StagingSuffix + Guid.NewGuid().ToString("N"));
            if (!Path.Exists(candidate)) return candidate;
        }
        throw Unresolved("no free staging name", parent);
    }

    internal static PhaketException Occupied(string reason, string path) =>
        new(ErrorCodes.ArtifactMissing, ("artifact", path), ("path", path), ("reason", reason));

    internal static PhaketException Unresolved(string reason, string path) =>
        new(ErrorCodes.ArtifactMissing, ("artifact", path), ("path", path), ("reason", reason));

    public static Task<IReadOnlyList<string>> MaterializeAsync(
        string sourceDir, string targetDir, IProgress<(long copiedBytes, long totalBytes)>? progress = null,
        CancellationToken ct = default) =>
        MaterializeAsync(sourceDir, targetDir, progress, DefaultCloner(), ct);

    // freeBytes: injected so tests can force the disk-full refusal before any copy.
    public static async Task<IReadOnlyList<string>> MaterializeAsync(
        string sourceDir, string targetDir, IProgress<(long copiedBytes, long totalBytes)>? progress,
        IFileCloner cloner, CancellationToken ct = default, Func<string, long>? freeBytes = null)
    {
        ct.ThrowIfCancellationRequested();
        await Task.Yield(); // the copy is long: never inside the caller's synchronous part
        var source = Path.GetFullPath(sourceDir).TrimEnd(Path.DirectorySeparatorChar);
        var target = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar);
        var parent = Path.GetDirectoryName(target) ?? throw Unresolved("no parent", target);
        if (!Directory.Exists(source) || BareTree.IsLink(source) || !BareTree.IsPlainPath(source))
            throw new PhaketException(ErrorCodes.ValidationFailed, ("detail", $"vanilla cache missing or not a plain directory: {source}"));
        // Every component is plain, so these full paths are the real ones: nesting is a prefix test.
        if (!BareTree.IsPlainPath(target)) throw Unresolved("link in target path", target);
        if (PathBoundary.IsWithin(source, target) || PathBoundary.IsWithin(target, source))
            throw new PhaketException(ErrorCodes.PathOutOfBounds, ("path", target));
        if (Path.Exists(target) || BareTree.IsLink(target)) throw Occupied("target exists", target);
        // A leftover of a killed run (any scheme: staging, partial, journal) is never adopted,
        // completed or removed - nor is a fresh tree built beside it: the run stops and names it.
        if (Directory.Exists(parent) && Leftover(parent, Path.GetFileName(target)) is { } leftover)
            throw Occupied("leftover beside the target", leftover);

        var files = BareTree.PackageFiles(source);
        var total = files.Sum(f => new FileInfo(f).Length);
        var free = freeBytes?.Invoke(target) ?? FreeBytes(parent);
        if (free < total)
        {
            var missingMb = (total - Math.Max(free, 0) + (1 << 20) - 1) >> 20;
            throw new PhaketException(ErrorCodes.DiskFull,
                ("requiredMb", missingMb.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("path", target));
        }

        Directory.CreateDirectory(parent);
        if (!BareTree.IsPlainPath(parent)) throw Unresolved("link in target path", parent);
        var staging = NewStaging(parent, Path.GetFileName(target));
        var token = CreateOwned(staging);
        var created = new List<string>(files.Count);
        try
        {
            var useClone = cloner.Probe(staging);
            long copied = 0;
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(source, file);
                var destination = Path.Combine(staging, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                if (!useClone || !cloner.TryClone(file, destination)) CopyFile(file, destination);
                created.Add(Path.Combine(target, relative));
                copied += new FileInfo(file).Length;
                progress?.Report((copied, total));
            }
            // A link inside the run's own tree (none was copied, so something put it there) is
            // refused while the token still proves the tree is ours to remove.
            BareTree.Files(staging, ErrorCodes.ArtifactMissing, staging);
            File.Delete(Path.Combine(staging, OwnerFileName));
            // The cache's own hash is the trust anchor; a cache without one has nothing to compare.
            if (VanillaCache.ReadTreeHash(source) is { } expected && VanillaCache.ComputeTreeHash(staging) != expected)
                throw new PhaketException(ErrorCodes.ArtifactHashMismatch, ("artifact", source));
            token = null; // the token is consumed; from here the proof is the exact file list written
            Promote(staging, target);
            return created;
        }
        catch
        {
            RemoveOwned(staging, token, files.Select(file => Path.GetRelativePath(source, file)));
            throw;
        }
    }

    private static string? Leftover(string parent, string name)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return Directory.EnumerateFileSystemEntries(parent).FirstOrDefault(entry =>
        {
            var other = Path.GetFileName(entry);
            return other.StartsWith(name + PartialSuffix, comparison) || other.StartsWith("." + name + StagingSuffix, comparison);
        });
    }

    // The proof a cleanup asks for: a random token this run wrote into the staging tree it created.
    internal const string OwnerFileName = ".phaket-staging-owner";

    private static string CreateOwned(string staging)
    {
        Directory.CreateDirectory(staging);
        if (BareTree.IsLink(staging)) throw Unresolved("staging is a link", staging);
        var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
        using (var stream = new FileStream(Path.Combine(staging, OwnerFileName), FileMode.CreateNew, FileAccess.Write))
            stream.Write(System.Text.Encoding.ASCII.GetBytes(token));
        return token;
    }

    // Deletes the staging tree only while it provably still is this run's: a plain directory
    // holding this run's token, or (once the token is consumed) holding exactly the files this run
    // wrote and nothing else. A tree swapped in at that name is left exactly as it is.
    private static void RemoveOwned(string staging, string? token, IEnumerable<string> written)
    {
        try
        {
            if (BareTree.IsLink(staging) || !Directory.Exists(staging)) return;
            var owner = Path.Combine(staging, OwnerFileName);
            var ours = token is not null
                ? !BareTree.IsLink(owner) && File.Exists(owner) && File.ReadAllText(owner) == token
                : SameFiles(staging, written);
            if (ours) Directory.Delete(staging, recursive: true); // removes links, never their targets
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PhaketException) { }
    }

    private static bool SameFiles(string staging, IEnumerable<string> written)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var present = BareTree.Files(staging, ErrorCodes.ArtifactMissing, staging).Select(f => Path.GetRelativePath(staging, f));
        return new HashSet<string>(present, comparer).SetEquals(written);
    }

    // The same no-replace rename for another tree writer (the vanilla cache publication):
    // false when the destination exists by now, never a replacement.
    internal static bool TryRenameNoReplace(string source, string destination)
    {
        try { Promote(source, destination); return true; }
        catch (PhaketException) { return false; }
    }

    // Atomic, never replacing: the kernel refuses a destination that exists by now.
    private static void Promote(string staging, string target)
    {
        if (OperatingSystem.IsLinux())
        {
            if (Renameat2(AtFdCwd, staging, AtFdCwd, target, RenameNoReplace) == 0) return;
            var errno = Marshal.GetLastPInvokeError();
            // EEXIST 17 / ENOTEMPTY 39: the name was taken meanwhile. ENOSYS/EINVAL: no renameat2 here.
            if (errno is 17 or 39) throw Occupied("target appeared during materialization", target);
            if (errno is not (38 or 22)) throw Unresolved("rename failed (errno " + errno + ")", target);
        }
        // Windows MoveFile and the fallback never replace an existing destination either.
        if (Path.Exists(target)) throw Occupied("target appeared during materialization", target);
        Directory.Move(staging, target);
    }

    private const int AtFdCwd = -100;
    private const uint RenameNoReplace = 1;

    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int Renameat2(int oldDirFd, string oldPath, int newDirFd, string newPath, uint flags);

    // PAK-146 D: is this directory exactly the cached build? The cache's own hash is the trust
    // anchor (an entry without one proves nothing). Vanilla files may be missing from the
    // directory (a switched branch); a file the cache lacks is allowed only when it belongs to
    // the plan that was installed here (the caller passes its game-relative targets).
    public static bool Matches(string directory, string? buildId, string cacheDirectory,
        CancellationToken ct = default, IEnumerable<string>? written = null) =>
        Matches(directory, cacheDirectory, ct, written, buildId: buildId);

    // PAK-146: when the caller knows which store/version/manifest the entry must be, a marker
    // naming another build is not accepted even though its own hash is consistent. False is the
    // answer for any cache that cannot be read as a plain tree (a link inside it included).
    public static bool Matches(string directory, string cacheDirectory, CancellationToken ct = default,
        IEnumerable<string>? written = null, string? buildId = null, string? store = null,
        string? version = null, string? manifestId = null)
    {
        // A verified hash still says nothing about a build id that was not named: the caller's id
        // was accepted for every entry, which would let any cached full package answer for it.
        if (buildId is not null && (store is null || version is null)) return false;
        var hash = store is null || version is null
            ? VanillaTree.Verify(buildId, cacheDirectory)
            : VanillaTree.Verify(cacheDirectory, store, version, manifestId);
        if (hash is null) return false;
        // A writable-area pattern is a folder or a file tree the mods may own; "BepInEx/**"
        // also names the folder itself, so the pattern is cut at the first segment boundary.
        var directoryFull = Path.GetFullPath(directory);
        var ignored = (written ?? []).Select(area => Path.GetFullPath(Path.Combine(directoryFull,
            area.Split('/', '\\')[0])));
        try { return VanillaTree.Matches(cacheDirectory, directoryFull, ignored, ct); }
        catch (PhaketException) { return false; }
    }

    private static void CopyFile(string source, string destination)
    {
        // The enumeration refused links already; this keeps the single-file entry honest.
        if (BareTree.IsLink(source))
            throw new PhaketException(ErrorCodes.ArtifactMissing, ("artifact", source), ("path", source));
        // File.Copy, not a stream pump: the source's mode travels with the copy (a game's
        // executable must stay executable) - a File.Create destination would drop it.
        File.Copy(source, destination, overwrite: true);
        // Timestamps are preserved like the pre-PAK-146 copy; attribute translation across
        // volumes is not (it throws on the other platform's flags).
        try { File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(source)); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // Free space on the volume holding path; long.MaxValue when it cannot be read, which
    // skips the refusal rather than blocking a copy that might work. DriveInfo reads statvfs
    // on Linux and GetDiskFreeSpaceEx on Windows, so no P/Invoke of our own is involved.
    public static long FreeBytes(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root)) return long.MaxValue;
            var available = new DriveInfo(root).AvailableFreeSpace;
            return available > 0 ? available : long.MaxValue;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return long.MaxValue;
        }
    }

    // Probe: two scratch files in the destination directory, one cloned onto the other,
    // both removed. Data only — the answer is for logs and UI diagnostics.
    public static CloneSupport TryDetectCloneSupport(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var name = Path.Combine(directory, ".phaket-probe-" + Guid.NewGuid().ToString("N"));
            var source = name + ".a";
            var destination = name + ".b";
            try
            {
                File.WriteAllBytes(source, [0x50, 0x48, 0x4B, 0x01]);
                File.WriteAllBytes(destination, [0, 0, 0, 0, 0, 0]);
                return TryCloneFile(source, destination) switch
                {
                    CloneResult.Success => OperatingSystem.IsWindows() ? CloneSupport.ReFS : CloneSupport.BtrfsOrXfs,
                    CloneResult.Unsupported => CloneSupport.None,
                    _ => CloneSupport.Unknown
                };
            }
            finally
            {
                TryDelete(source);
                TryDelete(destination);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return CloneSupport.Unknown;
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public static IFileCloner DefaultCloner() => new PlatformCloner();

    // One file into an existing tree (the executor copies file by file so it can journal each
    // base state): clone, then full copy. The caller-visible behaviour is File.Copy's.
    public static void CopyOne(string source, string destination)
    {
        // The destination tree is one this code created (a package or sandbox tree): its path must
        // be plain and the destination itself not a link, so a copy never lands outside it.
        var full = Path.GetFullPath(destination);
        if (!BareTree.IsPlainPath(full) || BareTree.IsLink(full)) throw Unresolved("link in destination path", full);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        if (TryCloneFile(source, full) == CloneResult.Success) return;
        CopyFile(source, full);
    }

    // Every file attempts a clone and the platform decides; the probe would only repeat the
    // same ioctl once more.
    private sealed class PlatformCloner : IFileCloner
    {
        public bool Probe(string directory) => true;
        public bool TryClone(string source, string destination) => TryCloneFile(source, destination) == CloneResult.Success;
    }

    internal enum CloneResult { Success, Unsupported, Failed }

    internal static CloneResult TryCloneFile(string source, string destination) =>
        OperatingSystem.IsWindows() ? Windows.TryClone(source, destination) : Linux.TryClone(source, destination);

    // ReFS needs a cluster-aligned clone range; 0 when the volume reported no cluster size.
    internal static long CloneAlignment(long size, long alignment) => Windows.AlignUp(size, alignment);

    // ioctl(FICLONE) shares extents between two files on one btrfs/XFS filesystem.
    private static class Linux
    {
        private const int O_WRONLY = 1;
        private const int O_CREAT = 0x40;
        private const int O_TRUNC = 0x200;
        private const int O_CLOEXEC = 0x80000;
        private const long FICLONE = 0x40049409; // _IOW(0x94, 9, int)

        [DllImport("libc", EntryPoint = "open", SetLastError = true)]
        private static extern int Open(string path, int flags, int mode);

        [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
        private static extern int Ioctl(int fd, long request, int arg);

        [DllImport("libc", EntryPoint = "close", SetLastError = true)]
        private static extern int Close(int fd);

        public static CloneResult TryClone(string source, string destination)
        {
            // Read-only is the only way the cache side is ever opened.
            var readable = Open(source, O_CLOEXEC, 0);
            if (readable < 0) return CloneResult.Failed;
            var writable = Open(destination, O_WRONLY | O_CREAT | O_TRUNC | O_CLOEXEC, 0x1B4 /* 0664 */);
            if (writable < 0) { Close(readable); return CloneResult.Failed; }
            try
            {
                if (Ioctl(writable, FICLONE, readable) == 0) return CloneResult.Success;
                // EOPNOTSUPP 95 / EXDEV 18: another filesystem or no reflink support.
                return Marshal.GetLastPInvokeError() is 95 or 18 ? CloneResult.Unsupported : CloneResult.Failed;
            }
            finally
            {
                Close(readable);
                Close(writable);
            }
        }
    }

    // FSCTL_DUPLICATE_EXTENTS_TO_FILE: "The FSCTL is sent on a handle opened to the target file"
    // and DUPLICATE_EXTENTS_DATA {FileHandle, SourceFileOffset, TargetFileOffset, ByteCount} carries
    // "a handle to the source file" (MS-FSCC 2.3.7.1, winioctl.h). The review claim of a
    // SourceHandle/DestinationHandle/SizeOfThis structure is not in the Windows contract.
    // The block-clone rules (Block cloning on ReFS) require cluster-aligned offset/length, align
    // the destination file first, and cap a single clone at 4 GB - a violating ioctl answers
    // STATUS_INVALID_PARAMETER, which this method would read as "unsupported" while leaving an
    // empty destination behind, so those are fixed up here instead. A non-ReFS volume answers
    // ERROR_INVALID_PARAMETER / ERROR_NOT_SUPPORTED, which is still the fallback signal.
    // R3d #8: the cluster size comes from GetDiskFreeSpaceW (sectorspercluster * bytespersector),
    // the destination is grown to the aligned size before any clone and trimmed back after.
    // shortcut: ReFS/Windows has no CI runner yet, so neither the ioctl nor its alignment is
    // exercised; verify on a real ReFS volume at the first Windows release.
    // Re-check at the first Windows run of release.yml.
    private static class Windows
    {
        private const uint FsctlDuplicateExtentsToFile = 0x94344;
        private const int ErrorNotSupported = 50;
        private const int ErrorInvalidParameter = 87;
        private const long MaxCloneBytes = 4L << 30;

        // GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, OPEN_EXISTING, NO_BUFFERING.
        private const uint SourceAccess = 0x80000000;
        private const uint DestinationAccess = 0x40000000;
        private const uint ShareAll = 3;
        private const uint OpenExisting = 3;
        private const uint NoBuffering = 0x20000000;

        [DllImport("kernel32", EntryPoint = "CreateFileW", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateFile(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32", EntryPoint = "DeviceIoControl", SetLastError = true)]
        private static extern bool DeviceIoControl(IntPtr handle, uint code, ref DuplicateExtentsData inBuffer, int inSize, IntPtr outBuffer, int outSize, out int returned, IntPtr overlapped);

        [DllImport("kernel32", EntryPoint = "GetFileSizeEx", SetLastError = true)]
        private static extern bool GetFileSizeEx(IntPtr handle, out long size);

        // "The destination region must not extend past the end of the file": the clone only fills
        // the first cluster, the rest is allocated by SetEndOfFile beforehand.
        [DllImport("kernel32", EntryPoint = "SetFilePointerEx", SetLastError = true)]
        private static extern bool SetFilePointerEx(IntPtr handle, long distance, out long newPosition, uint method);

        [DllImport("kernel32", EntryPoint = "SetEndOfFile", SetLastError = true)]
        private static extern bool SetEndOfFile(IntPtr handle);

        // SectorsPerCluster, BytesPerSector: their product is the volume's cluster size.
        // GetVolumeInformationW returns a max-component length and flags, not a cluster size.
        [DllImport("kernel32", EntryPoint = "GetDiskFreeSpaceW", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool GetDiskFreeSpace(string root, out uint sectorsPerCluster, out uint bytesPerSector, out uint freeClusters, out uint totalClusters);

        [DllImport("kernel32", EntryPoint = "CloseHandle")]
        private static extern bool CloseHandle(IntPtr handle);

        private static readonly IntPtr Invalid = new(-1);

        [StructLayout(LayoutKind.Sequential)]
        private struct DuplicateExtentsData
        {
            public IntPtr FileHandle;
            public long SourceFileOffset;
            public long TargetFileOffset;
            public long ByteCount;
        }

        public static CloneResult TryClone(string source, string destination)
        {
            // GENERIC_READ + FILE_SHARE_READ only for the cache side.
            var sourceHandle = CreateFile(source, SourceAccess, 1, IntPtr.Zero, OpenExisting, NoBuffering, IntPtr.Zero);
            if (sourceHandle == Invalid) return CloneResult.Failed;
            var destinationHandle = Invalid;
            try
            {
                if (!GetFileSizeEx(sourceHandle, out var size) || size <= 0) return CloneResult.Success;
                // Always created, even for a failed attempt: the caller's fallback copy then
                // overwrites it instead of tripping over a missing parent.
                destinationHandle = CreateFile(destination, DestinationAccess, ShareAll, IntPtr.Zero, 2 /* CREATE_ALWAYS */, NoBuffering, IntPtr.Zero);
                if (destinationHandle == Invalid) return CloneResult.Failed;
                // An unknown geometry cannot be aligned, so no clone is attempted: the caller copies.
                var align = ClusterSize(destination);
                if (align <= 0) return CloneResult.Unsupported;
                // "The destination region must not extend past the end of the file, and neither
                // may an offset be aligned to a position beyond the destination file size"
                // (Block cloning on ReFS): the target is grown to the aligned size first, so a
                // clone request rounded up past the real size still fits inside the file.
                var aligned = CloneAlignment(size, align);
                if (!SetFilePointerEx(destinationHandle, aligned, out _, 0) || !SetEndOfFile(destinationHandle))
                    return CloneResult.Failed;
                var request = new DuplicateExtentsData { FileHandle = sourceHandle };
                for (long offset = 0; offset < size;)
                {
                    request.SourceFileOffset = request.TargetFileOffset = offset;
                    request.ByteCount = Math.Min(CloneAlignment(size - offset, align), MaxCloneBytes);
                    if (!DeviceIoControl(destinationHandle, FsctlDuplicateExtentsToFile, ref request, Marshal.SizeOf<DuplicateExtentsData>(), IntPtr.Zero, 0, out _, IntPtr.Zero))
                    {
                        var error = Marshal.GetLastPInvokeError();
                        return error is ErrorNotSupported or ErrorInvalidParameter ? CloneResult.Unsupported : CloneResult.Failed;
                    }
                    offset += request.ByteCount;
                }
                // Trim the allocation the clone needed back to the source's exact length. The clone
                // itself may legitimately grow the file to its rounded range, so a size below the
                // source is the only evidence of a broken copy; anything else is trimmed here.
                if (!GetFileSizeEx(destinationHandle, out var written) || written < size) return CloneResult.Failed;
                if (written != size && (!SetFilePointerEx(destinationHandle, size, out _, 0) || !SetEndOfFile(destinationHandle)))
                    return CloneResult.Failed;
                return CloneResult.Success;
            }
            finally
            {
                if (destinationHandle != Invalid) CloseHandle(destinationHandle);
                CloseHandle(sourceHandle);
            }
        }

        // Bytes per cluster of the volume holding path; 0 when the volume cannot report it, which
        // makes the caller fall back to a plain copy.
        private static long ClusterSize(string path)
        {
            if (Path.GetPathRoot(Path.GetFullPath(path)) is { Length: > 0 } root
                && GetDiskFreeSpace(root, out var sectorsPerCluster, out var bytesPerSector, out _, out _))
                return (long)sectorsPerCluster * bytesPerSector;
            return 0;
        }

        // The smallest cluster multiple holding size; both ReFS offsets and lengths must be aligned.
        internal static long AlignUp(long size, long alignment) =>
            alignment <= 1 ? size : (size + alignment - 1) / alignment * alignment;
    }
}
