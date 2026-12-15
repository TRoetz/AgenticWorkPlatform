using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentPlatform.Integrations.PlaybookMcp;

/// <summary>A section of a playbook file, located by heading number or title.</summary>
public sealed record PlaybookSection(string Path, string? Number, string Title, int Level, string Text);

/// <summary>A search result: the matching section (or whole file when unsectioned) plus a snippet around the first hit.</summary>
public sealed record PlaybookSearchHit(string Path, string FileTitle, string? SectionNumber, string? SectionTitle, string Snippet);

/// <summary>A volume group from the playbook manifest.</summary>
public sealed record PlaybookVolume(string Name, int FileCount);

/// <summary>
/// In-memory view of a genericised playbook package: manifest metadata, file contents and a per-file heading index.
/// Read-only by construction; every path is resolved inside the package root with traversal rejected.
/// </summary>
public sealed partial class PlaybookLibrary
{
    // Numbered markdown headings ("## 6.13 Content Review Dates", "# 9. Naming Standards"); depth is unbounded on purpose.
    [GeneratedRegex(@"^(#{1,6})\s+(?:(\d+(?:\.\d+)*)\.?\s+)?(.+?)\s*$")]
    private static partial Regex HeadingRegex();

    private readonly Dictionary<string, string> _files;
    private readonly Dictionary<string, List<PlaybookSection>> _sections;
    private readonly Dictionary<string, string> _fileTitles;
    private readonly IReadOnlyList<PlaybookVolume> _volumes;

    private PlaybookLibrary(
        string root,
        Dictionary<string, string> files,
        Dictionary<string, List<PlaybookSection>> sections,
        Dictionary<string, string> fileTitles,
        IReadOnlyList<PlaybookVolume> volumes)
    {
        Root = root;
        _files = files;
        _sections = sections;
        _fileTitles = fileTitles;
        _volumes = volumes;
    }

    /// <summary>Absolute path of the package root.</summary>
    public string Root { get; }

    public static PlaybookLibrary Load(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        var fullRoot = Path.GetFullPath(root);
        if (!Directory.Exists(fullRoot))
        {
            throw new DirectoryNotFoundException($"Playbook root not found: {fullRoot}");
        }

        var manifestPath = Path.Combine(fullRoot, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            throw new InvalidDataException($"Not a playbook package (no manifest.json): {fullRoot}");
        }

        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(fullRoot, "*.md", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(fullRoot, file).Replace('\\', '/');
            files[relative] = File.ReadAllText(file);
        }

        if (files.Count == 0)
        {
            throw new InvalidDataException($"Playbook package contains no markdown files: {fullRoot}");
        }

        var manifestText = File.ReadAllText(manifestPath);
        return new PlaybookLibrary(fullRoot, files, BuildSections(files), ParseFileTitles(manifestText), ParseVolumes(manifestText));
    }

    /// <summary>Volume groups with their file counts, in manifest order.</summary>
    public IReadOnlyList<PlaybookVolume> ListVolumes() => _volumes;

    /// <summary>Full markdown content of one file, addressed by package-relative path.</summary>
    public string GetFile(string path)
    {
        var relative = ResolveRelative(path);
        return _files.TryGetValue(relative, out var content)
            ? content
            : throw new FileNotFoundException($"Playbook file not found: {relative}. Use playbook.search to locate files.");
    }

    /// <summary>
    /// Extracts one section. <paramref name="section"/> matches a heading number exactly ("7.2"), or a heading title
    /// by case-insensitive substring when it is not a number. The section runs until the next heading of equal or
    /// higher level; unnumbered files fall back to whole-file retrieval.
    /// </summary>
    public string GetSection(string path, string section)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(section);
        var relative = ResolveRelative(path);
        if (!_files.ContainsKey(relative))
        {
            throw new FileNotFoundException($"Playbook file not found: {relative}. Use playbook.search to locate files.");
        }

