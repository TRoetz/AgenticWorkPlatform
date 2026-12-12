using System.Net;
using System.Text;
using System.Text.Json;
using AgentPlatform.ControlPlane.Api.Auth;
using AgentPlatform.ControlPlane.Api.DesignDocs;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AgentPlatform.IntegrationTests;

/// <summary>
/// WindshiftPagesClient credential coverage (WAG-CONTRACT §5): the flag-OFF path presents the
/// target's service PAT exactly as before; the flag-ON path presents the WAG-minted token for
/// the target's agent profile and fails closed - never the service PAT - when acquisition fails.
/// </summary>
public sealed class WindshiftPagesClientWagTests : IDisposable
{
    private const string BaseUrl = "http://windshift.test";
    private const string ServiceToken = "svc-pat-legacy";
    private const string MintedToken = "crw_wag_minted";

    private static readonly DesignDoc Doc = new("01-high-level-design.md", "High-Level Design", "# High-Level Design");

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "awp-wag-pages-tests", Guid.NewGuid().ToString("N"));
    private readonly WagPagesStubHandler _handler = new();
    private readonly FakeClock _clock = new();
    private readonly WorkloadIdentityProvider _provider;

    public WindshiftPagesClientWagTests() => _provider = new WorkloadIdentityProvider(_directory);

    public void Dispose()
    {
        _provider.Dispose();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort temp cleanup.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public async Task FlagOffPresentsTheTargetServiceToken()
    {
        var client = Client(brokerEnabled: false);
        var target = new WindshiftPageTarget(BaseUrl, ServiceToken, WorkspaceId: 7);

        await client.UpsertPageAsync(target, Doc, CancellationToken.None);

        _handler.TokenCalls.Should().Be(0, "the flag-OFF path must never touch the WAG token endpoint");
        _handler.PageRequests.Should().HaveCount(2);
        _handler.PageRequests.Should().AllSatisfy(call => call.Authorization.Should().Be("Bearer " + ServiceToken));
    }

    [Fact]
    public async Task FlagOnPresentsTheMintedWagTokenForTheProfilesSubject()
    {
        _handler.EnqueueToken(TokenResponse(MintedToken, 300));
        var client = Client(brokerEnabled: true);
        var target = new WindshiftPageTarget(BaseUrl, "sentinel-must-not-be-used", WorkspaceId: 7, Profile: DesignProfiles.SolutionArchitect);

        await client.UpsertPageAsync(target, Doc, CancellationToken.None);

        _handler.TokenCalls.Should().Be(1);
        _handler.LastForm!.GrantType.Should().Be(WagTokenBroker.JwtBearerGrantType);
        using var payload = DecodeAssertionPayload(_handler.LastForm.Assertion!);
        payload.RootElement.GetProperty("sub").GetString().Should().Be("agent/awp:" + DesignProfiles.SolutionArchitect);
        payload.RootElement.GetProperty("iss").GetString().Should().Be("http://localhost:5080/wip");
        payload.RootElement.GetProperty("aud").GetString().Should().Be(BaseUrl);
        _handler.PageRequests.Should().NotBeEmpty();
        _handler.PageRequests.Should().AllSatisfy(call => call.Authorization.Should().Be("Bearer " + MintedToken));
    }

    [Fact]
    public async Task FlagOnFailsClosedWhenTheTokenEndpointRejectsTheWag()
    {
        _handler.EnqueueToken(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(
                """{"error":"invalid_grant","error_description":"agent holds no permission"}""",
                Encoding.UTF8, "application/json"),
        });
        var client = Client(brokerEnabled: true);
        var target = new WindshiftPageTarget(BaseUrl, ServiceToken, WorkspaceId: 7, Profile: DesignProfiles.SolutionArchitect);

        var upsert = () => client.UpsertPageAsync(target, Doc, CancellationToken.None);
        var failure = await upsert.Should().ThrowAsync<WagTokenAcquisitionException>();
        failure.Which.StatusCode.Should().Be(400);
        failure.Which.ResponseBody.Should().Contain("invalid_grant");
        _handler.PageRequests.Should().BeEmpty("no Windshift REST call may go out with any credential");
    }

    [Fact]
    public async Task FlagOnWithoutAProfileFailsClosed()
    {
        var client = Client(brokerEnabled: true);
        var target = new WindshiftPageTarget(BaseUrl, ServiceToken, WorkspaceId: 7);

        var upsert = () => client.UpsertPageAsync(target, Doc, CancellationToken.None);
        await upsert.Should().ThrowAsync<InvalidOperationException>();
        _handler.TokenCalls.Should().Be(0);
        _handler.PageRequests.Should().BeEmpty();
    }

    [Fact]
    public void WagServicesResolveFromTheHostContainer()
    {
        // The WAG singletons resolve lazily, so prove the Program.cs wiring up front: a missing
        // registration would 500 every design-doc write at runtime.
        using var factory = new WindshiftApiFactory(StubWindshift.Default());
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<WorkloadIdentityProvider>().Should().NotBeNull();
        scope.ServiceProvider.GetRequiredService<WagTokenBroker>().Should().NotBeNull();
        scope.ServiceProvider.GetRequiredService<WindshiftPagesClient>().Should().NotBeNull();
        scope.ServiceProvider.GetRequiredService<DesignDocMaterializer>().Should().NotBeNull();
    }

    private WindshiftPagesClient Client(bool brokerEnabled) =>
        new(
            new StubHttpClientFactory(_handler),
            new WagTokenBroker(
                new StubHttpClientFactory(_handler),
                _provider,
                Options.Create(new WorkloadAuthzGrantOptions { Enabled = brokerEnabled }),
                Options.Create(new WindshiftOptions { Windshift = { BaseUrl = BaseUrl } }),
                catalog: null,
                _clock));

    private static HttpResponseMessage TokenResponse(string accessToken, int expiresIn) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                $$"""{"access_token":"{{accessToken}}","token_type":"Bearer","expires_in":{{expiresIn}}}""",
                Encoding.UTF8, "application/json"),
        };

    private static JsonDocument DecodeAssertionPayload(string assertion)
    {
        var segment = assertion.Split('.')[1];
        var padded = segment.PadRight(segment.Length + (4 - segment.Length % 4) % 4, '=');
        return JsonDocument.Parse(Convert.FromBase64String(padded.Replace('-', '+').Replace('_', '/')));
    }
}

