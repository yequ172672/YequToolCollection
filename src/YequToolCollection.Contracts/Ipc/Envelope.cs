using System.Text.Json;
using System.Text.Json.Serialization;

namespace YequToolCollection.Contracts.Ipc;

public sealed record Envelope(int Version, string Type, string? Id = null, string? ReplyTo = null,
    JsonElement? Payload = null)
{
    public const int ProtocolVersion = 1;
    public const int MaximumFrameSize = 1_048_576;

    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = false
    };

    public bool IsValid() => Version == ProtocolVersion && ValidToken(Type) &&
        (Id is null || ValidToken(Id)) && (ReplyTo is null || ValidToken(ReplyTo) && Id is null) &&
        (Payload is null || Payload.Value.ValueKind == JsonValueKind.Object);

    private static bool ValidToken(string? token) => token is { Length: > 0 and <= 128 } &&
        token.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');

    public static Envelope Create<T>(string type, T payload, string? id = null, string? replyTo = null) =>
        new(ProtocolVersion, type, id, replyTo, JsonSerializer.SerializeToElement(payload, Json));

    public T ReadPayload<T>() => Payload is { } payload && payload.Deserialize<T>(Json) is { } value
        ? value : throw new JsonException($"Missing payload for '{Type}'.");
}