        var trimmed = section.Trim();
        var isNumber = trimmed.All(c => char.IsDigit(c) || c == '.');
        var match = (_sections.TryGetValue(relative, out var sections) ? sections : [])
            .FirstOrDefault(s => isNumber
                ? string.Equals(s.Number, trimmed, StringComparison.Ordinal)
                : s.Title.Contains(trimmed, StringComparison.OrdinalIgnoreCase));
        return match?.Text ?? throw new ArgumentException(
            $"No section matching '{section}' in {relative}. Section numbers come from the file's numbered headings.", nameof(section));
    }

    /// <summary>Case-insensitive search across file contents and headings; section hits rank above whole-file hits.</summary>
    public IReadOnlyList<PlaybookSearchHit> Search(string query, int limit = 10)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        if (limit is <= 0 or > 50)
        {
            limit = 10;
        }

        var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => t.ToLowerInvariant())
            .Distinct()
            .ToList();
        if (terms.Count == 0)
        {
            return [];
        }

        var hits = new List<(int Score, PlaybookSearchHit Hit)>();
        foreach (var (path, content) in _files)
        {
            var lower = content.ToLowerInvariant();
            var fileTitle = _fileTitles.GetValueOrDefault(path, Path.GetFileName(path));
            if (terms.All(t => lower.Contains(t, StringComparison.Ordinal)))
            {
                var titleBonus = terms.All(t => fileTitle.Contains(t, StringComparison.OrdinalIgnoreCase)) ? 5 : 0;
                hits.Add((Math.Min(CountOccurrences(lower, terms), 30) + titleBonus,
                    new PlaybookSearchHit(path, fileTitle, null, null, Snippet(content.Split('\n'), terms))));
            }

            foreach (var section in _sections.GetValueOrDefault(path) ?? [])
            {
                var sectionLower = section.Text.ToLowerInvariant();
                if (!terms.All(t => sectionLower.Contains(t, StringComparison.Ordinal)))
                {
                    continue;
                }

                var titleBonus = terms.All(t => section.Title.Contains(t, StringComparison.OrdinalIgnoreCase)) ? 10 : 0;
                hits.Add((100 + titleBonus + Math.Min(CountOccurrences(sectionLower, terms), 20),
                    new PlaybookSearchHit(path, fileTitle, section.Number, section.Title, Snippet(section.Text.Split('\n'), terms))));
            }
        }

        return [.. hits
            .OrderByDescending(h => h.Score)
            .ThenBy(h => h.Hit.Path, StringComparer.Ordinal)
            .ThenBy(h => h.Hit.SectionNumber ?? string.Empty, StringComparer.Ordinal)
            .Select(h => h.Hit)
            .Take(limit)];
    }

    private static Dictionary<string, List<PlaybookSection>> BuildSections(Dictionary<string, string> files)
    {
        var result = new Dictionary<string, List<PlaybookSection>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, content) in files)
        {
            var lines = content.Split('\n');
            var headings = new List<(int Level, string? Number, string Title, int Start)>();
            for (var i = 0; i < lines.Length; i++)
            {
                if (HeadingRegex().Match(lines[i].TrimEnd('\r')) is { Success: true } m)
                {
                    headings.Add((m.Groups[1].Value.Length, NullIfEmpty(m.Groups[2].Value), m.Groups[3].Value.Trim(), i + 1));
                }
            }

            var sections = new List<PlaybookSection>(headings.Count);
            for (var h = 0; h < headings.Count; h++)
            {
                // A section ends at the next heading of equal or higher level; subsections nest deeper and stay inside.
                var end = lines.Length + 1;
                for (var j = h + 1; j < headings.Count; j++)
                {
                    if (headings[j].Level <= headings[h].Level)
                    {
                        end = headings[j].Start;
                        break;
                    }
                }

                var text = string.Join('\n', lines[(headings[h].Start - 1)..Math.Min(end - 1, lines.Length)]);
                sections.Add(new PlaybookSection(path, headings[h].Number, headings[h].Title, headings[h].Level, text.TrimEnd() + "\n"));
            }

            if (sections.Count > 0)
            {
                result[path] = sections;
            }
        }

        return result;
    }

    private static Dictionary<string, string> ParseFileTitles(string manifestText)
    {
        var titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in EnumerateManifestGroups(manifestText))
        {
            if (!group.TryGetProperty("files", out var groupFiles) || groupFiles.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var file in groupFiles.EnumerateArray())
            {
                var path = file.TryGetProperty("path", out var p) ? p.GetString() : null;
                var title = file.TryGetProperty("title", out var t) ? t.GetString() : null;
                if (path is not null && title is not null)
                {
                    titles[path.Replace('\\', '/')] = title;
                }
            }
        }

        return titles;
    }

    private static List<PlaybookVolume> ParseVolumes(string manifestText)
    {
        var volumes = new List<PlaybookVolume>();
        foreach (var group in EnumerateManifestGroups(manifestText))
        {
            var name = group.TryGetProperty("name", out var n) ? n.GetString() : null;
            var count = group.TryGetProperty("files", out var f) && f.ValueKind == JsonValueKind.Array ? f.GetArrayLength() : 0;
            if (name is not null)
            {
                volumes.Add(new PlaybookVolume(name, count));
            }
        }

        return volumes;
    }

    /// <summary>Manifest groups, or empty when the manifest is missing or malformed: metadata must never take the server down.</summary>
    private static List<JsonElement> EnumerateManifestGroups(string manifestText)
    {
        var groups = new List<JsonElement>();
        try
        {
            using var manifest = JsonDocument.Parse(manifestText);
            if (manifest.RootElement.TryGetProperty("groups", out var parsed) && parsed.ValueKind == JsonValueKind.Array)
            {
                foreach (var group in parsed.EnumerateArray())
                {
                    groups.Add(group.Clone());
                }
            }
        }
        catch (JsonException)
        {
            // Degrade to no metadata rather than failing the whole load.
        }

        return groups;
    }

    private static int CountOccurrences(string haystack, List<string> terms) =>
        terms.Sum(t => CountOccurrences(haystack, t));

    private static int CountOccurrences(string haystack, string term)
    {
        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(term, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += term.Length;
        }

        return count;
    }

    private static string Snippet(string[] lines, List<string> terms)
    {
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            if (terms.All(t => trimmed.Contains(t, StringComparison.OrdinalIgnoreCase)))
            {
                return Truncate(trimmed);
            }
        }

        return Truncate(lines.FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? string.Empty);
    }

    private static string Truncate(string value) => value.Length <= 240 ? value : value[..237] + "...";

    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;

    /// <summary>Resolves an agent-supplied path to a canonical package-relative key; traversal and rooted paths are rejected.</summary>
    internal string ResolveRelative(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var normalized = path.Trim().Replace('\\', '/').TrimStart('/');
        if (normalized.Length == 0 || normalized.Split('/').Any(segment => segment is "." or "..") || normalized.Contains(':'))
        {
            throw new ArgumentException($"Invalid playbook path: '{path}'. Paths are relative to the package root.", nameof(path));
        }

        var candidate = Path.GetFullPath(Path.Combine(Root, normalized.Replace('/', Path.DirectorySeparatorChar)));
        var rootWithSeparator = Root.EndsWith(Path.DirectorySeparatorChar) ? Root : Root + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(rootWithSeparator, StringComparison.Ordinal))
        {
            throw new ArgumentException($"Invalid playbook path: '{path}'. Paths must stay inside the package root.", nameof(path));
        }

        return normalized;
    }
}
