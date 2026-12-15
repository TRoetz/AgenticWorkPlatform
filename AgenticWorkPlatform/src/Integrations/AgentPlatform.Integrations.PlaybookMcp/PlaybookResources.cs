using ModelContextProtocol.Server;

namespace AgentPlatform.Integrations.PlaybookMcp;

/// <summary>
/// Playbook package metadata as MCP resources: the generated table of contents and the machine-readable manifest.
/// Individual standard files are pulled through the playbook tools (search → get_section/get_file).
/// </summary>
[McpServerResourceType]
public sealed class PlaybookResources(PlaybookLibrary library)
{
    [McpServerResource(UriTemplate = "playbook://index", Name = "Playbook index", MimeType = "text/markdown")]
    public string Index() => ReadPackageFile("INDEX.md");

    [McpServerResource(UriTemplate = "playbook://manifest", Name = "Playbook manifest (JSON)", MimeType = "application/json")]
    public string Manifest() => ReadPackageFile("manifest.json");

    private string ReadPackageFile(string name)
    {
        var path = Path.Combine(library.Root, name);
        return File.Exists(path)
            ? File.ReadAllText(path)
            : throw new FileNotFoundException($"Playbook package file not found: {name}");
    }
}
