using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Settings;

[Collection(SettingsIoCollection.Name)]
public sealed class SecretTests : IDisposable
{
    private const string FixtureValue = "fixture-secret-value-0001";
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void A_secret_never_shows_its_value_as_text_or_in_debugger_expansion()
    {
        var secret = new Secret(FixtureValue);

        Assert.Equal(FixtureValue, secret.Reveal());
        Assert.DoesNotContain(FixtureValue, secret.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(FixtureValue, $"key={secret}", StringComparison.Ordinal);

        DebuggerDisplayAttribute? display = typeof(Secret).GetCustomAttribute<DebuggerDisplayAttribute>();
        Assert.NotNull(display);
        Assert.DoesNotContain("_value", display.Value, StringComparison.Ordinal);

        FieldInfo? field = typeof(Secret).GetField("_value", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        DebuggerBrowsableAttribute? browsable = field.GetCustomAttribute<DebuggerBrowsableAttribute>();
        Assert.NotNull(browsable);
        Assert.Equal(DebuggerBrowsableState.Never, browsable.State);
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
            Assert.DoesNotContain(PropertyNames(JsonNode.Parse(text)!), LooksLikeSecretName);
        }
    }

    [Fact]
    public void Unknown_members_are_dropped_on_load_reported_by_name_only_and_scrubbed_from_disk()
    {
        string path = _temp.Combine("settings.json");
        File.WriteAllText(path, """
            {
              "schemaVersion": 1,
              "apiKey": "fixture-a",
              "future": { "nested": { "password": "fixture-b" } },
              "translation": { "clientToken": "fixture-c", "endpoint": { "baseUrl": "", "authorization": "fixture-d" } },
              "overlay": { "placements": { "Secretary desk": { "x": 0.5, "y": 0.9, "token": "fixture-e" } } }
            }
            """);
        using var store = new SettingsStore(path);

        SettingsLoadResult result = store.Load();

        Assert.Equal(SettingsLoadStatus.Loaded, result.Status);
        Assert.Equal(
            ["apiKey", "future", "overlay.placements.Secretary desk.token", "translation.clientToken", "translation.endpoint.authorization"],
            result.Corrections.Order(StringComparer.Ordinal));
        Assert.All(result.Corrections, correction => Assert.DoesNotContain("fixture-", correction, StringComparison.Ordinal));
        string onDisk = File.ReadAllText(path);
        Assert.DoesNotContain("fixture-", onDisk, StringComparison.Ordinal);
        Assert.Equal(SettingsJson.Serialize(result.Settings), onDisk);
        Assert.True(result.Settings.Overlay.Placements.ContainsKey("Secretary desk"));
    }

    [Fact]
    public void Direct_serialize_save_and_scheduled_save_never_write_unknown_members()
    {
        AppSettings settings = SettingsJson.Deserialize("""
            {
              "schemaVersion": 1,
              "future": { "keep": "fixture-direct-1", "nested": { "apiKey": "fixture-direct-2" } },
              "translation": { "clientToken": "fixture-direct-3" }
            }
            """);

        Assert.DoesNotContain("fixture-direct", SettingsJson.Serialize(settings), StringComparison.Ordinal);

        var time = new ManualTimeProvider();
        string immediatePath = _temp.Combine("immediate", "settings.json");
        using (var store = new SettingsStore(immediatePath, TimeSpan.FromMilliseconds(100), time))
        {
            store.Save(settings);
        }

        string scheduledPath = _temp.Combine("scheduled", "settings.json");
        using (var store = new SettingsStore(scheduledPath, TimeSpan.FromMilliseconds(100), time))
        {
            store.ScheduleSave(settings);
            time.Advance(TimeSpan.FromMilliseconds(100));
        }

        Assert.DoesNotContain("fixture-direct", File.ReadAllText(immediatePath), StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-direct", File.ReadAllText(scheduledPath), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://user:fixture-pass@example.com/v1")]
    [InlineData("https://:fixture-pass@example.com/v1")]
    [InlineData("user:fixture-pass@api.example.com/v1")]
    [InlineData("//user:fixture-pass@api.example.com/v1")]
    [InlineData("api.example.com/v1?api_key=fixture-q")]
    [InlineData("https://example.com/v1?api_key=fixture-q&mode=fast")]
    [InlineData("https://example.com/v1?key=fixture-k")]
    [InlineData("https://example.com/v1?auth=fixture-k")]
    [InlineData("https://example.com/v1?sig=fixture-k")]
    [InlineData("https://example.com/v1?client_token=fixture-k")]
    [InlineData("https://example.com/v1#access_token=fixture-t")]
    [InlineData("wss://example.com/fixture-ws")]
    [InlineData("ftp://example.com/fixture-ftp")]
    [InlineData("file:///etc/fixture-file")]
    public void Endpoint_urls_that_are_not_plain_http_urls_are_refused_on_save_and_cleared_on_load(string badUrl)
    {
        var settings = new AppSettings();
        settings.Translation.Endpoint.BaseUrl = badUrl;

        Assert.False(SettingsUrl.IsAllowed(badUrl));
        Assert.Throws<ArgumentException>(() => SettingsJson.Serialize(settings));

        string path = _temp.Combine(Guid.NewGuid().ToString("N"), "settings.json");
        using var store = new SettingsStore(path);
        Assert.Throws<ArgumentException>(() => store.Save(settings));
        Assert.Throws<ArgumentException>(() => store.ScheduleSave(settings));
        Assert.False(store.HasPendingSave);
        Assert.False(File.Exists(path));

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var file = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["translation"] = new JsonObject { ["endpoint"] = new JsonObject { ["baseUrl"] = badUrl } },
        };
        File.WriteAllText(path, file.ToJsonString());

        SettingsLoadResult loaded = store.Load();
        Assert.Equal(SettingsLoadStatus.Loaded, loaded.Status);
        Assert.Equal("", loaded.Settings.Translation.Endpoint.BaseUrl);
        Assert.Contains("translation.endpoint.baseUrl", loaded.Corrections);
        Assert.DoesNotContain("fixture-", File.ReadAllText(path), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("http://127.0.0.1:18080/v1")]
    [InlineData("https://api.example.com")]
    [InlineData("https://api.example.com/")]
    [InlineData("HTTPS://API.EXAMPLE.COM:8443/openai/v1")]
    [InlineData("http://[::1]:8080/v1")]
    public void Plain_http_urls_are_allowed(string url)
    {
        var settings = new AppSettings();
        settings.Translation.Endpoint.BaseUrl = url;

        Assert.True(SettingsUrl.IsAllowed(url));
        Assert.Equal(url, SettingsJson.Deserialize(SettingsJson.Serialize(settings)).Translation.Endpoint.BaseUrl);
    }

    [Fact]
    public void Loading_a_file_with_a_plaintext_key_rewrites_it_without_the_key()
    {
        string path = _temp.Combine("settings.json");
        File.WriteAllText(path, """{ "schemaVersion": 1, "translation": { "apiKey": "fixture-plaintext" } }""");
        using var store = new SettingsStore(path);

        SettingsLoadResult result = store.Load();

        Assert.Equal(SettingsLoadStatus.Loaded, result.Status);
        Assert.Equal(["translation.apiKey"], result.Corrections);
        Assert.DoesNotContain("fixture-plaintext", File.ReadAllText(path), StringComparison.Ordinal);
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
            if (LooksLikeSecretName(property.Name))
            {
                offenders.Add($"{path}.{property.Name}");
            }

            Walk(property.PropertyType, $"{path}.{property.Name}", seen, offenders);
        }
    }

    // Test-only guard on the schema's own member names; the product code has no name deny-list.
    private static bool LooksLikeSecretName(string name) =>
        Regex.IsMatch(name, "api[-_]?key|secret|passw(or)?d|credential|bearer|authori[sz]ation|^token$|[-_a-z]token$", RegexOptions.IgnoreCase);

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
