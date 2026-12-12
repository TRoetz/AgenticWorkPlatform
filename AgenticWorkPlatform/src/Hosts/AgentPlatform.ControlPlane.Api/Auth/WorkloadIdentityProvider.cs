using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentPlatform.ControlPlane.Api.Auth;

/// <summary>
/// AWP's Workload Identity Provider (WAG-CONTRACT §1-§2): owns the platform's RSA signing key
/// and mints Workload Authorization Grant JWTs (typ oauth-wag+jwt, RS256) that the platform's
/// agent workloads present to Windshift's token endpoint. The keypair is created at startup -
/// independent of the feature flag - and persisted as PKCS#8 PEM plus a public JWK set so the
/// Windshift registration can be provisioned against it. RS256 signing and PEM handling are
/// hand-rolled: .NET ships no PEM import/export and the repo keeps NuGet surface minimal.
/// </summary>
public sealed class WorkloadIdentityProvider : IDisposable
{
    /// <summary>Assertion lifetime; the contract caps exp - iat at 300 seconds.</summary>
    public const int AssertionLifetimeSeconds = 300;

    /// <summary>The assertion type Windshift accepts for the jwt-bearer grant (contract §2).</summary>
    public const string WagTyp = "oauth-wag+jwt";

    /// <summary>Nickname cap from contract §2 (display only, never an authorization input).</summary>
    private const int MaxNicknameLength = 64;

    /// <summary>OID 1.2.840.113549.1.1.1 (rsaEncryption) as DER content bytes.</summary>
    private static readonly byte[] RsaEncryptionOid = [0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x01, 0x01];

    /// <summary>Indented JSON for the persisted JWK set (a human-readable provisioning artifact).</summary>
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    /// <summary>
    /// Serializes key-material access: parallel hosts (e.g. test factories) can share one data
    /// directory, and the key/JWK files must never be read or written half-done.
    /// </summary>
    private static readonly object KeyFileGate = new();

    private readonly RSA _rsa;

    public WorkloadIdentityProvider(string keyDirectory)
    {
        lock (KeyFileGate)
        {
            Directory.CreateDirectory(keyDirectory);
            var keyPath = Path.Combine(keyDirectory, "wag-signing-key.pem");
            if (File.Exists(keyPath))
            {
                _rsa = RsaFromPkcs8Pem(File.ReadAllText(keyPath));
            }
            else
            {
                _rsa = RSA.Create(2048);
                var temporaryPath = keyPath + ".tmp";
                File.WriteAllText(temporaryPath, ToPkcs8Pem(_rsa.ExportParameters(true)));
                File.Move(temporaryPath, keyPath, overwrite: true);
            }

            var parameters = _rsa.ExportParameters(false);
            var modulus = ToBase64Url(TrimLeadingZeros(parameters.Modulus!));
            var exponent = ToBase64Url(TrimLeadingZeros(parameters.Exponent!));
            Kid = JwkThumbprint(exponent, modulus);

            // The JWK set is derived from the live key, so rewriting it at startup keeps it in
            // sync even when the key was loaded from disk; written atomically like the key.
            var jwks = new
            {
                keys = new[]
                {
                    new { kty = "RSA", use = "sig", alg = "RS256", kid = Kid, n = modulus, e = exponent },
                },
            };
            var jwksPath = Path.Combine(keyDirectory, "wag-public.jwks.json");
            var temporaryJwksPath = jwksPath + ".tmp";
            File.WriteAllText(temporaryJwksPath, JsonSerializer.Serialize(jwks, IndentedJson));
            File.Move(temporaryJwksPath, jwksPath, overwrite: true);
        }
    }

    /// <summary>Key id of the active signing key (JWK thumbprint, RFC 7638), carried in every WAG header.</summary>
    public string Kid { get; }

