using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentPlatform.WorkManagement.Domain;

namespace AgentPlatform.ControlPlane.Api.Auth;

/// <summary>
/// Self-contained HMAC-signed bearer sessions for the standalone edition: <c>awp1.&lt;payload&gt;.&lt;signature&gt;</c>
/// where both segments are base64url. The signing key lives at <c>&lt;Platform:DataDirectory&gt;/session.key</c>
/// and is generated once, so sessions survive restarts without a server-side store. Crew-connected
/// deployments never mint these tokens: Windshift issues and vouches for its own credentials.
/// </summary>
public sealed class SessionTokens
{
    internal const string Prefix = "awp1.";
    internal static readonly TimeSpan Lifetime = TimeSpan.FromHours(12);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly byte[] _key;

    public SessionTokens(string directory)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "session.key");
        if (File.Exists(path))
        {
            _key = Convert.FromBase64String(File.ReadAllText(path).Trim());
        }
        else
        {
            _key = RandomNumberGenerator.GetBytes(32);
            File.WriteAllText(path, Convert.ToBase64String(_key));
        }
    }

    public string Issue(LocalUser user, string tenant, IReadOnlyList<string> roles, bool systemAdmin)
    {
        var payload = new SessionPayload(
            user.Username,
            user.DisplayName,
            tenant,
            roles,
            systemAdmin,
            DateTimeOffset.UtcNow.Add(Lifetime).ToUnixTimeSeconds());
        var encoded = Encode(JsonSerializer.SerializeToUtf8Bytes(payload));
        return Prefix + encoded + "." + Encode(Sign(encoded));
    }

    public bool TryValidate(string token, out SessionPrincipal principal)
    {
        principal = null!;
        if (!token.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var parts = token[Prefix.Length..].Split('.');
        if (parts.Length != 2)
        {
            return false;
        }

        try
        {
            var payloadBytes = Decode(parts[0]);
            var signature = Decode(parts[1]);
            if (!CryptographicOperations.FixedTimeEquals(Sign(parts[0]), signature))
            {
                return false;
            }

            var payload = JsonSerializer.Deserialize<SessionPayload>(payloadBytes, Json);
            if (payload is null || payload.ExpiresAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            {
                return false;
            }

            principal = new SessionPrincipal(payload.Subject, payload.DisplayName, payload.Tenant, payload.Roles, payload.SystemAdmin);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private byte[] Sign(string encodedPayload)
    {
        using var hmac = new HMACSHA256(_key);
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(encodedPayload));
    }

    private static string Encode(byte[] bytes) => Convert.ToBase64String(bytes)
        .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private static byte[] Decode(string value) => Convert.FromBase64String(
        value.Replace('-', '+').Replace('_', '/') + new string('=', (4 - value.Length % 4) % 4));

    private sealed record SessionPayload(
        [property: JsonPropertyName("sub")] string Subject,
        [property: JsonPropertyName("name")] string DisplayName,
        [property: JsonPropertyName("tenant")] string Tenant,
        [property: JsonPropertyName("roles")] IReadOnlyList<string> Roles,
        [property: JsonPropertyName("sys")] bool SystemAdmin,
        [property: JsonPropertyName("exp")] long ExpiresAt);
}

/// <summary>Validated session contents: who the bearer token stands for, their AWP roles, and the system-admin flag.</summary>
public sealed record SessionPrincipal(
    string Subject,
    string DisplayName,
    string Tenant,
    IReadOnlyList<string> Roles,
    bool SystemAdmin)
{
    public ActorKind Kind { get; init; } = ActorKind.Human;
}