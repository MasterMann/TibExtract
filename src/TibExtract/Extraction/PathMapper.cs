namespace TibExtract.Extraction;

/// <summary>
/// Maps a stored path such as `E:/Projects/App/a.txt` to a path below the output directory,
/// here `&lt;output&gt;\E\Projects\App\a.txt`. The drive letter becomes the first folder.
/// </summary>
internal sealed class PathMapper
{
    private readonly string _root;

    public PathMapper(string outputDirectory)
    {
        string full = Path.GetFullPath(outputDirectory);
        DisplayRoot = full;

        if (OperatingSystem.IsWindows() && !full.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            // The extended-length prefix lifts the 260 character limit and keeps names that end in a dot or space.
            full = full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
        }

        _root = Path.EndsInDirectorySeparator(full) ? full : full + Path.DirectorySeparatorChar;
    }

    /// <summary>Output directory as a plain full path, for messages and drive queries.</summary>
    public string DisplayRoot { get; }

    /// <summary>Builds the output path of a stored path.</summary>
    /// <param name="storedPath">Path as stored in the listing.</param>
    /// <param name="buffer">Scratch buffer, replaced by a larger one when needed.</param>
    /// <exception cref="InvalidDataException">The stored path holds a `.` or `..` component and could leave the output directory.</exception>
    public string Map(ReadOnlySpan<char> storedPath, ref char[] buffer)
    {
        int needed = _root.Length + storedPath.Length;

        if (buffer.Length < needed)
            buffer = new char[Math.Max(needed, buffer.Length * 2)];

        _root.CopyTo(buffer);
        int length = _root.Length;
        bool first = true;

        foreach (Range range in storedPath.Split('/'))
        {
            ReadOnlySpan<char> segment = storedPath[range];

            if (segment.IsEmpty)
                continue;

            if (segment is "." or "..")
                throw new InvalidDataException($"Stored path '{storedPath}' holds a relative component.");

            if (first && segment.Length == 2 && segment[1] == ':')
                segment = segment[..1];

            if (!first)
                buffer[length++] = Path.DirectorySeparatorChar;

            foreach (char c in segment)
                buffer[length++] = IsAllowed(c) ? c : '_';

            first = false;
        }

        return new string(buffer, 0, length);
    }

    private static bool IsAllowed(char c)
    {
        if (c < ' ')
            return false;

        return !OperatingSystem.IsWindows() || c is not ('\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|');
    }
}