/// <summary>
/// Stands in for Windshift: the token endpoint answers queued responses and captures the posted
/// form; the pages REST surface records every request's credential and body.
/// </summary>
internal sealed class WagPagesStubHandler : HttpMessageHandler
{
    private readonly Queue<HttpResponseMessage> _tokenResponses = new();

    public int TokenCalls { get; private set; }

    public WagStubHandler.TokenForm? LastForm { get; private set; }

    public List<PageRequest> PageRequests { get; } = [];

    public void EnqueueToken(HttpResponseMessage response) => _tokenResponses.Enqueue(response);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path == "/api/oauth/token")
        {
            TokenCalls++;
            LastForm = WagStubHandler.TokenForm.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            return _tokenResponses.Count > 0
                ? _tokenResponses.Dequeue()
                : new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("""{"error":"server_error"}""", Encoding.UTF8, "application/json"),
                };
        }

        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        PageRequests.Add(new PageRequest(request.Method, path, request.Headers.Authorization?.ToString(), body));
        return request.Method == HttpMethod.Get
            ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"items":[]}""", Encoding.UTF8, "application/json"),
            }
            : new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent("""{"id":42}""", Encoding.UTF8, "application/json"),
            };
    }

    internal sealed record PageRequest(HttpMethod Method, string Path, string? Authorization, string? Body);
}