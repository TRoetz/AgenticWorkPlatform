using System.Text.Json;
using AgentPlatform.ToolGateway;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace AgentPlatform.Integrations.Mcp;

/// <summary>Routes approved gateway calls to a configured MCP server using the official MCP C# client.</summary>
public sealed class McpSdkToolAdapter : IToolAdapter, IAsyncDisposable
{
    private readonly McpClient _client;

    public McpSdkToolAdapter(McpClient client) => _client = client ?? throw new ArgumentNullException(nameof(client));

    public static async Task<McpSdkToolAdapter> ConnectStdioAsync(
        string serverName, string command, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverName);
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        ArgumentNullException.ThrowIfNull(arguments);
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = serverName,
            Command = command,
            Arguments = [.. arguments],
        });
        var client = await McpClient.CreateAsync(transport, cancellationToken: cancellationToken).ConfigureAwait(false);
        return new McpSdkToolAdapter(client);
    }

    public async Task<string> InvokeAsync(string toolName, string normalizedArguments, string idempotencyKey, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        Dictionary<string, object?> arguments;
        try
        {
            arguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(normalizedArguments) ?? [];
        }
        catch (JsonException ex)
        {
            throw new ArgumentException("Tool arguments must be a JSON object.", nameof(normalizedArguments), ex);
        }

        var result = await _client.CallToolAsync(toolName, arguments, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (result.IsError == true)
        {
            var detail = result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text;
            throw new ToolCallFailedException(string.IsNullOrWhiteSpace(detail)
                ? $"MCP tool '{toolName}' failed."
                : $"MCP tool '{toolName}' failed: {detail}");
        }

        return JsonSerializer.Serialize(result);
    }

    public ValueTask DisposeAsync() => _client.DisposeAsync();
}
