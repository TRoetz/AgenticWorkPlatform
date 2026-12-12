using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentPlatform.ControlPlane.Api.Auth;
using FluentAssertions;

namespace AgentPlatform.IntegrationTests;

/// <summary>
/// Workload Identity Provider coverage (WAG-CONTRACT §2): the RSA signing key is persisted
/// as PKCS#8 PEM plus a public JWK set, survives provider reload, and minted WAGs carry the
/// contract's header (typ oauth-wag+jwt, RS256, kid) and claims, with signatures that verify
/// against the published public key - exactly what Windshift does.
/// </summary>
public sealed class WorkloadIdentityProviderTests : IDisposable
{
    private const string Issuer = "http://localhost:5080/wip";
    private const string Audience = "http://localhost:8085";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "awp-wag-provider-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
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
    public void StartupPersistsSigningKeyAndPublicJwkSet()
    {
        using var provider = new WorkloadIdentityProvider(_directory);

        var pem = File.ReadAllText(Path.Combine(_directory, "wag-signing-key.pem"));
        pem.Should().StartWith("-----BEGIN PRIVATE KEY-----");
        pem.Should().Contain("-----END PRIVATE KEY-----");

        using var jwks = JsonDocument.Parse(File.ReadAllText(Path.Combine(_directory, "wag-public.jwks.json")));
        var key = jwks.RootElement.GetProperty("keys")[0];
        key.GetProperty("kty").GetString().Should().Be("RSA");
        key.GetProperty("use").GetString().Should().Be("sig");
        key.GetProperty("alg").GetString().Should().Be("RS256");
        key.GetProperty("kid").GetString().Should().Be(provider.Kid);
        key.GetProperty("n").GetString().Should().NotBeNullOrWhiteSpace();
        key.GetProperty("e").GetString().Should().Be("AQAB");
    }

    [Fact]
    public void ReloadedProviderUsesThePersistedKey()
    {
        string kid;
        using (var first = new WorkloadIdentityProvider(_directory))
        {
            kid = first.Kid;
            first.SignWag(Issuer, WorkloadIdentityProvider.SubjectFor("solution-architect"), Audience)
                .Should().NotBeNullOrWhiteSpace();
        }

        using var reloaded = new WorkloadIdentityProvider(_directory);
        reloaded.Kid.Should().Be(kid);
        VerifyWithPublishedPublicKey(reloaded.SignWag(Issuer, WorkloadIdentityProvider.SubjectFor("solution-architect"), Audience))
            .Should().BeTrue("the reloaded key must be bit-identical to the persisted one");
    }

    [Fact]
    public void SignedWagCarriesContractHeaderAndClaims()
    {
        using var provider = new WorkloadIdentityProvider(_directory);
        var jwt = provider.SignWag(
            Issuer,
            WorkloadIdentityProvider.SubjectFor("solution-architect"),
            Audience,
            roles: ["solution-architect"],
            scope: "pages:read pages:write",
            nickname: "Solution Architect");

        var segments = jwt.Split('.');
        segments.Should().HaveCount(3);

        using var header = DecodeSegment(jwt, 0);
        header.RootElement.GetProperty("typ").GetString().Should().Be("oauth-wag+jwt");
        header.RootElement.GetProperty("alg").GetString().Should().Be("RS256");
        header.RootElement.GetProperty("kid").GetString().Should().Be(provider.Kid);

        using var payload = DecodeSegment(jwt, 1);
        payload.RootElement.GetProperty("iss").GetString().Should().Be(Issuer);
        payload.RootElement.GetProperty("sub").GetString().Should().Be("agent/awp:solution-architect");
        payload.RootElement.GetProperty("aud").GetString().Should().Be(Audience);
        var iat = payload.RootElement.GetProperty("iat").GetInt64();
        var exp = payload.RootElement.GetProperty("exp").GetInt64();
        (exp - iat).Should().Be(WorkloadIdentityProvider.AssertionLifetimeSeconds);
        Guid.TryParse(payload.RootElement.GetProperty("jti").GetString(), out var jti).Should().BeTrue();
        jti.Version.Should().Be(4);
        payload.RootElement.GetProperty("roles").EnumerateArray().Select(role => role.GetString()).Should().Equal("solution-architect");
        payload.RootElement.GetProperty("scope").GetString().Should().Be("pages:read pages:write");
        payload.RootElement.GetProperty("nickname").GetString().Should().Be("Solution Architect");
    }

    [Fact]
    public void SubjectFollowsTheContractFamilyFormat()
    {
        WorkloadIdentityProvider.SubjectFor("solution-architect").Should().Be("agent/awp:solution-architect");
    }

    [Fact]
    public void SignatureVerifiesAgainstThePublishedPublicKeyAndRejectsTampering()
    {
        using var provider = new WorkloadIdentityProvider(_directory);
        var jwt = provider.SignWag(Issuer, WorkloadIdentityProvider.SubjectFor("developer"), Audience, roles: ["developer"]);
        VerifyWithPublishedPublicKey(jwt).Should().BeTrue();

        // A tampered payload must not verify: the AS only trusts signatures under registered keys.
        var segments = jwt.Split('.');
        var rawPayload = DecodeSegment(jwt, 1).RootElement.GetRawText();
        var tamperedPayload = rawPayload.Replace("\"sub\":\"agent/awp:developer\"", "\"sub\":\"agent/awp:admin\"");
        tamperedPayload.Should().NotBe(rawPayload);
        var tampered = segments[0] + "." + ToBase64Url(Encoding.UTF8.GetBytes(tamperedPayload)) + "." + segments[2];
        VerifyWithPublishedPublicKey(tampered).Should().BeFalse();
    }

    /// <summary>Verifies a WAG's signature against the public key published in wag-public.jwks.json.</summary>
    private bool VerifyWithPublishedPublicKey(string jwt)
    {
        var segments = jwt.Split('.');
        segments.Should().HaveCount(3);
        using var jwks = JsonDocument.Parse(File.ReadAllText(Path.Combine(_directory, "wag-public.jwks.json")));
        var key = jwks.RootElement.GetProperty("keys")[0];
        using var rsa = RSA.Create();
        rsa.ImportParameters(new RSAParameters
        {
            Modulus = FromBase64Url(key.GetProperty("n").GetString()!),
            Exponent = FromBase64Url(key.GetProperty("e").GetString()!),
        });
        var signingInput = Encoding.UTF8.GetBytes(segments[0] + "." + segments[1]);
        return rsa.VerifyData(signingInput, FromBase64Url(segments[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    private static JsonDocument DecodeSegment(string jwt, int index) =>
        JsonDocument.Parse(FromBase64Url(jwt.Split('.')[index]));

    private static byte[] FromBase64Url(string value)
    {
        var padded = value.PadRight(value.Length + (4 - value.Length % 4) % 4, '=');
        return Convert.FromBase64String(padded.Replace('-', '+').Replace('_', '/'));
    }

    private static string ToBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}