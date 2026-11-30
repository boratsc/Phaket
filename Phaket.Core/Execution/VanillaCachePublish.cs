using Phaket.Core.Omrl;

namespace Phaket.Core.Execution;

// PAK-146 review: publishing a fetched vanilla into the shared cache is fail-closed.
//
// VanillaCache.Promote keeps its "replace whatever sits there" contract for callers that may
// discard an old entry, and it is a recursive delete followed by a rename. Measured on the
// platform: Directory.Delete(target, recursive: true) removes the CONTENT of a directory
// symlink, not the link itself, so a linked key would delete a tree outside the cache, and a
// key that is itself a file link stops the promotion with "target not found". Both are refused
// here without touching the tree, which keeps the rule "a refusal leaves the entry identical".
//
// The key and its parent must also stay inside the cache root: a linked key component would let
// the rename land outside it and later reads would leave the root through the link.
public static class VanillaCachePublish
{
    // True once the staging tree is at the key. False when the key is already occupied (by any
    // entry kind), reachable only through a link out of the root, or the rename lost a race to
    // another writer: nothing is deleted, the staged tree is left to the caller.
    public static bool TryPublish(string stagingDirectory, string cacheDirectory, string cacheRoot)
    {
        var root = Path.GetFullPath(cacheRoot);
        var destination = Path.GetFullPath(cacheDirectory);
        if (!PathBoundary.IsWithin(root, destination) || !IsPlainPath(root, destination)) return false;
        if (Path.Exists(destination) || new FileInfo(destination).LinkTarget is not null) return false;
        try
        {
            // The second check narrows the window to the rename itself. Past it the target exists:
            // a plain Directory.Move onto an existing directory fails there, and on a file it fails
            // too unless the caller enforces overwrite, so no existing entry is ever replaced.
            // renameat2(RENAME_NOREPLACE): an entry that appeared meanwhile is refused by the kernel.
            return PackageMaterializer.TryRenameNoReplace(Path.GetFullPath(stagingDirectory), destination);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    // Every component from the root down to destination must be a plain directory: an existing
    // directory that is a link, or a key component that is a file, is refused. The root itself is
    // allowed to be reached through a link (the cache root is the caller's own anchor).
    private static bool IsPlainPath(string root, string destination)
    {
        var relative = Path.GetRelativePath(root, destination);
        var current = root;
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (new DirectoryInfo(current).LinkTarget is not null) return false;
            if (!Directory.Exists(current) && Path.Exists(current)) return false;
        }
        return true;
    }
}