namespace Leaflet.Core.Files;

/// <summary>What dropping or pasting files into a folder does.</summary>
public enum FileAction
{
    None,
    Copy,
    Move,
}

/// <summary>The rules of copying and moving files the way Explorer does, without the UI.</summary>
public static class FileRules
{
    /// <summary>
    /// What a drag of <paramref name="sources"/> dropped on <paramref name="target"/> does, as in Explorer:
    /// Shift moves, Ctrl copies, and otherwise files move within a drive and are copied to another one.
    /// Nothing happens when a folder would go into itself, or when files would move to where they are.
    /// </summary>
    public static FileAction DropAction(IReadOnlyList<string> sources, string target, bool ctrl, bool shift)
    {
        if (sources.Count == 0 || IntoItself(sources, target)) return FileAction.None;
        var action = shift && !ctrl ? FileAction.Move
            : ctrl ? FileAction.Copy
            : sources.All(s => SameRoot(s, target)) ? FileAction.Move : FileAction.Copy;
        if (action == FileAction.Move && sources.All(s => IsIn(s, target))) return FileAction.None;
        return action;
    }

    /// <summary>Whether some source is <paramref name="target"/> or a folder above it.</summary>
    public static bool IntoItself(IReadOnlyList<string> sources, string target) =>
        sources.Any(s => IsSameOrUnder(target, s));

    /// <summary>Whether <paramref name="path"/> is directly in <paramref name="folder"/>.</summary>
    public static bool IsIn(string path, string folder) =>
        Path.GetDirectoryName(path.TrimEnd('\\')) is { } parent && Same(parent, folder);

    /// <summary>
    /// Where <paramref name="path"/> is after <paramref name="from"/> became <paramref name="to"/>
    /// (a move or a rename): the same path under the new place, or null when the path is not under it.
    /// </summary>
    public static string? Relocate(string path, string from, string to)
    {
        if (Same(path, from)) return to;
        var prefix = from.TrimEnd('\\') + "\\";
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? to.TrimEnd('\\') + "\\" + path[prefix.Length..] : null;
    }

    /// <summary>"新しいフォルダー", or with " (2)", " (3)"… the first name not taken.</summary>
    public static string UniqueName(string baseName, Func<string, bool> taken)
    {
        if (!taken(baseName)) return baseName;
        for (var i = 2; ; i++)
        {
            var name = $"{baseName} ({i})";
            if (!taken(name)) return name;
        }
    }

    /// <summary>Why <paramref name="name"/> cannot be a file or folder name, or null when it can.</summary>
    public static string? NameProblem(string name)
    {
        if (name.Trim().Length == 0) return "名前を入れてください。";
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return "名前に次の文字は使えません: \\ / : * ? \" < > |";
        if (name.Trim() is "." or "..") return "その名前は使えません。";
        if (name.EndsWith('.') || name.EndsWith(' ')) return "名前の最後に . や空白は使えません。";
        var stem = name.Split('.')[0].Trim().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsAsciiDigit(stem[3])))
        {
            return "その名前は Windows で予約されています。";
        }
        return null;
    }

    private static bool SameRoot(string a, string b) =>
        string.Equals(Path.GetPathRoot(a)?.TrimEnd('\\'), Path.GetPathRoot(b)?.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    internal static bool Same(string a, string b) =>
        string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    internal static bool IsSameOrUnder(string path, string folder) =>
        Same(path, folder) || path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
}
