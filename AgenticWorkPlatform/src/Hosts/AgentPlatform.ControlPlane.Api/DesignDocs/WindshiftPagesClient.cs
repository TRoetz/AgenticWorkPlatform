using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace AgentPlatform.ControlPlane.Api.DesignDocs;

/// <summary>
/// Minimal Windshift REST client used to land design documents as knowledge pages when AWP
/// runs against a Windshift instance. A page is created, or - when one with the same title
/// already exists in the workspace - updated in place so re-runs stay idempotent.
/// </summary>
public sealed class WindshiftPagesClient
{
    private readonly IHttpClientFactory _httpFactory;

    public WindshiftPagesClient(IHttpClientFactory httpFactory) => _httpFactory = httpFactory;

    public async Task UpsertPageAsync(WindshiftPageTarget target, DesignDoc doc, CancellationToken cancellationToken)
    {
        var http = _httpFactory.CreateClient("windshift-pages");
        var existingId = await FindPageIdAsync(http, target, doc.Title, cancellationToken).ConfigureAwait(false);
        if (existingId is int pageId)
        {
            await SendAsync(http, target, HttpMethod.Put, $"/rest/api/v1/workspaces/{target.WorkspaceId}/pages/{pageId}", new { content = doc.Content }, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await SendAsync(http, target, HttpMethod.Post, $"/rest/api/v1/workspaces/{target.WorkspaceId}/pages", new { title = doc.Title, content = doc.Content }, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<int?> FindPageIdAsync(HttpClient http, WindshiftPageTarget target, string title, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{target.BaseUrl}/rest/api/v1/workspaces/{target.WorkspaceId}/pages");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", target.Token);
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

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

    private static async Task SendAsync(HttpClient http, WindshiftPageTarget target, HttpMethod method, string path, object body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, $"{target.BaseUrl}{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", target.Token);
        request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }
}

/// <summary>Where Windshift pages are written: instance root URL, service PAT and target workspace.</summary>
/// <param name="BaseUrl">Root URL of the Windshift instance.</param>
/// <param name="Token">Personal access token of the AWP service user.</param>
/// <param name="WorkspaceId">Numeric workspace that receives the design pages.</param>
public sealed record WindshiftPageTarget(string BaseUrl, string Token, int WorkspaceId);