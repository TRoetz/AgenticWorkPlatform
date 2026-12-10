using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

/// <summary>
/// Bridges the REST handlers and the MCP tool surface. The streamable-HTTP transport starts the SSE response
/// before a tool runs, so the live request's headers are read-only and handlers that set ETag would throw.
/// Tools therefore build a writable scratch <see cref="HttpContext"/> that mirrors the incoming request's
/// headers (auth actor, tenant, If-Match), pass it to the same handler REST uses, and return the bytes the
/// handler would have written: text bodies verbatim, binary bodies as {"mediaType": …, "base64": …},
/// and non-2xx responses wrapped in {"status": …, "body": …}.
/// </summary>
internal static class McpResults
{
    public static HttpContext NewContext(IServiceProvider scopedServices, HttpContext incoming)
    {
        var context = new DefaultHttpContext { RequestServices = scopedServices };
        foreach (var header in incoming.Request.Headers)
        {
            context.Request.Headers[header.Key] = header.Value.ToArray();
        }

        return context;
    }

    public static async Task<string> ExecuteAsync(HttpContext context, IResult result)
    {
        var body = new MemoryStream();
        context.Response.Body = body;
        await result.ExecuteAsync(context).ConfigureAwait(false);

        var bytes = body.ToArray();
        var status = context.Response.StatusCode;
        var contentType = context.Response.ContentType ?? "application/json";

        if (IsText(contentType))
        {
            var text = Encoding.UTF8.GetString(bytes);
            return status is StatusCodes.Status200OK or StatusCodes.Status201Created
                ? text
                : JsonSerializer.Serialize(new { status, body = text }, PlatformStoreJson.Options);
        }

        var payload = JsonSerializer.Serialize(new { mediaType = contentType, base64 = Convert.ToBase64String(bytes) },
            PlatformStoreJson.Options);
        return status is StatusCodes.Status200OK or StatusCodes.Status201Created
            ? payload
            : JsonSerializer.Serialize(new { status, body = payload }, PlatformStoreJson.Options);
    }

    private static bool IsText(string contentType)
    {
        var mediaType = contentType.Split(';')[0].Trim();
        return mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
            || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase)
            || mediaType.EndsWith("+xml", StringComparison.OrdinalIgnoreCase)
            || mediaType is "application/json" or "application/xml" or "application/csv" or "application/javascript";
    }
}