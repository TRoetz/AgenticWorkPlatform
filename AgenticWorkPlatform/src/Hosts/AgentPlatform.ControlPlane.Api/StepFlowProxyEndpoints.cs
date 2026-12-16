using System.Net.Http.Headers;

/// <summary>
/// Same-origin passthrough to the StepFlow Builder engine (default http://localhost:5001, configurable via
/// StepFlow:BaseUrl). The engine ships no CORS policy, so the portal reaches it through this proxy instead of
/// calling it cross-origin. Responses stream through unchanged; a dead engine yields 502 with a JSON message.
/// </summary>
public static class StepFlowProxyEndpoints
{
    public static void Map(WebApplication app)
    {
        var baseUrl = (app.Configuration["StepFlow:BaseUrl"] ?? "http://localhost:5001").TrimEnd('/');
        app.MapMethods("/stepflow/{**path}", ["GET", "POST", "PUT", "PATCH", "DELETE"],
            async (HttpContext http, IHttpClientFactory factories, CancellationToken ct) =>
            {
                if (Auth.Resolve(http) is null)
                {
                    http.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    await http.Response.WriteAsJsonAsync(new { error = "Authentication required." }, ct);
                    return;
                }

                // Mutations get the same role gate as an orchestration run; reads stay auth-only.
                if (HttpMethods.IsPost(http.Request.Method) || HttpMethods.IsPut(http.Request.Method) ||
                    HttpMethods.IsPatch(http.Request.Method) || HttpMethods.IsDelete(http.Request.Method))
                {
                    if (!Auth.HasRole(http, "PlanApprover"))
                    {
                        http.Response.StatusCode = StatusCodes.Status403Forbidden;
                        await http.Response.WriteAsJsonAsync(new { error = "Forbidden: PlanApprover role required." }, ct);
                        return;
                    }
                }

                var client = factories.CreateClient("stepflow");
                // Forward the raw path: the decoded route value would turn an encoded ? or # inside a
                // segment into a real delimiter in the upstream URL.
                var rawPath = http.Request.Path.Value ?? string.Empty;
                var suffix = rawPath.StartsWith("/stepflow", StringComparison.Ordinal) ? rawPath["/stepflow".Length..] : rawPath;
                var target = $"{baseUrl}{suffix}{http.Request.QueryString.Value}";
                using var request = new HttpRequestMessage(new HttpMethod(http.Request.Method), target);
                if (HasBody(http.Request))
                {
                    request.Content = new StreamContent(http.Request.Body);
                    if (!string.IsNullOrEmpty(http.Request.ContentType))
                    {
                        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(http.Request.ContentType);
                    }
                }

                try
                {
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                    http.Response.StatusCode = (int)response.StatusCode;
                    foreach (var header in response.Headers)
                    {
                        if (header.Key is not ("Transfer-Encoding" or "Content-Encoding"))
                        {
                            http.Response.Headers[header.Key] = header.Value.ToArray();
                        }
                    }
                    if (response.Content.Headers.ContentType is not null)
                    {
                        http.Response.ContentType = response.Content.Headers.ContentType.ToString();
                    }
                    foreach (var header in response.Content.Headers)
                    {
                        // Kestrel computes Content-Length and Transfer-Encoding; Content-Type is set above.
                        if (header.Key is not ("Content-Length" or "Transfer-Encoding" or "Content-Type"))
                        {
                            http.Response.Headers[header.Key] = header.Value.ToArray();
                        }
                    }
                    await response.Content.CopyToAsync(http.Response.Body, ct);
                }
                catch (HttpRequestException)
                {
                    http.Response.StatusCode = StatusCodes.Status502BadGateway;
                    await http.Response.WriteAsJsonAsync(new { error = "StepFlow engine unavailable." }, ct);
                }
            });
    }

    private static bool HasBody(HttpRequest request) =>
        request.ContentLength is > 0 ||
        (request.ContentLength is null && !HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method) && request.Body.CanRead);
}