namespace Haby.Developer;

internal static class DeveloperPaths
{
    internal static StringComparer Comparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static string Relative(string root, string relative, bool allowRoot = false)
    {
        if (allowRoot && relative == ".") return root;
        if (relative.Length is < 1 or > 4096 || Path.IsPathRooted(relative) || relative.Any(char.IsControl)) throw Invalid();
        var segments = relative.Replace('\\', '/').Split('/');
        if (segments.Any(InvalidSegment)) throw Invalid();
        var full = Path.GetFullPath(Path.Combine(root, Path.Combine(segments)));
        if (!Within(root, full) || Comparer.Equals(root, full)) throw Invalid();
        return full;
    }

    internal static bool Within(string root, string path) =>
        Comparer.Equals(root, path) || path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, Comparison);

    internal static string RepositoryPath(string root, string full) => Path.GetRelativePath(root, full).Replace(Path.DirectorySeparatorChar, '/');

    internal static void Validate(string path, bool directory, bool allowMissingFile = false)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full)!;
        var current = root;
        var segments = full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < segments.Length; index++)
        {
            if (InvalidSegment(segments[index])) throw Invalid();
            var parent = current;
            current = Path.Combine(current, segments[index]);
            var last = index == segments.Length - 1;
            var requiredDirectory = !last || directory;
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (FileNotFoundException) when (last && !directory && allowMissingFile) { return; }
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                ((attributes & FileAttributes.Directory) != 0) != requiredDirectory) throw Invalid();
            // Windows resolves case and 8.3 aliases that are not the actual directory entry.
            if (OperatingSystem.IsWindows() && !Directory.EnumerateFileSystemEntries(parent, segments[index])
                .Any(entry => Path.GetFileName(entry).Equals(segments[index], StringComparison.Ordinal))) throw Invalid();
        }
    }

    private static bool InvalidSegment(string value) =>
        value.Length == 0 || value is "." or ".." || value.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
        value.EndsWith(' ') || value.EndsWith('.') || value.IndexOfAny([':', '"', '<', '>', '|', '?', '*']) >= 0 ||
        value.Any(char.IsControl) || (OperatingSystem.IsWindows() && ReservedDevice(value));

    private static bool ReservedDevice(string value)
    {
        var stem = value.Split('.', 2)[0].ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
            "0123456789¹²³".Contains(stem[3], StringComparison.Ordinal);
    }

    private static InvalidDataException Invalid() => new("Invalid destination path or filesystem alias.");
}
