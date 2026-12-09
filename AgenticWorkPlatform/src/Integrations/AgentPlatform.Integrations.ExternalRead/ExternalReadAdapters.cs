using System.Net.Http.Headers;
using System.Text.Json;
using AgentPlatform.ToolGateway;

namespace AgentPlatform.Integrations.ExternalRead;

public interface IExternalAccessTokenProvider
{
    ValueTask<string> GetTokenAsync(CancellationToken cancellationToken);
}

public sealed class StaticExternalAccessTokenProvider(string accessToken) : IExternalAccessTokenProvider
{
    private readonly string _accessToken = string.IsNullOrWhiteSpace(accessToken)
        ? throw new ArgumentException("Access token is required.", nameof(accessToken))
        : accessToken;

    public ValueTask<string> GetTokenAsync(CancellationToken cancellationToken) => ValueTask.FromResult(_accessToken);
}

/// <summary>Shared, read-only HTTP transport; each service client owns a fixed base address and token source.</summary>
public abstract class ExternalReadAdapter(HttpClient httpClient, IExternalAccessTokenProvider tokenProvider)
{
    private readonly HttpClient _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    private readonly IExternalAccessTokenProvider _tokenProvider = tokenProvider ?? throw new ArgumentNullException(nameof(tokenProvider));

    protected async Task<JsonDocument> GetAsync(string relativePath, CancellationToken cancellationToken)
    {
        var token = await _tokenProvider.GetTokenAsync(cancellationToken).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, relativePath);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"External read request failed with {(int)response.StatusCode}.", null, response.StatusCode);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    protected static string Segment(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        if (value.Contains('/') || value.Contains('\\') || value.Contains('?') || value.Contains('#') ||
            value is "." or "..")
        {
            throw new ArgumentException("Expected a single path segment.", parameterName);
        }

        return Uri.EscapeDataString(value);
    }

}

public sealed class GitHubReadAdapter(HttpClient httpClient, IExternalAccessTokenProvider tokenProvider)
    : ExternalReadAdapter(httpClient, tokenProvider)
{
    public async Task<JsonDocument> GetRepositoryAsync(string owner, string repository, CancellationToken cancellationToken)
    {
        var path = $"repos/{Segment(owner, nameof(owner))}/{Segment(repository, nameof(repository))}";
        return await GetAsync(path, cancellationToken).ConfigureAwait(false);
    }

    public async Task<JsonDocument> GetPullRequestAsync(string owner, string repository, int number, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(number);

        var path = $"repos/{Segment(owner, nameof(owner))}/{Segment(repository, nameof(repository))}/pulls/{number}";
        return await GetAsync(path, cancellationToken).ConfigureAwait(false);
    }
}

public sealed class AzureDevOpsReadAdapter(HttpClient httpClient, IExternalAccessTokenProvider tokenProvider)
    : ExternalReadAdapter(httpClient, tokenProvider)
{
    public Task<JsonDocument> GetProjectsAsync(string organization, CancellationToken cancellationToken) =>
        GetAsync($"{Segment(organization, nameof(organization))}/_apis/projects?api-version=7.1", cancellationToken);

    public Task<JsonDocument> GetPullRequestAsync(
        string organization, string project, string repository, int pullRequestId, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pullRequestId);

        return GetAsync($"{Segment(organization, nameof(organization))}/{Segment(project, nameof(project))}/_apis/git/repositories/" +
            $"{Segment(repository, nameof(repository))}/pullrequests/{pullRequestId}?api-version=7.1", cancellationToken);
    }
}

public sealed class MicrosoftGraphReadAdapter(HttpClient httpClient, IExternalAccessTokenProvider tokenProvider)
    : ExternalReadAdapter(httpClient, tokenProvider)
{
    public Task<JsonDocument> GetCurrentUserAsync(CancellationToken cancellationToken) =>
        GetAsync("v1.0/me?$select=id,displayName,userPrincipalName", cancellationToken);

    public Task<JsonDocument> SearchSitesAsync(string searchTerm, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(searchTerm);
        return GetAsync($"v1.0/sites?search={Uri.EscapeDataString(searchTerm)}", cancellationToken);
    }
}

/// <summary>Exposes only the explicitly implemented read operations to the policy-controlled tool gateway.</summary>
public sealed class ExternalReadToolAdapter(
    GitHubReadAdapter gitHub,
    AzureDevOpsReadAdapter azureDevOps,
    MicrosoftGraphReadAdapter graph) : IToolAdapter
{
    public async Task<string> InvokeAsync(string toolName, string normalizedArguments, string idempotencyKey, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        using var args = JsonDocument.Parse(normalizedArguments);
        var root = args.RootElement;
        var result = toolName switch
        {
            "github.get_repository" => await gitHub.GetRepositoryAsync(Required(root, "owner"), Required(root, "repository"), cancellationToken).ConfigureAwait(false),
            "github.get_pull_request" => await gitHub.GetPullRequestAsync(Required(root, "owner"), Required(root, "repository"),
                RequiredInt(root, "number"), cancellationToken).ConfigureAwait(false),
            "azure_devops.get_projects" => await azureDevOps.GetProjectsAsync(Required(root, "organization"), cancellationToken).ConfigureAwait(false),
            "azure_devops.get_pull_request" => await azureDevOps.GetPullRequestAsync(Required(root, "organization"), Required(root, "project"),
                Required(root, "repository"), RequiredInt(root, "pullRequestId"), cancellationToken).ConfigureAwait(false),
            "microsoft_graph.get_current_user" => await graph.GetCurrentUserAsync(cancellationToken).ConfigureAwait(false),
            "microsoft_graph.search_sites" => await graph.SearchSitesAsync(Required(root, "searchTerm"), cancellationToken).ConfigureAwait(false),
            _ => throw new ArgumentException($"Unsupported external read tool '{toolName}'.", nameof(toolName)),
        };
        using (result)
        {
            return result.RootElement.GetRawText();
        }
    }

    private static string Required(JsonElement root, string propertyName)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(propertyName, out var value) ||
            value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
        {
            throw new JsonException($"Argument '{propertyName}' is required as a string.");
        }

        return value.GetString()!;
    }

    private static int RequiredInt(JsonElement root, string propertyName) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(propertyName, out var value) && value.TryGetInt32(out var number)
            ? number
            : throw new JsonException($"Argument '{propertyName}' is required as an integer.");
}
