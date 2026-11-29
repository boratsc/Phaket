using Phaket.Core.Omrl;

namespace Phaket.Core.Execution;

// PAK-146 review, links: a symlink makes a tree promise something about a file it does not own
// — its bytes, a named build, or "nothing of the user is here". Every cache and package tree
// writer therefore refuses a link instead of reading, copying or deleting through it.
//
// Measured on .NET 10 / Linux: Directory.GetFiles(recursive) does NOT descend a directory link,
// yet it does list the link itself as a file, and a read through it follows the target. A
// recursive delete removes a link itself and never its target. The readings that follow from that:
// the link has to be refused while the tree is a list (Files), and a tree whose name is a link
// is never created under, copied into or deleted through (PackageMaterializer, VanillaTree).
internal static class BareTree
{
    // True when path is a link: a file link, a directory link, or a dangling one.
    // Path.Exists sees a link whose target is absent (LinkTarget reports null for a path that
    // does not exist at all, so it cannot be asked on its own), and both readers are asked
    // because a link to a directory is NOT reported by FileInfo on every platform (.NET 10
    // Linux: FileInfo("dirlink").LinkTarget is null while DirectoryInfo reports it).
    internal static bool IsLink(string path)
    {
        if (!Path.Exists(path)) return false;
        try { if (new DirectoryInfo(path).LinkTarget is not null) return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
        try { return new FileInfo(path).LinkTarget is not null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    // True when no component of path, from the root down, is a link. A rename (Directory.Move,
    // measured on .NET 10 / Linux) lands the tree INSIDE whatever directory its destination names,
    // following a link in the middle of that path while reporting success - so every directory this
    // code writes into is proven plain first. The root itself and a missing component end the walk:
    // nothing below them exists yet.
    internal static bool IsPlainPath(string path)
    {
        var full = Path.GetFullPath(path);
        var current = Path.GetPathRoot(full) ?? "";
        if (current.Length == 0 || IsLink(current)) return false;
        foreach (var segment in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (IsLink(current)) return false;
            if (!Path.Exists(current)) return true;
        }
        return true;
    }

    // Every file of a content tree, refusing links: a link is not game content, and a consumer
    // that copies, hashes or measures these files would either follow it out of the tree or
    // reach an absent target. The entries are collected (not enumerated lazily) so a refusal
    // happens before any consumer sees a single path, and both listings are checked: a link is
    // a file OR a directory entry depending on the target it points at.
    internal static List<string> Files(string directory, string code, string subject)
    {
        var files = Directory.GetFiles(directory, "*", SearchOption.AllDirectories).ToList();
        foreach (var entry in files.Concat(Directory.GetDirectories(directory, "*", SearchOption.AllDirectories)))
            if (IsLink(entry)) throw Refused(code, subject, entry);
        return files;
    }

    // Copy out of a tree into a directory this code created: a file link in between would copy
    // the link's target under a plain name, which is exactly the out-of-tree read to refuse.
    internal static void CopyFile(string source, string destination, string code, string subject)
    {
        if (IsLink(source)) throw Refused(code, subject, source);
        PackageMaterializer.CopyOne(source, destination);
    }

    internal static PhaketException Refused(string code, string subject, string path) =>
        new(code, ("artifact", subject), ("path", path));

    // A package tree: links are refused for the same reason (a link shipped inside a package
    // would be read out of it by a later comparison or copy).
    internal static List<string> PackageFiles(string source) =>
        Files(source, ErrorCodes.ArtifactMissing, source)
            .Where(f => Path.GetFileName(f) is not (VanillaCache.MarkerFileName or VanillaCache.HashFileName))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();
}