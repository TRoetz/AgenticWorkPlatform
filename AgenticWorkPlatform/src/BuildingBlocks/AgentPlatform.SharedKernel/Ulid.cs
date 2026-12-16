using System.Security.Cryptography;

namespace AgentPlatform.SharedKernel;

/// <summary>Lexicographically sortable 128-bit identifier (48-bit timestamp + 80-bit randomness), Crockford base32.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(UlidJsonConverter))]
public readonly record struct Ulid : IComparable<Ulid>, IEquatable<Ulid>
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private readonly string? _value;

    private Ulid(string value) => _value = value;

    public static Ulid Empty => new(new string('0', 26));

    public static Ulid New(DateTimeOffset timestamp)
    {
        Span<byte> bytes = stackalloc byte[16];
        var ms = (ulong)timestamp.ToUnixTimeMilliseconds();
        for (var i = 0; i < 6; i++)
        {
            bytes[i] = (byte)(ms >> (8 * (5 - i)));
        }

        RandomNumberGenerator.Fill(bytes[6..]);

        // 128 bits -> 26 chars (2 leading pad bits).
        var chars = new char[26];
        var bitBuffer = new System.Numerics.BigInteger(bytes, isUnsigned: true, isBigEndian: true);
        for (var i = 25; i >= 0; i--)
        {
            chars[i] = Alphabet[(int)(bitBuffer & 31)];
            bitBuffer >>= 5;
        }

        return new Ulid(new string(chars));
    }

    public static Ulid Parse(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var upper = value.ToUpperInvariant();
        if (upper.Length != 26 || upper.Any(c => !Alphabet.Contains(c, StringComparison.Ordinal)) || upper[0] > '7')
        {
            throw new FormatException("Invalid ULID.");
        }

        return new Ulid(upper);
    }

    public static bool TryParse(string? value, out Ulid result)
    {
        try
        {
            result = Parse(value!);
            return true;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            result = default;
            return false;
        }
    }

    public int CompareTo(Ulid other) => string.CompareOrdinal(_value ?? Empty._value, other._value ?? Empty._value);

    public static bool operator <(Ulid left, Ulid right) => left.CompareTo(right) < 0;

    public static bool operator <=(Ulid left, Ulid right) => left.CompareTo(right) <= 0;

    public static bool operator >(Ulid left, Ulid right) => left.CompareTo(right) > 0;

    public static bool operator >=(Ulid left, Ulid right) => left.CompareTo(right) >= 0;

    public override string ToString() => _value ?? Empty._value!;

    /// <summary>Default(Ulid) and <see cref="Empty"/> are the same identifier; compare normalized values, not backing strings.</summary>
    public bool Equals(Ulid other) => string.Equals(_value ?? Empty._value, other._value ?? Empty._value, StringComparison.Ordinal);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode((_value ?? Empty._value)!);
}
