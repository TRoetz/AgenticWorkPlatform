using System.Net;
using System.Text;
using System.Text.Json;
using AgentPlatform.ControlPlane.Api.Auth;
using AgentPlatform.SharedKernel;
using FluentAssertions;
using Microsoft.Extensions.Options;

namespace AgentPlatform.IntegrationTests;

/// <summary>
/// WagTokenBroker coverage (WAG-CONTRACT §3, §5): the contract form (grant_type, assertion,
/// resource) is posted to Windshift's token endpoint, tokens are cached per workload identity
/// until within 30 seconds of expiry, and every failure mode surfaces the server's error body
/// instead of falling back to the shared service credential.
/// </summary>
public sealed class WagTokenBrokerTests : IDisposable
{
    private const string BaseUrl = "http://windshift.test";
    private const string Issuer = "http://localhost:5080/wip";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "awp-wag-broker-tests", Guid.NewGuid().ToString("N"));
    private readonly WagStubHandler _handler = new();
    private readonly FakeClock _clock = new();
    private readonly WorkloadIdentityProvider _provider;

    public WagTokenBrokerTests() => _provider = new WorkloadIdentityProvider(_directory);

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
    public async Task AcquisitionPostsTheContractFormAndCachesPerSubject()
    {
        _handler.Enqueue(TokenResponse("crw_first", 300));
        _handler.Enqueue(TokenResponse("crw_second", 300));
        var broker = Broker(enabled: true);

        (await broker.AcquireTokenAsync("solution-architect", CancellationToken.None)).Should().Be("crw_first");
        (await broker.AcquireTokenAsync("solution-architect", CancellationToken.None)).Should().Be("crw_first");
        _handler.TokenCalls.Should().Be(1, "the second acquire must be served from the cache");

        (await broker.AcquireTokenAsync("developer", CancellationToken.None)).Should().Be("crw_second");
        _handler.TokenCalls.Should().Be(2, "a different profile is a different workload identity");

        _handler.LastForm!.GrantType.Should().Be(WagTokenBroker.JwtBearerGrantType);
        _handler.LastForm!.Resource.Should().Be(BaseUrl + "/");
        using var payload = DecodeAssertionPayload(_handler.LastForm.Assertion!);
        payload.RootElement.GetProperty("sub").GetString().Should().Be("agent/awp:developer");
        payload.RootElement.GetProperty("iss").GetString().Should().Be(Issuer);
        payload.RootElement.GetProperty("aud").GetString().Should().Be(BaseUrl);
        payload.RootElement.GetProperty("roles").EnumerateArray().Select(role => role.GetString()).Should().Equal("developer");
    }

    [Fact]
    public async Task TokenIsReAcquiredOnceWithinThirtySecondsOfExpiry()
    {
        _handler.Enqueue(TokenResponse("crw_first", 300));
        _handler.Enqueue(TokenResponse("crw_second", 300));
        var broker = Broker(enabled: true);

        (await broker.AcquireTokenAsync("solution-architect", CancellationToken.None)).Should().Be("crw_first");

        // 300s TTL minus the 30s refresh margin: still usable at 269s, re-acquired at 270s.
        _clock.Advance(TimeSpan.FromSeconds(300 - WagTokenBroker.RefreshMarginSeconds - 1));
        (await broker.AcquireTokenAsync("solution-architect", CancellationToken.None)).Should().Be("crw_first");
        _handler.TokenCalls.Should().Be(1);

        _clock.Advance(TimeSpan.FromSeconds(1));
        (await broker.AcquireTokenAsync("solution-architect", CancellationToken.None)).Should().Be("crw_second");
        _handler.TokenCalls.Should().Be(2);
    }

    [Fact]
    public async Task AcquisitionErrorSurfacesTheServerBodyAndCachesNothing()
    {
        var broker = Broker(enabled: true);
        var acquire = () => broker.AcquireTokenAsync("solution-architect", CancellationToken.None);

        _handler.Enqueue(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(
                """{"error":"invalid_grant","error_description":"agent holds no permission for the request"}""",
                Encoding.UTF8, "application/json"),
        });
        var first = await acquire.Should().ThrowAsync<WagTokenAcquisitionException>();
        first.Which.StatusCode.Should().Be(400);
        first.Which.ResponseBody.Should().Contain("invalid_grant");
        first.Which.Message.Should().Contain("invalid_grant");

        // Nothing is cached: a retry hits the endpoint again and fails closed again.
        _handler.Enqueue(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""{"error":"invalid_grant"}""", Encoding.UTF8, "application/json"),
        });
        (await acquire.Should().ThrowAsync<WagTokenAcquisitionException>()).Which.StatusCode.Should().Be(400);
        _handler.TokenCalls.Should().Be(2);
    }

    [Fact]
    public async Task SuccessWithoutAccessTokenFailsClosed()
    {
        _handler.Enqueue(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"token_type":"Bearer"}""", Encoding.UTF8, "application/json"),
        });
        var broker = Broker(enabled: true);

        var acquire = () => broker.AcquireTokenAsync("solution-architect", CancellationToken.None);
        var failure = await acquire.Should().ThrowAsync<WagTokenAcquisitionException>();
        failure.Which.StatusCode.Should().Be(200);
        failure.Which.ResponseBody.Should().Contain("token_type");
    }

    [Fact]
    public async Task MissingBaseUrlFailsClosed()
    {
        var broker = Broker(enabled: true, baseUrl: null);
        var acquire = () => broker.AcquireTokenAsync("solution-architect", CancellationToken.None);

        await acquire.Should().ThrowAsync<InvalidOperationException>();
        _handler.TokenCalls.Should().Be(0);
    }

    private WagTokenBroker Broker(bool enabled, string? baseUrl = BaseUrl) =>
        new(
            new StubHttpClientFactory(_handler),
            _provider,
            Options.Create(new WorkloadAuthzGrantOptions { Enabled = enabled, Issuer = Issuer }),
            Options.Create(new WindshiftOptions { Windshift = { BaseUrl = baseUrl } }),
            catalog: null,
            _clock);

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

/// <summary>Stands in for Windshift's token endpoint: answers queued responses, captures the posted form.</summary>
internal sealed class WagStubHandler : HttpMessageHandler
{
    private readonly Queue<HttpResponseMessage> _responses = new();

    public int TokenCalls { get; private set; }

    public TokenForm? LastForm { get; private set; }

    public void Enqueue(HttpResponseMessage response) => _responses.Enqueue(response);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        TokenCalls++;
        LastForm = TokenForm.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
        return _responses.Count > 0
            ? _responses.Dequeue()
            : new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("""{"error":"server_error"}""", Encoding.UTF8, "application/json"),
            };
    }

    internal sealed record TokenForm(string? GrantType, string? Assertion, string? Resource)
    {
        /// <summary>Parses the URL-encoded form body that FormUrlEncodedContent produced.</summary>
        public static TokenForm Parse(string body)
        {
            string? ValueOf(string name) => body.Split('&')
                .Select(pair => pair.Split('=', 2))
                .Where(kv => kv.Length == 2 && Uri.UnescapeDataString(kv[0]) == name)
                .Select(kv => Uri.UnescapeDataString(kv[1]))
                .FirstOrDefault();

            return new TokenForm(ValueOf("grant_type"), ValueOf("assertion"), ValueOf("resource"));
        }
    }
}

/// <summary>Deterministic clock for cache-expiry coverage.</summary>
internal sealed class FakeClock : IClock
{
    public DateTimeOffset UtcNow { get; private set; } = new(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);

    public void Advance(TimeSpan delta) => UtcNow = UtcNow.Add(delta);
}