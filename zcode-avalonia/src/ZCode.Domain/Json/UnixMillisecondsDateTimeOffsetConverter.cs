using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ZCode.Domain.Json;

/// <summary>
/// The Rust host projects tasks-index timestamps as Unix epoch milliseconds, while the domain
/// model uses <see cref="DateTimeOffset"/>. This converter keeps the DTO strongly typed without
/// falling back to reflection, so it stays NativeAOT-safe.
/// </summary>
public sealed class UnixMillisecondsDateTimeOffsetConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Number:
                return FromMilliseconds(reader.GetInt64());
            case JsonTokenType.String:
                var text = reader.GetString();
                if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var millis))
                {
                    return FromMilliseconds(millis);
                }

                return DateTimeOffset.TryParse(
                    text,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var parsed)
                    ? parsed
                    : default;
            case JsonTokenType.Null:
                return default;
            default:
                throw new JsonException(
                    $"Expected Unix milliseconds or an ISO timestamp, got {reader.TokenType}.");
        }
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WriteNumberValue(value.ToUnixTimeMilliseconds());

    private static DateTimeOffset FromMilliseconds(long millis) =>
        millis > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(millis) : default;
}
