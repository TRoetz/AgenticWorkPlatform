using System.Text.Json;
using System.Text.Json.Serialization;
using AgentPlatform.AgentRuntime.Maf;
using AgentPlatform.Governance.Domain;
using AgentPlatform.SharedKernel;
using FluentAssertions;

namespace AgentPlatform.UnitTests;

public sealed class UlidTests
{
    [Fact]
    public void Default_equals_empty()
    {
        default(Ulid).Should().Be(Ulid.Empty);
        (default(Ulid) == Ulid.Empty).Should().BeTrue();
        default(Ulid).GetHashCode().Should().Be(Ulid.Empty.GetHashCode());
        Ulid.Parse(Ulid.Empty.ToString()).Should().Be(Ulid.Empty);
    }

    [Fact]
    public void Parsed_ids_compare_by_value()
    {
        var a = Ulid.New(DateTimeOffset.UnixEpoch);
        var b = Ulid.Parse(a.ToString());
        a.Should().Be(b);
        (a == b).Should().BeTrue();
        (a != Ulid.Empty).Should().BeTrue();
        new HashSet<Ulid> { a, b }.Count.Should().Be(1);
    }

    [Fact]
    public void Converter_round_trips_and_reports_bad_tokens()
    {
        var id = Ulid.New(DateTimeOffset.UtcNow);
        JsonSerializer.Deserialize<Ulid>(JsonSerializer.Serialize(id)).Should().Be(id);

        var nullable = JsonSerializer.Deserialize<UlidHolder>("""{"Id":null}""");
        nullable!.Id.Should().Be(default(Ulid));

        var act = () => JsonSerializer.Deserialize<UlidHolder>("""{"Id":123}""");
        act.Should().Throw<JsonException>();
    }

    private sealed record UlidHolder(Ulid Id);
}

public sealed class RunToolSessionTests
{
    private static CapabilityGrant Grant() =>
        new(Ulid.New(DateTimeOffset.UtcNow), [new ToolScope("read", "docs/")],
            Classification.Internal, DateTimeOffset.UtcNow.AddMinutes(5));

    [Fact]
    public void Session_reports_budget_exhaustion()
    {
        var session = new RunToolSession(Grant(), "agent", maxToolCalls: 2);
        session.CanMakeCall.Should().BeTrue();
        session.RecordCall(null);
        session.CanMakeCall.Should().BeTrue();
        session.RecordCall(null);
        session.CanMakeCall.Should().BeFalse();
        session.ToolCalls.Should().Be(2);
        session.MaxToolCalls.Should().Be(2);
    }

    [Fact]
    public void Unbounded_session_never_exhausts()
    {
        var session = new RunToolSession(Grant(), "agent");
        for (var i = 0; i < 1000; i++)
        {
            session.RecordCall(null);
        }

        session.CanMakeCall.Should().BeTrue();
    }
}