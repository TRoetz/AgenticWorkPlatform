using System.Reflection;
using AgentPlatform.AgentRuntime.Maf;
using AgentPlatform.Governance.Domain;
using AgentPlatform.Integrations.Mcp;
using AgentPlatform.SharedKernel;
using AgentPlatform.ToolGateway;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace AgentPlatform.IntegrationTests;

/// <summary>
/// End-to-end verification of the governed playbook path: agent-facing tool surface → ToolGateway →
/// MCP stdio server (AgentPlatform.Integrations.PlaybookMcp) → playbook package. No live LLM endpoint
/// is required; the stdio server is launched as a real child process and spoken to over MCP.
/// </summary>
public class PlaybookWiringE2ETests : IAsyncLifetime
{
    // Must match AgentPlatform.Integrations.PlaybookMcp's [McpServerTool] names and the host registry.
    private static readonly string[] ToolNames =
    [
        "playbook.list_volumes", "playbook.search", "playbook.get_file", "playbook.get_section",
    ];

    private readonly string _playbookRoot;
    private McpSdkToolAdapter? _adapter;
    private ToolGateway.ToolGateway _gateway = null!;

    public PlaybookWiringE2ETests()
    {
        // Walk up from the test assembly to find the playbook package at the repo root.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; dir is not null && depth < 10; depth++)
        {
            var candidate = Path.Combine(dir.FullName, "playbook", "manifest.json");
            if (File.Exists(candidate))
            {
                _playbookRoot = Path.GetFullPath(Path.Combine(dir.FullName, "playbook"));
                return;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate playbook package from test assembly.");
    }

    public async Task InitializeAsync()
    {
        var registry = new ToolRegistry();
        foreach (var name in ToolNames)
        {
            registry.Register(new ToolRegistration(name, ToolClass.ReadInternal, "playbook", ToolReviewState.Approved, Idempotent: true));
        }

        var serverDll = Path.Combine(AppContext.BaseDirectory, "AgentPlatform.Integrations.PlaybookMcp.dll");
        File.Exists(serverDll).Should().BeTrue("PlaybookMcp server DLL must be in test output directory.");

        // The host wraps this in a lazy adapter; connecting eagerly is equivalent here and surfaces
        // server-startup failures immediately instead of on the first tool call.
        _adapter = await McpSdkToolAdapter.ConnectStdioAsync("playbook", "dotnet", [serverDll, "--root", _playbookRoot], CancellationToken.None);
        _gateway = new ToolGateway.ToolGateway(registry, new DefaultPolicyDecisionPoint(), _adapter, new SideEffectLedger(), new SystemClock());
    }

    public async Task DisposeAsync()
    {
        if (_adapter is not null)
        {
            await _adapter.DisposeAsync();
        }
    }

    private static CapabilityGrant Grant(params string[] tools) => new(
        Ulid.New(DateTimeOffset.UtcNow),
        tools.Select(t => new ToolScope(t, string.Empty)).ToList(),
        Classification.Internal,
        DateTimeOffset.UtcNow.AddHours(1));

    /// <summary>PlaybookWiring is internal to the host; reach its agent-tool factory through reflection.</summary>
    private static IReadOnlyList<AITool> CreateAgentTools(ToolGateway.ToolGateway gateway, RunToolSession session)
    {
        var wiring = typeof(Program).Assembly.GetType("PlaybookWiring");
        wiring.Should().NotBeNull("PlaybookWiring must exist in the host assembly.");
        var create = wiring!.GetMethod("CreateAgentTools", BindingFlags.Public | BindingFlags.Static);
        create.Should().NotBeNull("PlaybookWiring.CreateAgentTools must exist.");
        return (IReadOnlyList<AITool>)create!.Invoke(null, [gateway, session])!;
    }

    [Fact]
    public async Task Agent_tool_surface_exposes_governed_playbook_tools()
    {
        var session = new RunToolSession(Grant(ToolNames), "test-agent");
        var tools = CreateAgentTools(_gateway, session);

        tools.Select(t => t.Name).Should().BeEquivalentTo(ToolNames);

        var search = (AIFunction)tools.Single(t => t.Name == "playbook.search");
        var schema = search.JsonSchema.ToString();
        schema.Should().Contain("query");
        schema.Should().NotContain("cancellationToken", because: "M.E.AI excludes CancellationToken from the schema automatically.");
    }

    [Fact]
    public async Task Search_returns_playbook_content_through_the_governed_gateway()
    {
        var session = new RunToolSession(Grant(ToolNames), "test-agent");
        var invoker = new PlaybookToolInvoker(_gateway, session);

        var result = await invoker.Search("key vault", CancellationToken.None);

        result.Should().Contain("Key Vault", because: "the query matches the Key Vault standard file and its sections.");
        session.ToolCalls.Should().Be(1);
        session.Receipts.Should().HaveCount(1);
    }

    [Fact]
    public async Task Get_section_returns_exact_standard_text()
    {
        var session = new RunToolSession(Grant(ToolNames), "test-agent");
        var invoker = new PlaybookToolInvoker(_gateway, session);

        var text = await invoker.GetSection(
            "Volume 4 - Integration Architecture Standards/7. Key Vault and Managed Identity.md", "7.1", CancellationToken.None);

        text.Should().Contain("Key Vault", because: "section 7.1 is 'Key Vault Principles'.");
        session.ToolCalls.Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task Denied_call_counts_invocation_but_produces_no_receipt()
    {
        // Grant deliberately omits playbook.search.
        var session = new RunToolSession(Grant("playbook.list_volumes"), "restricted-agent");
        var invoker = new PlaybookToolInvoker(_gateway, session);

        var result = await invoker.Search("test", CancellationToken.None);

        result.Should().Contain("did not complete", because: "the gateway denies tools outside the capability grant.");
        session.ToolCalls.Should().Be(1, because: "the invocation is counted even when denied.");
        session.Receipts.Should().BeEmpty("denied calls produce no receipt.");
    }
}

/// <summary>
/// The same governed path through the host's own startup wiring: WebApplicationFactory boots
/// ControlPlane.Api, which discovers the playbook package, seeds the tool registry, and serves
/// the tools through its lazy stdio MCP adapter. PlaybookToolInvoker is exactly what the
/// agent-facing AIFunction surface wraps, so this is the agent-side client pulling a standard
/// through the production wiring.
/// </summary>
public sealed class PlaybookHostWiringTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;

    public PlaybookHostWiringTests(ApiFactory factory) => _factory = factory;

    [Fact]
    public void Host_registers_the_playbook_tools_at_startup()
    {
        var registry = _factory.Services.GetRequiredService<ToolRegistry>();

        registry.Find("playbook.list_volumes").Should().NotBeNull("the host must discover the playbook package at startup.");
        registry.Find("playbook.search").Should().NotBeNull();
        registry.Find("playbook.get_file").Should().NotBeNull();
        registry.Find("playbook.get_section").Should().NotBeNull();

        var search = registry.Find("playbook.search")!;
        search.Class.Should().Be(ToolClass.ReadInternal);
        search.ServerId.Should().Be("playbook");
        search.Review.Should().Be(ToolReviewState.Approved);
    }

    [Fact]
    public async Task Agent_side_client_pulls_a_standard_through_the_host_wiring()
    {
        var gateway = _factory.Services.GetRequiredService<ToolGateway.ToolGateway>();
        var grant = new CapabilityGrant(
            Ulid.New(DateTimeOffset.UtcNow),
            [new ToolScope("playbook.search", ""), new ToolScope("playbook.get_section", "")],
            Classification.Internal,
            DateTimeOffset.UtcNow.AddHours(1));
        var session = new RunToolSession(grant, "test-agent");
        var invoker = new PlaybookToolInvoker(gateway, session);

        var search = await invoker.Search("key vault", CancellationToken.None);
        var section = await invoker.GetSection(
            "Volume 4 - Integration Architecture Standards/7. Key Vault and Managed Identity.md", "7.1", CancellationToken.None);

        search.Should().Contain("Key Vault", because: "the host's lazy MCP adapter served a real search from the playbook package.");
        section.Should().Contain("Key Vault", because: "section 7.1 is 'Key Vault Principles'.");
        session.ToolCalls.Should().Be(2);
        session.Receipts.Should().HaveCount(2, because: "both calls completed and produced gateway receipts.");
    }
}