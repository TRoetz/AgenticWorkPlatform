using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AgentPlatform.ControlPlane.Api.Auth;

namespace AgentPlatform.ControlPlane.Api.DesignDocs;

/// <summary>
/// Minimal Windshift REST client used to land design documents as knowledge pages when AWP
/// runs against a Windshift instance. A page is created, or - when one with the same title
/// already exists in the workspace - updated in place so re-runs stay idempotent.
/// </summary>
public sealed class WindshiftPagesClient
{
    private readonly IHttpClientFactory _httpFactory;
    private readonly WagTokenBroker _wagBroker;

    public WindshiftPagesClient(IHttpClientFactory httpFactory, WagTokenBroker wagBroker)
    {
        _httpFactory = httpFactory;
        _wagBroker = wagBroker;
    }

    /// <summary>
    /// Creates or updates the page and returns its id (the created page's id is read from the
    /// create response), so callers can record page links.
    /// </summary>
    public async Task<int?> UpsertPageAsync(WindshiftPageTarget target, DesignDoc doc, CancellationToken cancellationToken)
    {
        var http = _httpFactory.CreateClient("windshift-pages");
        var bearer = await ResolveBearerAsync(target, cancellationToken).ConfigureAwait(false);
        var existingId = await FindPageIdAsync(http, target, bearer, doc.Title, cancellationToken).ConfigureAwait(false);
        if (existingId is int pageId)
        {
            await SendAsync(http, target, bearer, HttpMethod.Put, $"/rest/api/v1/workspaces/{target.WorkspaceId}/pages/{pageId}", new { content = doc.Content }, cancellationToken).ConfigureAwait(false);
            return pageId;
        }

        var createdJson = await SendAsync(http, target, bearer, HttpMethod.Post, $"/rest/api/v1/workspaces/{target.WorkspaceId}/pages", new { title = doc.Title, content = doc.Content }, cancellationToken).ConfigureAwait(false);
        return TryParsePageId(createdJson);
    }

    /// <summary>
    /// The credential presented to Windshift: while the Workload Authorization Grant flag is ON,
    /// the WAG-minted token for the target's agent profile - acquisition errors propagate, the
    /// service PAT is never consulted (fail closed). Otherwise the target's service PAT, exactly
    /// as before.
    /// </summary>
    private async Task<string> ResolveBearerAsync(WindshiftPageTarget target, CancellationToken cancellationToken)
    {
        if (!_wagBroker.Enabled)
        {
            return target.Token;
        }

        if (string.IsNullOrWhiteSpace(target.Profile))
        {
            throw new InvalidOperationException(
                "The Workload Authorization Grant flag is ON but the Windshift pages target carries no agent profile.");
        }

        return await _wagBroker.AcquireTokenAsync(target.Profile, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int?> FindPageIdAsync(HttpClient http, WindshiftPageTarget target, string bearer, string title, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{target.BaseUrl}/rest/api/v1/workspaces/{target.WorkspaceId}/pages");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        // A failed list must not masquerade as an empty one: returning null would make UpsertPageAsync
        // fall through to POST and duplicate the page. Transport failures propagate on their own.
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        using var parsed = JsonDocument.Parse(json);
        if (!parsed.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var element in items.EnumerateArray())
        {
            if (element.TryGetProperty("id", out var id) && element.TryGetProperty("title", out var pageTitle)
                && string.Equals(pageTitle.GetString(), title, StringComparison.Ordinal))
            {
                return id.GetInt32();
            }
        }

        return null;
    }

    private static async Task<string> SendAsync(HttpClient http, WindshiftPageTarget target, string bearer, HttpMethod method, string path, object body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, $"{target.BaseUrl}{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    private static int? TryParsePageId(string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        try
        {
            using var parsed = JsonDocument.Parse(responseBody);
            return parsed.RootElement.ValueKind is JsonValueKind.Object &&
                parsed.RootElement.TryGetProperty("id", out var id) &&
                id.ValueKind is JsonValueKind.Number
                ? id.GetInt32()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>Where Windshift pages are written: instance root URL, service PAT and target workspace.</summary>
/// <param name="BaseUrl">Root URL of the Windshift instance.</param>
/// <param name="Token">Personal access token of the AWP service user; unused while the Workload Authorization Grant flag is ON.</param>
/// <param name="WorkspaceId">Numeric workspace that receives the design pages.</param>
/// <param name="Profile">Agent profile the pages belong to; its workload identity (sub) names the WAG-minted token that authenticates the call.</param>
public sealed record WindshiftPageTarget(string BaseUrl, string Token, int WorkspaceId, string? Profile = null);