    /// <summary>The workload identity (sub) of an AWP agent profile (contract §1).</summary>
    public static string SubjectFor(string profileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileName);
        return "agent/awp:" + profileName;
    }

    /// <summary>
    /// Mints a WAG assertion (contract §2) for the workload identified by <paramref name="subject"/>
    /// (see <see cref="SubjectFor"/>), issued by <paramref name="issuer"/> and addressed to
    /// <paramref name="audience"/> (the Windshift base URL). Roles and scope are optional; the
    /// nickname is display-only and capped at 64 characters.
    /// </summary>
    public string SignWag(
        string issuer,
        string subject,
        string audience,
        IReadOnlyList<string>? roles = null,
        string? scope = null,
        string? nickname = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        ArgumentException.ThrowIfNullOrWhiteSpace(audience);

        var issuedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var claims = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["iss"] = issuer,
            ["sub"] = subject,
            ["aud"] = audience,
            ["iat"] = issuedAt,
            ["exp"] = issuedAt + AssertionLifetimeSeconds,
            ["jti"] = Guid.NewGuid().ToString("D"),
        };
        if (roles is { Count: > 0 })
        {
            claims["roles"] = roles;
        }

        if (!string.IsNullOrWhiteSpace(scope))
        {
            claims["scope"] = scope;
        }

        if (!string.IsNullOrWhiteSpace(nickname))
        {
            claims["nickname"] = nickname.Length > MaxNicknameLength ? nickname[..MaxNicknameLength] : nickname;
        }

        var header = JsonSerializer.SerializeToUtf8Bytes(new { typ = WagTyp, alg = "RS256", kid = Kid });
        var payload = JsonSerializer.SerializeToUtf8Bytes(claims);
        var signingInput = ToBase64Url(header) + "." + ToBase64Url(payload);
        var signature = _rsa.SignData(
            Encoding.UTF8.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return signingInput + "." + ToBase64Url(signature);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _rsa.Dispose();
    }

    /// <summary>RFC 7638 thumbprint: SHA-256 over the lexicographically ordered members, base64url-encoded.</summary>
    private static string JwkThumbprint(string exponent, string modulus)
    {
        var canonical = "{\"e\":\"" + exponent + "\",\"n\":\"" + modulus + "\"}";
        return ToBase64Url(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static string ToBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] TrimLeadingZeros(byte[] value)
    {
        var start = 0;
        while (start < value.Length && value[start] == 0)
        {
            start++;
        }

        return start == 0 ? value : value[start..];
    }

    private static string ToPkcs8Pem(RSAParameters parameters)
    {
        var base64 = Convert.ToBase64String(ToPkcs8Der(parameters));
        var pem = new StringBuilder("-----BEGIN PRIVATE KEY-----").Append('\n');
        for (var offset = 0; offset < base64.Length; offset += 64)
        {
            pem.Append(base64, offset, Math.Min(64, base64.Length - offset)).Append('\n');
        }

        pem.Append("-----END PRIVATE KEY-----").Append('\n');
        return pem.ToString();
    }

    /// <summary>
    /// PrivateKeyInfo ::= SEQUENCE { version, AlgorithmIdentifier (rsaEncryption), OCTET STRING
    /// holding the PKCS#1 RSAPrivateKey } — encoded by hand because .NET has no PEM export.
    /// </summary>
    private static byte[] ToPkcs8Der(RSAParameters parameters)
    {
        var rsaPrivateKey = DerSequence(
            DerInteger([0x00]),
            DerInteger(parameters.Modulus!),
            DerInteger(parameters.Exponent!),
            DerInteger(parameters.D!),
            DerInteger(parameters.P!),
            DerInteger(parameters.Q!),
            DerInteger(parameters.DP!),
            DerInteger(parameters.DQ!),
            DerInteger(parameters.InverseQ!));
        var algorithmIdentifier = DerSequence(DerTlv(0x06, RsaEncryptionOid), new byte[] { 0x05, 0x00 });
        return DerSequence(DerInteger([0x00]), algorithmIdentifier, DerTlv(0x04, rsaPrivateKey));
    }

    private static byte[] DerSequence(params byte[][] elements)
    {
        var content = new byte[elements.Sum(element => element.Length)];
        var offset = 0;
        foreach (var element in elements)
        {
            element.CopyTo(content, offset);
            offset += element.Length;
        }

        return DerTlv(0x30, content);
    }

    private static byte[] DerTlv(byte tag, byte[] content)
    {
        if (content.Length < 0x80)
        {
            return [tag, (byte)content.Length, .. content];
        }

        var lengthBytes = new List<byte>();
        for (var remaining = content.Length; remaining > 0; remaining >>= 8)
        {
            lengthBytes.Insert(0, (byte)(remaining & 0xFF));
        }

        var lengthPrefix = new byte[lengthBytes.Count + 1];
        lengthPrefix[0] = (byte)(0x80 | lengthBytes.Count);
        lengthBytes.CopyTo(lengthPrefix, 1);
        var der = new byte[lengthPrefix.Length + content.Length + 1];
        der[0] = tag;
        lengthPrefix.CopyTo(der, 1);
        content.CopyTo(der, 1 + lengthPrefix.Length);
        return der;
    }

    /// <summary>
    /// DER INTEGER from a big-endian unsigned RSA value: leading zeros are stripped and a 0x00
    /// pad is prepended when the high bit is set, so the value stays positive.
    /// </summary>
    private static byte[] DerInteger(byte[] value)
    {
        var trimmed = TrimLeadingZeros(value);
        if (trimmed.Length == 0)
        {
            trimmed = [0x00];
        }

        byte[] content = (trimmed[0] & 0x80) != 0 ? [0x00, .. trimmed] : trimmed;
        return DerTlv(0x02, content);
    }

    private static RSA RsaFromPkcs8Pem(string pem)
    {
        var der = PemDecode(pem);
        var offset = 0;
        var outerTag = ReadTlv(der, ref offset, out var outer);
        if (outerTag != 0x30 || offset != der.Length)
        {
            throw new CryptographicException("wag-signing-key.pem does not hold a PKCS#8 PrivateKeyInfo");
        }

        var inner = 0;
        var versionTag = ReadTlv(outer, ref inner, out var version);
        if (versionTag != 0x02 || version.Length != 1 || version[0] != 0)
        {
            throw new CryptographicException("unsupported PKCS#8 version");
        }

        var algorithmTag = ReadTlv(outer, ref inner, out var algorithm);
        var algorithmOffset = 0;
        var oidTag = ReadTlv(algorithm, ref algorithmOffset, out var oid);
        if (algorithmTag != 0x30 || oidTag != 0x06 || !oid.SequenceEqual(RsaEncryptionOid))
        {
            throw new CryptographicException("wag-signing-key.pem does not hold an RSA (rsaEncryption) key");
        }

        var keyTag = ReadTlv(outer, ref inner, out var privateKeyDer);
        if (keyTag != 0x04 || inner != outer.Length)
        {
            throw new CryptographicException("malformed PKCS#8 PrivateKeyInfo");
        }

        var rsa = RSA.Create();
        rsa.ImportParameters(ParsePkcs1PrivateKey(privateKeyDer));
        return rsa;
    }

    /// <summary>
    /// RSAPrivateKey ::= SEQUENCE { version, modulus, publicExponent, privateExponent, prime1,
    /// prime2, exponent1, exponent2, coefficient } — all DER INTEGERs, big-endian.
    /// </summary>
    private static RSAParameters ParsePkcs1PrivateKey(ReadOnlySpan<byte> der)
    {
        var offset = 0;
        var tag = ReadTlv(der, ref offset, out var sequence);
        if (tag != 0x30 || offset != der.Length)
        {
            throw new CryptographicException("malformed PKCS#1 RSAPrivateKey");
        }

        var inner = 0;
        var version = ReadPkcs1Integer(sequence, ref inner);
        // The DER integer zero (0x00) arrives empty after leading-zero trimming.
        if (version.Length > 1 || (version.Length == 1 && version[0] != 0))
        {
            throw new CryptographicException("unsupported RSAPrivateKey version");
        }

        return new RSAParameters
        {
            Modulus = ReadPkcs1Integer(sequence, ref inner),
            Exponent = ReadPkcs1Integer(sequence, ref inner),
            D = ReadPkcs1Integer(sequence, ref inner),
            P = ReadPkcs1Integer(sequence, ref inner),
            Q = ReadPkcs1Integer(sequence, ref inner),
            DP = ReadPkcs1Integer(sequence, ref inner),
            DQ = ReadPkcs1Integer(sequence, ref inner),
            InverseQ = ReadPkcs1Integer(sequence, ref inner),
        };
    }

    private static byte[] ReadPkcs1Integer(ReadOnlySpan<byte> der, ref int offset)
    {
        var tag = ReadTlv(der, ref offset, out var content);
        if (tag != 0x02)
        {
            throw new CryptographicException("malformed PKCS#1 RSAPrivateKey integer");
        }

        return TrimLeadingZeros(content.ToArray());
    }

    private static byte ReadTlv(ReadOnlySpan<byte> der, ref int offset, out ReadOnlySpan<byte> content)
    {
        if ((uint)offset >= (uint)der.Length)
        {
            throw new CryptographicException("truncated DER element");
        }

        var tag = der[offset];
        var cursor = offset + 1;
        if ((uint)cursor >= (uint)der.Length)
        {
            throw new CryptographicException("truncated DER length");
        }

        var firstLengthByte = der[cursor];
        cursor++;
        int contentLength = firstLengthByte;
        if ((firstLengthByte & 0x80) != 0)
        {
            var lengthBytes = firstLengthByte & 0x7F;
            if (lengthBytes == 0 || (uint)cursor + lengthBytes > (uint)der.Length)
            {
                throw new CryptographicException("malformed DER length");
            }

            var longForm = 0;
            for (var i = 0; i < lengthBytes; i++)
            {
                longForm = (longForm << 8) | der[cursor + i];
            }

            contentLength = longForm;
            cursor += lengthBytes;
        }

        if ((uint)(cursor + contentLength) > (uint)der.Length)
        {
            throw new CryptographicException("truncated DER content");
        }

        offset = cursor + contentLength;
        content = der.Slice(cursor, contentLength);
        return tag;
    }

    private static byte[] PemDecode(string pem)
    {
        var builder = new StringBuilder();
        foreach (var rawLine in pem.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '-')
            {
                continue;
            }

            builder.Append(line);
        }

        try
        {
            return Convert.FromBase64String(builder.ToString());
        }
        catch (FormatException ex)
        {
            throw new CryptographicException("wag-signing-key.pem is not valid PEM base64", ex);
        }
    }
}