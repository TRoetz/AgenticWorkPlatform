using AgentPlatform.AgentRuntime.Abstractions;
using AgentPlatform.AgentRuntime.Maf;
using AgentPlatform.Governance.Domain;
using AgentPlatform.SharedKernel;
using AgentPlatform.WorkManagement.Domain;
using FluentAssertions;
using Microsoft.Extensions.AI;

namespace AgentPlatform.UnitTests;

public class MafAgentRuntimeTests
{
    private sealed class CannedChatClient : IChatClient
    {
        private readonly string _reply;

        public CannedChatClient(string reply) => _reply = reply;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, _reply)));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private static AgentRunRequest Request()
    {
        var id = Ulid.New(DateTimeOffset.UnixEpoch);
        return new AgentRunRequest(id, "wp1", new AgentDefinitionRef("Research", "1"), "Assess X", [],
            new CapabilityGrant(id, [], Classification.Internal, DateTimeOffset.MaxValue), new BudgetEnvelope(1000, 1m, 1, 1),
            new CorrelationContext("c", null));
    }

    private const string Valid = """
        ```json
        {"summary":"ok","structuredOutput":{"finding":"x"},
         "claims":[{"claimId":"C1","text":"t","evidenceIds":["E1"],"confidence":"High","verification":"Verified"}],
         "evidence":[{"evidenceId":"E1","type":"SourceDocument","sourceRef":"doc","contentHash":"sha256:abc"}]}
        ```
        """;

    [Fact]
    public async Task Valid_envelope_is_parsed_and_passes_validation()
    {
        var rt = new MafAgentRuntime(new CannedChatClient(Valid), "alias", _ => "You research.");
        var result = await rt.RunAsync(Request(), CancellationToken.None);
        result.Status.Should().Be(AgentRunStatus.Succeeded);
        result.Claims.Should().ContainSingle();
        AgentResultValidator.Validate(result).Should().BeNull();
    }

    [Fact]
    public async Task Malformed_content_hash_is_recomputed_so_evidence_validates()
    {
        const string envelope = """
            {"summary":"ok","structuredOutput":{"finding":"x"},
             "claims":[{"claimId":"C1","text":"t","evidenceIds":["E1"],"confidence":"Medium","verification":"Unverified"}],
             "evidence":[{"evidenceId":"E1","type":"Observation","sourceRef":"note:design","contentHash":"none-authored"}]}
            """;
        var rt = new MafAgentRuntime(new CannedChatClient(envelope), "alias", _ => "You research.");
        var result = await rt.RunAsync(Request(), CancellationToken.None);
        result.Status.Should().Be(AgentRunStatus.Succeeded);
        result.Evidence.Single().ContentHash.Should().StartWith("sha256:");
        AgentResultValidator.Validate(result).Should().BeNull();
    }

    [Fact]
    public async Task Malformed_output_becomes_schema_violation()
    {
        var rt = new MafAgentRuntime(new CannedChatClient("not json"), "alias", _ => "You research.");
        var result = await rt.RunAsync(Request(), CancellationToken.None);
        result.Failure.Should().Be(FailureClass.SchemaViolation);
    }
}
