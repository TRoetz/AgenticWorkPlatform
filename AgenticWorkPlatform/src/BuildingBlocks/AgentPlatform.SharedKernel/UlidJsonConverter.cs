using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentPlatform.SharedKernel;

public sealed class UlidJsonConverter : JsonConverter<Ulid>
{
    public override Ulid Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
    {
        JsonTokenType.String => Ulid.Parse(reader.GetString()!),
        JsonTokenType.Null => default,
        _ => throw new JsonException($"Expected a ULID string but found {reader.TokenType}."),
    };

    public override void Write(Utf8JsonWriter writer, Ulid value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(value.ToString());
    }
}
