using AgentPlatform.Integrations.PlaybookMcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AgentPlatform.Integrations.PlaybookMcp;

// Stdio MCP server for the genericised engineering playbook package. Launched by the control plane
// (or any MCP client) with: dotnet AgentPlatform.Integrations.PlaybookMcp.dll --root <playbook-dir>
//
// Explicit internal entry point on purpose: top-level statements would synthesize a public
// `Program` type that leaks into every compilation referencing this assembly and collides with
// the control plane's own `Program` (CS0433/CS0436 in its consumers).
internal static class PlaybookMcpServer
{
    static async Task<int> Main(string[] args)
    {
        var root = ParseRoot(args);
        if (root is null)
        {
            await Console.Error.WriteLineAsync("Usage: AgentPlatform.Integrations.PlaybookMcp --root <playbook-directory>");
            return 2;
        }

        PlaybookLibrary library;
        try
        {
            library = PlaybookLibrary.Load(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            await Console.Error.WriteLineAsync($"Failed to load playbook package: {ex.Message}");
            return 3;
        }

        var builder = Host.CreateApplicationBuilder([]);
        builder.Logging.ClearProviders();
        // stdout carries the MCP protocol only; every log line goes to stderr.
        builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);

        var tools = new PlaybookTools(library);
        var resources = new PlaybookResources(library);
        builder.Services.AddMcpServer()
            .WithStdioServerTransport()
            .WithTools(tools)
            .WithResources(resources);

        await builder.Build().RunAsync();
        return 0;
    }

    static string? ParseRoot(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--root", StringComparison.Ordinal))
            {
                return args[i + 1];
            }
        }

        return null;
    }
}