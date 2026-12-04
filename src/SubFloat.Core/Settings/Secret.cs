using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SubFloat.Core.Settings;

/// <summary>
/// A secret value such as an API key. It prints as a placeholder, hides its backing field from debugger expansion,
/// and refuses JSON serialisation in both directions so it cannot end up in <c>settings.json</c> or a log by
/// accident. Read it with <see cref="Reveal"/> only at the point of use (e.g. building an authorization header).
/// Persistent <see cref="ISecretStore"/> implementations (such as the Windows DPAPI store) must own and zero any
/// mutable byte/char buffers used during protection and unprotection.
/// </summary>
[DebuggerDisplay("Secret(***)")]
[JsonConverter(typeof(SecretJsonConverter))]
public sealed class Secret
{
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly string _value;

    public Secret(string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(value);
        _value = value;
    }

    public string Reveal() => _value;

    public override string ToString() => "Secret(***)";

    private sealed class SecretJsonConverter : JsonConverter<Secret>
    {
        public override Secret Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException("Secrets are not read from JSON; use ISecretStore.");

        public override void Write(Utf8JsonWriter writer, Secret value, JsonSerializerOptions options) =>
            throw new NotSupportedException("Secrets are not written to JSON; use ISecretStore.");
    }
}
