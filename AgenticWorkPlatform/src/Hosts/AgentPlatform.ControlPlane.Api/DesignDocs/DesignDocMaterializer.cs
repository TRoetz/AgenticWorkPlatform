using System.Text;
using System.Text.Json;
using AgentPlatform.ControlPlane.Api.Auth;
using AgentPlatform.Evidence.Domain;
using AgentPlatform.Orchestration.Durable;
using AgentPlatform.WorkManagement.Domain;
using Microsoft.Extensions.Options;

namespace AgentPlatform.ControlPlane.Api.DesignDocs;

/// <summary>A single markdown design document produced by a design agent.</summary>
/// <param name="Path">File name (or page title slug) within the docs folder.</param>
/// <param name="Title">Human-readable page title.</param>
/// <param name="Content">The full markdown body.</param>
public sealed record DesignDoc(string Path, string Title, string Content);

/// <summary>
/// Writes the markdown design documents that the design agents (solution-architect,
/// software-architect, lead-ui-designer) produce during a project run out of the run's
/// deliverables: into a docs folder under the platform data directory (standalone), or into
/// Windshift pages when a workspace target is configured. Best-effort - a materialisation
/// failure is logged and never fails the run that produced the documents.
/// </summary>
public sealed class DesignDocMaterializer
{
    private static readonly Action<ILogger, string, Exception?> LogDocsReadFailed = LoggerMessage.Define<string>(
        LogLevel.Warning, new EventId(1, "DesignDocsReadFailed"),
        "Design docs for package {Package} could not be read from the artifact store.");

    private static readonly Action<ILogger, string, string, Exception?> LogDocMaterialized = LoggerMessage.Define<string, string>(
        LogLevel.Information, new EventId(2, "DesignDocMaterialized"),
        "Materialised design doc {Doc} for package {Package}.");

    private static readonly Action<ILogger, string, string, Exception?> LogDocMaterializeFailed = LoggerMessage.Define<string, string>(
        LogLevel.Warning, new EventId(3, "DesignDocMaterializeFailed"),
        "Design doc {Doc} for package {Package} could not be materialised.");

    private readonly IArtifactStore _artifacts;
    private readonly WindshiftPagesClient _pages;
    private readonly IConfiguration _config;
    private readonly IOptions<WorkloadAuthzGrantOptions> _wagOptions;
    private readonly ILogger<DesignDocMaterializer> _logger;
    private readonly string _docsRoot;

    public DesignDocMaterializer(
        IArtifactStore artifacts,
        WindshiftPagesClient pages,
        IConfiguration config,
        IOptions<WorkloadAuthzGrantOptions> wagOptions,
        IHostEnvironment environment,
        ILogger<DesignDocMaterializer> logger)
    {
        _artifacts = artifacts;
        _pages = pages;
        _config = config;
        _wagOptions = wagOptions;
        _logger = logger;
        _docsRoot = config["DesignDocs:Root"] is { Length: > 0 } root
            ? root
            : Path.Combine(environment.ContentRootPath, "App_Data", "docs");
    }

