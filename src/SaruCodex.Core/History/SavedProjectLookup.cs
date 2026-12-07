namespace SaruCodex.Core.History;

// A saved folder/name reference only. This does not establish a chat's current Codex membership.
internal sealed class SavedProjectLookup
{
    private sealed record Candidate(string? Id, string? Name, bool Ambiguous);
    private readonly Dictionary<string, Candidate> _roots = new(StringComparer.OrdinalIgnoreCase);

    public static SavedProjectLookup Read(NativeSqlite database, CancellationToken token)
    {
        var result = new SavedProjectLookup();
        try
        {
            var projects = database.Query("PRAGMA table_info(projects)", [], token)
                .Select(row => row[1]).ToHashSet(StringComparer.Ordinal);
            var roots = database.Query("PRAGMA table_info(project_roots)", [], token)
                .Select(row => row[1]).ToHashSet(StringComparer.Ordinal);
            if (!projects.Contains("id") || !projects.Contains("name")
                || !roots.Contains("project_id") || !roots.Contains("path")) return result;

            // Include orphan IDs so an unknown second project cannot make a shared root look unique.
            var rows = database.Query("SELECT r.project_id,p.name,r.path FROM project_roots r LEFT JOIN projects p ON p.id = r.project_id", [], token);
            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                string? path = NormalizeWindowsPath(row[2]);
                if (path is null) continue;
                var candidate = new Candidate(row[0], row[1], string.IsNullOrWhiteSpace(row[0]));
                if (result._roots.TryGetValue(path, out var previous))
                    candidate = previous with { Ambiguous = previous.Ambiguous || candidate.Ambiguous
                        || !string.Equals(previous.Id, candidate.Id, StringComparison.Ordinal)
                        || !string.Equals(previous.Name, candidate.Name, StringComparison.Ordinal) };
                result._roots[path] = candidate;
            }
            return result;
        }
        catch (IntegrationException)
        {
            // Optional schema may change between inspection and SELECT; history remains usable.
            return new SavedProjectLookup();
        }
    }

    public string? FindName(string? workingDirectory)
    {
        string? path = NormalizeWindowsPath(workingDirectory);
        if (path is null || !_roots.TryGetValue(path, out var candidate) || candidate.Ambiguous
            || string.IsNullOrWhiteSpace(candidate.Name)) return null;
        return candidate.Name;
    }

    private static string? NormalizeWindowsPath(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 32767) return null;
        string path = value.Replace('/', '\\');
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) path = @"\\" + path[8..];
        else if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
        if (path.Any(character => character < ' ' || character is '<' or '>' or '"' or '|' or '*' or '?')) return null;

        string root;
        string[] parts;
        if (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\')
        {
            root = path[..3];
            parts = path[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        }
        else if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var uncParts = path[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (uncParts.Length < 2 || !ValidSegment(uncParts[0]) || !ValidSegment(uncParts[1])) return null;
            root = @"\\" + uncParts[0] + "\\" + uncParts[1];
            parts = uncParts[2..];
        }
        else return null; // No relative paths, drive-relative paths, device names, or Unix-path guessing.

        var normalized = new List<string>();
        foreach (string part in parts)
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (normalized.Count == 0) return null;
                normalized.RemoveAt(normalized.Count - 1);
            }
            else
            {
                if (!ValidSegment(part)) return null;
                normalized.Add(part);
            }
        }
        return normalized.Count == 0 ? root : root.TrimEnd('\\') + "\\" + string.Join('\\', normalized);
    }

    private static bool ValidSegment(string segment)
    {
        if (segment is "." or ".." || segment.Length == 0 || segment.Contains(':')
            || segment.EndsWith(' ') || segment.EndsWith('.')) return false;
        string baseName = segment.Split('.')[0];
        if (baseName.Equals("CON", StringComparison.OrdinalIgnoreCase) || baseName.Equals("PRN", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("AUX", StringComparison.OrdinalIgnoreCase) || baseName.Equals("NUL", StringComparison.OrdinalIgnoreCase)) return false;
        return !(baseName.Length == 4 && baseName[3] is >= '1' and <= '9'
            && (baseName.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || baseName.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)));
    }
}
