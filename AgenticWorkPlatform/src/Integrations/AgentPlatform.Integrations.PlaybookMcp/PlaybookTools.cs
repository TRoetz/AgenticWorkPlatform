using System.ComponentModel;
using ModelContextProtocol.Server;

namespace AgentPlatform.Integrations.PlaybookMcp;

/// <summary>
/// Read-only playbook tools. These are the governed entry points agents use to pull standards: search first, then
/// fetch the exact section. All four are registered in the platform tool registry as ReadInternal.
/// </summary>
[McpServerToolType]
public sealed class PlaybookTools(PlaybookLibrary library)
{
    [McpServerTool(Name = "playbook.list_volumes")]
    [Description("List the playbook volumes (standards domains) with their file counts. Use this to orient before searching: each volume covers one engineering domain (data, platform, integration, DevSecOps, AI, delivery, GIS and so on).")]
    public IReadOnlyList<PlaybookVolume> ListVolumes() => library.ListVolumes();

    [McpServerTool(Name = "playbook.search")]
    [Description("Search the playbook for a topic (for example 'testing strategy', 'key vault', 'API versioning'). Returns matching sections ranked by relevance, each with its file path and section number. Always search before fetching: results tell you exactly which file and section to read.")]
    public IReadOnlyList<PlaybookSearchHit> Search(
        [Description("Space-separated search terms matched case-insensitively against playbook content and headings.")] string query,
        [Description("Maximum number of results (1-50). Defaults to 10.")] int limit = 10) =>
        library.Search(query, limit);

    [McpServerTool(Name = "playbook.get_file")]
    [Description("Return the full markdown content of one playbook file by its package-relative path (as returned by playbook.search). Prefer playbook.get_section for large files unless you need the whole document. Paths are exact; wildcards and globs are not supported.")]
    public string GetFile(
        [Description("Package-relative file path, e.g. 'Volume 6 - DevSecOps Standards/7. Testing Standards.md'.")] string path)
    {
        try
        {
            return library.GetFile(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or ArgumentException or InvalidOperationException)
        {
            return NotFoundMessage(library, path, ex.Message);
        }
    }

    [McpServerTool(Name = "playbook.get_section")]
    [Description("Extract one numbered section from a playbook file (for example section '7.2' of the testing standards). The section runs until the next heading of equal or higher level. Use this to cite exact standard text in claims and evidence. Paths are exact; wildcards and globs are not supported.")]
    public string GetSection(
        [Description("Package-relative file path, e.g. 'Volume 6 - DevSecOps Standards/7. Testing Standards.md'.")] string path,
        [Description("Heading number ('7.2') or a case-insensitive title substring.")] string section)
    {
        try
        {
            return library.GetSection(path, section);
        }
        catch (Exception ex) when (ex is FileNotFoundException or ArgumentException or InvalidOperationException)
        {
            return NotFoundMessage(library, path, $"Section '{section}' could not be resolved. {ex.Message}");
        }
    }

    /// <summary>
    /// Clean not-found guidance instead of an exception trace: exact paths only, plus the closest matches
    /// salvaged from the terms in the bad path so the agent can retry productively instead of flailing.
    /// </summary>
    private static string NotFoundMessage(PlaybookLibrary library, string path, string reason)
    {
        var terms = path.Split('/', '\\', ' ', ',', ';')
            .Select(token => new string(token.Where(c => c is not ('*' or '?')).ToArray()))
            .Where(token => token.Length >= 3 && !token.All(char.IsDigit))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        IReadOnlyList<PlaybookSearchHit> hits = [];
        if (terms.Length > 0)
        {
            try
            {
                hits = library.Search(string.Join(' ', terms), 3);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                hits = [];
            }
        }

        var builder = new System.Text.StringBuilder();
        builder.Append("Playbook file not found: '").Append(path).Append("'. Paths are exact package-relative markdown paths; wildcards and globs are not supported. ");
        builder.Append(reason.Trim()).Append(' ');
        if (hits.Count > 0)
        {
            builder.Append("Closest matches - call playbook.get_file with one of these exact paths:");
            foreach (var hit in hits)
            {
                var section = hit.SectionNumber is null ? string.Empty : $" section {hit.SectionNumber}";
                builder.Append(" '").Append(hit.Path).Append('\'').Append(section).Append(" \"").Append(hit.SectionTitle).Append("\";");
            }
        }
        else
        {
            builder.Append("Run playbook.list_volumes for the volume list, or playbook.search with topic terms.");
        }

        return builder.ToString();
    }
}