    /// <summary>Materialises every design agent's documents from a completed project run.</summary>
    public async Task MaterializeProjectDocsAsync(Project project, RunSummary summary, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (summary.Manifest is null)
        {
            return;
        }

        var designPackages = project.Plan.Packages.Where(p => DesignProfiles.IsDesign(p.AgentProfile)).ToList();
        if (designPackages.Count == 0)
        {
            return;
        }

        var windshift = ResolveWindshiftTarget();
        foreach (var package in designPackages)
        {
            var item = summary.Manifest.Items.FirstOrDefault(i =>
                string.Equals(i.Name, $"{package.Id}.json", StringComparison.OrdinalIgnoreCase));
            if (item is null)
            {
                continue;
            }

            List<DesignDoc> docs;
            try
            {
                var bytes = await _artifacts.GetAsync(item.Artifact, cancellationToken).ConfigureAwait(false);
                docs = bytes is null ? [] : ExtractDocs(bytes, package.Id);
            }
            catch (Exception ex)
            {
                LogDocsReadFailed(_logger, package.Id, ex);
                continue;
            }

            foreach (var doc in docs)
            {
                try
                {
                    if (windshift is { } target)
                    {
                        await _pages.UpsertPageAsync(target with { Profile = package.AgentProfile }, doc, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        WriteDocFile(doc, project.Name);
                    }

                    LogDocMaterialized(_logger, doc.Path, package.Id, null);
                }
                catch (Exception ex)
                {
                    LogDocMaterializeFailed(_logger, doc.Path, package.Id, ex);
                }
            }
        }
    }

    /// <summary>
    /// Resolves the Windshift pages target. Pages are used only when a workspace is explicitly
    /// configured and Windshift is reachable by credential - the service PAT (standalone path)
    /// or, while the Workload Authorization Grant flag is ON, the per-profile WAG-minted token;
    /// otherwise the docs folder (standalone) is the destination.
    /// </summary>
    private WindshiftPageTarget? ResolveWindshiftTarget()
    {
        var rawWorkspaceId = _config["DesignDocs:WindshiftWorkspaceId"];
        if (!int.TryParse(rawWorkspaceId, out var workspaceId) || workspaceId <= 0)
        {
            return null;
        }

        var baseUrl = _config["Identity:Windshift:BaseUrl"];
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return null;
        }

        if (_wagOptions.Value.Enabled)
        {
            // The broker mints a per-profile token; the shared service PAT is never consulted.
            return new WindshiftPageTarget(baseUrl, string.Empty, workspaceId);
        }

        var token = _config["Identity:Windshift:ServiceToken"];
        return string.IsNullOrWhiteSpace(token)
            ? null
            : new WindshiftPageTarget(baseUrl, token!, workspaceId);
    }

    private static List<DesignDoc> ExtractDocs(byte[] bytes, string packageId)
    {
        var docs = new List<DesignDoc>();
        using var parsed = JsonDocument.Parse(bytes);
        if (!parsed.RootElement.TryGetProperty("documents", out var documents) || documents.ValueKind != JsonValueKind.Array)
        {
            return docs;
        }

        var index = 0;
        foreach (var element in documents.EnumerateArray())
        {
            index++;
            if (!element.TryGetProperty("content", out var contentElement))
            {
                continue;
            }

            var content = contentElement.GetString();
            if (string.IsNullOrWhiteSpace(content))
            {
                continue;
            }

            var path = $"{packageId}-{index}.md";
            if (element.TryGetProperty("path", out var pathElement))
            {
                var supplied = pathElement.GetString();
                if (!string.IsNullOrWhiteSpace(supplied))
                {
                    path = supplied;
                }
            }

            var title = path;
            if (element.TryGetProperty("title", out var titleElement))
            {
                var suppliedTitle = titleElement.GetString();
                if (!string.IsNullOrWhiteSpace(suppliedTitle))
                {
                    title = suppliedTitle;
                }
            }

            docs.Add(new DesignDoc(SanitizeFileName(path), title, content));
        }

        return docs;
    }

    private void WriteDocFile(DesignDoc doc, string projectName)
    {
        var directory = Path.Combine(_docsRoot, Slug(projectName));
        Directory.CreateDirectory(directory);
        var directoryFull = Path.GetFullPath(directory);
        var fullPath = Path.GetFullPath(Path.Combine(directoryFull, doc.Path));
        if (!fullPath.StartsWith(directoryFull + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new ArgumentException($"Document path '{doc.Path}' escapes the docs folder.", nameof(doc));
        }

        File.WriteAllText(fullPath, doc.Content, Encoding.UTF8);
    }

    /// <summary>Strips directories and invalid file-name characters so an agent-supplied path cannot escape the docs folder.</summary>
    internal static string SanitizeFileName(string path)
    {
        var name = Path.GetFileName(path.Replace('\\', '/'));
        var cleaned = new string(name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '-').ToArray()).Trim('-');
        return cleaned.Length == 0 ? "design.md" : cleaned;
    }

    internal static string Slug(string name)
    {
        var cleaned = new string(name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '-').ToArray()).Trim('-');
        return cleaned.Length == 0 ? "project" : cleaned;
    }
}