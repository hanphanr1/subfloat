using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Settings;

public sealed class SecretTests : IDisposable
{
    private const string FixtureValue = "fixture-secret-value-0001";
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void A_secret_never_shows_its_value_as_text()
    {
        var secret = new Secret(FixtureValue);

        Assert.Equal(FixtureValue, secret.Reveal());
        Assert.DoesNotContain(FixtureValue, secret.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(FixtureValue, $"key={secret}", StringComparison.Ordinal);
    }

    [Fact]
    public void An_empty_secret_is_rejected()
    {
        Assert.Throws<ArgumentException>(() => new Secret(""));
        Assert.Throws<ArgumentNullException>(() => new Secret(null!));
    }

    [Fact]
    public void A_secret_cannot_be_serialised_or_deserialised()
    {
        Assert.Throws<NotSupportedException>(() => JsonSerializer.Serialize(new Secret(FixtureValue)));
        Assert.Throws<NotSupportedException>(() => JsonSerializer.Serialize(new Holder { Key = new Secret(FixtureValue) }));
        Assert.Throws<NotSupportedException>(() => JsonSerializer.Deserialize<Secret>("\"x\""));
    }

    [Fact]
    public void The_settings_model_has_no_secret_typed_or_secret_named_member()
    {
        var seen = new HashSet<Type>();
        var offenders = new List<string>();
        Walk(typeof(AppSettings), "", seen, offenders);

        Assert.Empty(offenders);
        Assert.Contains(typeof(TranslationEndpoint), seen);
    }

    [Fact]
    public void Serialised_settings_never_contain_a_secret()
    {
        var secrets = new InMemorySecretStore();
        secrets.Set(SecretNames.TranslationApiKey, new Secret(FixtureValue));
        AppSettings settings = SettingsSamples.FullyPopulated();
        var store = new SettingsStore(_temp.Combine("settings.json"));

        string json = SettingsJson.Serialize(settings);
        store.Save(settings);
        store.Dispose();

        Assert.True(secrets.Contains(SecretNames.TranslationApiKey));
        foreach (string text in new[] { json, File.ReadAllText(_temp.Combine("settings.json")) })
        {
            Assert.DoesNotContain(FixtureValue, text, StringComparison.Ordinal);
            Assert.DoesNotContain(PropertyNames(JsonNode.Parse(text)!), SecretNames.LooksLikeSecretName);
        }
    }

    [Fact]
    public void Secret_looking_unknown_members_are_dropped()
    {
        AppSettings settings = SettingsJson.Deserialize("""
            {
              "apiKey": "fixture-a",
              "future": { "nested": { "password": "fixture-b" } },
              "futureSafe": { "label": "kept" },
              "translation": { "endpoint": { "baseUrl": "", "authorization": "fixture-c", "timeoutMs": 8000 } },
              "overlay": { "placements": { "DISPLAY1": { "x": 0.5, "y": 0.9, "token": "fixture-d" } } }
            }
            """);

        SettingsCorrections corrections = SettingsValidator.Validate(settings);
        string json = SettingsJson.Serialize(settings);

        Assert.True(corrections.RemovedSecretLikeMembers);
        Assert.Equal(
            ["apiKey", "future", "overlay.placements.DISPLAY1.token", "translation.endpoint.authorization"],
            corrections.Order(StringComparer.Ordinal));
        Assert.DoesNotContain("fixture-", json, StringComparison.Ordinal);
        Assert.Contains("\"label\": \"kept\"", json, StringComparison.Ordinal);
        Assert.Contains("\"timeoutMs\": 8000", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Loading_a_file_with_a_plaintext_key_rewrites_it_without_the_key()
    {
        string path = _temp.Combine("settings.json");
        File.WriteAllText(path, """{ "schemaVersion": 1, "translation": { "apiKey": "fixture-plaintext" } }""");
        using var store = new SettingsStore(path);

        SettingsLoadResult result = store.Load();

        Assert.Equal(SettingsLoadStatus.Loaded, result.Status);
        Assert.DoesNotContain("fixture-plaintext", File.ReadAllText(path), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("apiKey", true)]
    [InlineData("api_key", true)]
    [InlineData("clientSecret", true)]
    [InlineData("accessToken", true)]
    [InlineData("password", true)]
    [InlineData("Authorization", true)]
    [InlineData("credentials", true)]
    [InlineData("hotkeys", false)]
    [InlineData("showHideCaptions", false)]
    [InlineData("baseUrl", false)]
    [InlineData("keyboard", false)]
    public void Recognises_secret_like_member_names(string name, bool expected)
    {
        Assert.Equal(expected, SecretNames.LooksLikeSecretName(name));
    }

    [Fact]
    public void The_in_memory_store_sets_gets_and_removes()
    {
        ISecretStore store = new InMemorySecretStore();

        Assert.False(store.TryGet(SecretNames.TranslationApiKey, out _));
        store.Set(SecretNames.TranslationApiKey, new Secret("first"));
        store.Set(SecretNames.TranslationApiKey, new Secret("second"));

        Assert.True(store.TryGet(SecretNames.TranslationApiKey, out Secret? secret));
        Assert.Equal("second", secret.Reveal());
        Assert.True(store.Contains(SecretNames.TranslationApiKey));
        Assert.True(store.Remove(SecretNames.TranslationApiKey));
        Assert.False(store.Remove(SecretNames.TranslationApiKey));
        Assert.False(store.Contains(SecretNames.TranslationApiKey));
        Assert.Throws<ArgumentException>(() => store.Set(" ", new Secret("x")));
        Assert.Throws<ArgumentNullException>(() => store.Set("name", null!));
    }

    private static void Walk(Type type, string path, HashSet<Type> seen, List<string> offenders)
    {
        if (type == typeof(Secret))
        {
            offenders.Add($"{path}: {nameof(Secret)}");
            return;
        }

        if (type.IsGenericType)
        {
            foreach (Type argument in type.GetGenericArguments())
            {
                Walk(argument, path, seen, offenders);
            }
        }

        if (type.Namespace != typeof(AppSettings).Namespace || !seen.Add(type))
        {
            return;
        }

        foreach (PropertyInfo property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (SecretNames.LooksLikeSecretName(property.Name))
            {
                offenders.Add($"{path}.{property.Name}");
            }

            Walk(property.PropertyType, $"{path}.{property.Name}", seen, offenders);
        }
    }

    private static IEnumerable<string> PropertyNames(JsonNode node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach ((string name, JsonNode? child) in obj)
                {
                    yield return name;
                    if (child is not null)
                    {
                        foreach (string nested in PropertyNames(child))
                        {
                            yield return nested;
                        }
                    }
                }

                break;
            case JsonArray array:
                foreach (JsonNode? item in array)
                {
                    if (item is not null)
                    {
                        foreach (string nested in PropertyNames(item))
                        {
                            yield return nested;
                        }
                    }
                }

                break;
        }
    }

    private sealed class Holder
    {
        public Secret? Key { get; set; }
    }
}
