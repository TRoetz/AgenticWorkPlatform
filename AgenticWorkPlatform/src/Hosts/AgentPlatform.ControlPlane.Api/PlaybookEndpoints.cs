using System.Text.Json;

/// <summary>Resolved playbook package location for the process; null when no package is configured or discoverable.</summary>
internal sealed record PlaybookPackage(string? Root);

/// <summary>
/// Read and edit surface for the playbook package on disk. The MCP server keeps its own in-memory snapshot and
/// reloads on change, so writes here reach agents without a restart.
/// </summary>
internal static class PlaybookEndpoints
{
    private static readonly JsonSerializerOptions ManifestJson = new(JsonSerializerDefaults.Web);

    internal static void Map(RouteGroupBuilder api)
    {
        var group = api.MapGroup("/playbook");
        group.MapGet("", (HttpContext http, PlaybookPackage package) => ListAsync(http, package));
        group.MapGet("/file", (HttpContext http, PlaybookPackage package, string path) => GetFileAsync(http, package, path));
        group.MapPut("/file", (HttpContext http, PlaybookPackage package, UpsertPlaybookFileRequest? body) => SaveFileAsync(http, package, body, create: false));
        group.MapPost("/file", (HttpContext http, PlaybookPackage package, UpsertPlaybookFileRequest? body) => SaveFileAsync(http, package, body, create: true));
    }
    internal sealed record UpsertPlaybookFileRequest(string Path, string Content);

    internal sealed record PlaybookFileEntry(string Path, string Title, long Bytes);

    internal sealed record PlaybookVolumeEntry(string Name, IReadOnlyList<PlaybookFileEntry> Files);

    internal static IResult ListAsync(HttpContext http, PlaybookPackage package)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        if (package.Root is null)
        {
            return Results.Ok(new { root = (string?)null, volumes = Array.Empty<PlaybookVolumeEntry>() });
        }

        var volumes = ReadVolumes(package.Root);
        return Results.Ok(new { root = package.Root, volumes });
    }

    internal static IResult GetFileAsync(HttpContext http, PlaybookPackage package, string path)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        if (package.Root is null)
        {
            return Problem(package.Root);
        }

        var relative = Normalize(package.Root, path);
        if (relative is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "ValidationError",
                detail: "path must be a package-relative markdown path without traversal.");
        }

        var full = Path.Combine(package.Root, relative.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(full))
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "NotFound", detail: $"Playbook file not found: {relative}.");
        }

        return Results.Ok(new { path = relative, title = TitleFor(package.Root, relative), content = File.ReadAllText(full) });
    }

    internal static IResult SaveFileAsync(HttpContext http, PlaybookPackage package, UpsertPlaybookFileRequest? body, bool create)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "ProjectManager"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (package.Root is null)
        {
            return Problem(package.Root);
        }

        var relative = Normalize(package.Root, body?.Path);
        if (relative is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "ValidationError",
                detail: "path must be a package-relative markdown path (for example 'Volume 2 - Application Engineering/3. New Standard.md') without traversal.");
        }

        var content = body?.Content;
        if (content is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "ValidationError", detail: "content is required.");
        }

        var full = Path.Combine(package.Root, relative.Replace('/', Path.DirectorySeparatorChar));
        if (create && File.Exists(full))
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Conflict",
                detail: $"Playbook file already exists: {relative}. Use PUT to overwrite.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return Results.Ok(new { path = relative, bytes = new FileInfo(full).Length });
    }

    private static IResult Problem(string? root) =>
        Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "PlaybookNotConfigured",
            detail: "No playbook package is configured; set Playbook:Root or place playbook/manifest.json above the host directory.");

    /// <summary>Manifest groups with on-disk sizes; files listed in the manifest but missing on disk report zero bytes.</summary>
    private static List<PlaybookVolumeEntry> ReadVolumes(string root)
    {
        var volumes = new List<PlaybookVolumeEntry>();
        var manifestPath = Path.Combine(root, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            return volumes;
        }

        using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
        if (!manifest.RootElement.TryGetProperty("groups", out var groups) || groups.ValueKind != JsonValueKind.Array)
        {
            return volumes;
        }

        foreach (var group in groups.EnumerateArray())
        {
            var name = group.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
            var files = new List<PlaybookFileEntry>();
            if (group.TryGetProperty("files", out var groupFiles) && groupFiles.ValueKind == JsonValueKind.Array)
            {
                foreach (var file in groupFiles.EnumerateArray())
                {
                    var path = file.TryGetProperty("path", out var p) ? p.GetString() ?? string.Empty : string.Empty;
                    var title = file.TryGetProperty("title", out var t) ? t.GetString() : null;
                    var full = Path.Combine(root, path.Replace('\\', '/').Replace('/', Path.DirectorySeparatorChar));
                    files.Add(new PlaybookFileEntry(path.Replace('\\', '/'), title ?? Path.GetFileNameWithoutExtension(path),
                        File.Exists(full) ? new FileInfo(full).Length : 0));
                }
            }

            volumes.Add(new PlaybookVolumeEntry(name, files));
        }

        return volumes;
    }

    private static string? TitleFor(string root, string relative)
    {
        foreach (var volume in ReadVolumes(root))
        {
            var match = volume.Files.FirstOrDefault(f => string.Equals(f.Path, relative, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match.Title;
            }
        }

        return null;
    }

    /// <summary>Rejects rooted paths, traversal, drives, and non-markdown files; returns the normalized package-relative path.</summary>
    private static string? Normalize(string root, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var normalized = path.Trim().Replace('\\', '/').TrimStart('/');
        if (normalized.Length == 0
            || !normalized.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains(':')
            || normalized.Split('/').Any(segment => segment is "." or ".."))
        {
            return null;
        }

        var candidate = Path.GetFullPath(Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar)));
        var rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return candidate.StartsWith(rootWithSeparator, StringComparison.Ordinal) ? normalized : null;
    }
}