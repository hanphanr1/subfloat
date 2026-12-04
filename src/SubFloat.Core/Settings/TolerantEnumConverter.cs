using System.Text.Json;
using System.Text.Json.Serialization;

namespace SubFloat.Core.Settings;

/// <summary>
/// Reads enum names case-insensitively and turns an unknown name or number into an undefined value
/// instead of failing the whole document; <see cref="SettingsValidator"/> then resets it to the default.
/// </summary>
public sealed class TolerantEnumConverter<TEnum> : JsonConverter<TEnum>
    where TEnum : struct, Enum
{
    /// <summary>The value an unreadable entry becomes. It is never a declared member.</summary>
    public static TEnum Undefined { get; } = (TEnum)Enum.ToObject(typeof(TEnum), int.MinValue);

    public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.String:
                string? text = reader.GetString();
                foreach (TEnum value in Enum.GetValues<TEnum>())
                {
                    if (string.Equals(value.ToString(), text, StringComparison.OrdinalIgnoreCase))
                    {
                        return value;
                    }
                }

                return Undefined;
            case JsonTokenType.Number:
                if (reader.TryGetInt32(out int number))
                {
                    var candidate = (TEnum)Enum.ToObject(typeof(TEnum), number);
                    return Enum.IsDefined(candidate) ? candidate : Undefined;
                }

                return Undefined;
            case JsonTokenType.Null:
            case JsonTokenType.True:
            case JsonTokenType.False:
                return Undefined;
            default:
                throw new JsonException($"Expected a {typeof(TEnum).Name} name.");
        }
    }

    public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToString());
    }
}
