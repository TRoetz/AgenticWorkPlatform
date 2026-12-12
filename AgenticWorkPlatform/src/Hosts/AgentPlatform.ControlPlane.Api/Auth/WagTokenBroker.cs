using System.Collections.Concurrent;
using System.Text.Json;
using AgentPlatform.ControlPlane.Api.AgentCatalog;
using AgentPlatform.SharedKernel;
using Microsoft.Extensions.Options;

namespace AgentPlatform.ControlPlane.Api.Auth;

/// <summary>
/// Acquires and caches Workload Authorization Grant access tokens (WAG-CONTRACT §3, §5): signs
/// a WAG for the workload through <see cref="WorkloadIdentityProvider"/>, POSTs it to
/// Windshift's token endpoint, and caches the returned access token per workload identity until
/// at most 30 seconds remain. Fails closed: any token-endpoint error surfaces as
/// <see cref="WagTokenAcquisitionException"/> carrying the server's error body, and the shared
/// service credential is never used while the flag is ON.
/// </summary>
public sealed class WagTokenBroker
{
    /// <summary>The RFC 8693 jwt-bearer grant type Windshift answers for WAGs (contract §3).</summary>
    public const string JwtBearerGrantType = "urn:ietf:params:oauth:grant-type:jwt-bearer";

    /// <summary>Re-acquire once a cached token has at most this many seconds left (contract §5).</summary>
    public const int RefreshMarginSeconds = 30;

    private const string TokenPath = "/api/oauth/token";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly WorkloadIdentityProvider _identityProvider;
    private readonly WorkloadAuthzGrantOptions _options;
    private readonly WindshiftOptions _windshiftOptions;
    private readonly AgentCatalogStore? _catalog;
    private readonly IClock _clock;
    private readonly ConcurrentDictionary<string, CachedToken> _cache = new(StringComparer.Ordinal);

    public WagTokenBroker(
        IHttpClientFactory httpClientFactory,
        WorkloadIdentityProvider identityProvider,
        IOptions<WorkloadAuthzGrantOptions> options,
        IOptions<WindshiftOptions> windshiftOptions,
        AgentCatalogStore? catalog,
        IClock clock)
    {
        _httpClientFactory = httpClientFactory;
        _identityProvider = identityProvider;
        _options = options.Value;
        _windshiftOptions = windshiftOptions.Value;
        _catalog = catalog;
        _clock = clock;
    }

    /// <summary>True when the Workload Authorization Grant feature flag is ON.</summary>
    public bool Enabled => _options.Enabled;

    /// <summary>
    /// Returns a Windshift access token for the agent profile <paramref name="profileName"/>,
    /// minting a fresh WAG exchange when the cache holds no usable token (empty, or within
    /// <see cref="RefreshMarginSeconds"/> of expiry). Throws
    /// <see cref="WagTokenAcquisitionException"/> when Windshift rejects the WAG - callers must
    /// not fall back to the shared service credential.
    /// </summary>
    public async Task<string> AcquireTokenAsync(string profileName, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileName);
        var subject = WorkloadIdentityProvider.SubjectFor(profileName);
        if (_cache.TryGetValue(subject, out var cached) && cached.ExpiresAt > _clock.UtcNow)
        {
            return cached.Token;
        }

        var (token, expiresInSeconds) = await RequestTokenAsync(subject, profileName, cancellationToken).ConfigureAwait(false);
        var remaining = Math.Max(1, expiresInSeconds - RefreshMarginSeconds);
        _cache[subject] = new CachedToken(token, _clock.UtcNow.AddSeconds(remaining));
        return token;
    }

    private async Task<(string Token, int ExpiresInSeconds)> RequestTokenAsync(
        string subject, string profileName, CancellationToken cancellationToken)
    {
        var baseUrl = _windshiftOptions.Windshift.BaseUrl;
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new InvalidOperationException(
                "The Workload Authorization Grant flag is ON but Identity:Windshift:BaseUrl is not configured.");
        }

        var assertion = _identityProvider.SignWag(
            _options.Issuer,
            subject,
            baseUrl,
            roles: [profileName],
            nickname: ResolveNickname(profileName));

        var client = _httpClientFactory.CreateClient("windshift-wag");
        using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl.TrimEnd('/') + TokenPath);
        request.Content = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("grant_type", JwtBearerGrantType),
            new KeyValuePair<string, string>("assertion", assertion),
            new KeyValuePair<string, string>("resource", baseUrl.TrimEnd('/') + "/"),
        ]);

        using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new WagTokenAcquisitionException((int)response.StatusCode, body);
        }

        var accessToken = string.Empty;
        var expiresIn = WorkloadIdentityProvider.AssertionLifetimeSeconds;
        try
        {
            using var parsed = JsonDocument.Parse(body);
            if (parsed.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (parsed.RootElement.TryGetProperty("access_token", out var tokenElement))
                {
                    accessToken = tokenElement.GetString() ?? string.Empty;
                }

                if (parsed.RootElement.TryGetProperty("expires_in", out var expiresElement)
                    && expiresElement.TryGetInt32(out var seconds) && seconds > 0)
                {
                    expiresIn = seconds;
                }
            }
        }
        catch (JsonException)
        {
            // An unusable envelope falls through: the empty access token fails closed below.
        }

        if (accessToken.Length == 0)
        {
            throw new WagTokenAcquisitionException((int)response.StatusCode, body);
        }

        return (accessToken, expiresIn);
    }

    /// <summary>
    /// The profile's catalog display name as the assertion nickname (contract §2: display only,
    /// never an authorization input, capped at 64 characters).
    /// </summary>
    private string? ResolveNickname(string profileName)
    {
        var name = _catalog?.Get(profileName)?.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        return name.Length > 64 ? name[..64] : name;
    }

    private sealed record CachedToken(string Token, DateTimeOffset ExpiresAt);
}

/// <summary>
/// Windshift's token endpoint rejected a WAG (or answered without a usable token). Carries the
/// server's error body so the failure is attributable (contract §3 error shapes); thrown instead
/// of silently falling back to the shared service credential.
/// </summary>
public sealed class WagTokenAcquisitionException(int statusCode, string responseBody)
    : Exception($"Windshift WAG token acquisition failed ({statusCode}): {Truncate(responseBody)}")
{
    /// <summary>HTTP status the token endpoint answered with (200 when the envelope was unusable).</summary>
    public int StatusCode { get; } = statusCode;

    /// <summary>The token endpoint's response body, kept for attribution.</summary>
    public string ResponseBody { get; } = responseBody;

    private static string Truncate(string body) => body.Length <= 500 ? body : body[..500] + "...";
}