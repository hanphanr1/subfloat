using System.Text;
using System.Text.Json.Nodes;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Settings;

/// <summary>
/// Property-style probe: every credential-carrying payload from review LC-49 r2, in every document shape and every
/// kind of damage, is pushed through every write path (Save, ScheduleSave + Flush, the Load write-back, and the
/// <c>.bad</c> recovery). The placeholder must never appear in any file under the settings directory.
/// </summary>
[Collection(SettingsIoCollection.Name)]
public sealed class SettingsLeakProbeTests : IDisposable
{
    private const string Marker = "SUBFLOAT_SECRET_PLACEHOLDER_9F3A";

    private static readonly string[] UrlPayloads =
    [
        $"https://user:{Marker}@api.example.com/v1",
        $"https://:{Marker}@api.example.com/v1",
        $"user:{Marker}@api.example.com/v1",
        $"//user:{Marker}@api.example.com/v1",
        $"api.example.com/v1?api_key={Marker}",
        $"https://api.example.com/v1?api_key={Marker}",
        $"https://api.example.com/v1?API_KEY={Marker}",
        $"https://api.example.com/v1?api%5Fkey={Marker}",
        $"https://api.example.com/v1?key={Marker}",
        $"https://api.example.com/v1?token={Marker}",
        $"https://api.example.com/v1?access_token={Marker}",
        $"https://api.example.com/v1?x-api-key={Marker}",
        $"https://api.example.com/v1#access_token={Marker}",
        $"https://api.example.com/v1?auth={Marker}",
        $"https://api.example.com/v1?sig={Marker}",
        $"https://api.example.com/v1?signature={Marker}",
        $"https://api.example.com/v1?client_token={Marker}",
        $"https://api.example.com/v1?mode=fast&password={Marker}",
        $"wss://user:{Marker}@api.example.com/v1",
        $"wss://api.example.com/{Marker}",
        $"http:\\\\user:{Marker}@api.example.com/v1",
    ];

    private readonly TempDirectory _temp = new();
    private int _case;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void The_placeholder_never_reaches_any_file_through_any_write_path()
    {
        var leaks = new List<string>();
        int documents = 0;
        foreach ((string name, string json) in Documents())
        {
            documents++;
            ProbeLoad($"load {name}", json, leaks);
            ProbeSave($"save {name}", json, scheduled: false, leaks);
            ProbeSave($"schedule {name}", json, scheduled: true, leaks);
            foreach ((string damage, string corrupt) in Damaged(json))
            {
                ProbeLoad($"load {damage} {name}", corrupt, leaks);
            }
        }

        Assert.True(documents > 80, $"only {documents} documents were probed");
        Assert.Empty(leaks);
    }

    [Fact]
    public void An_oversized_file_carrying_the_placeholder_leaves_it_out_of_the_backup()
    {
        var leaks = new List<string>();
        string padded = $$"""{ "apiKey": "{{Marker}}", "pad": "{{new string('x', SettingsStore.MaxFileBytes)}}" }""";
        ProbeLoad("oversized", padded, leaks, expectRecovered: true);
        Assert.Empty(leaks);
    }

    private static IEnumerable<(string Name, string Json)> Documents()
    {
        foreach (string url in UrlPayloads)
        {
            yield return ($"v1 baseUrl {url}", Doc(1, new JsonObject
            {
                ["translation"] = new JsonObject { ["endpoint"] = new JsonObject { ["baseUrl"] = url } },
            }));
            yield return ($"v0 baseUrl {url}", Doc(null, new JsonObject
            {
                ["fontSize"] = 30,
                ["translation"] = new JsonObject { ["endpoint"] = new JsonObject { ["baseUrl"] = url } },
            }));
            yield return ($"v1 licenceUrl {url}", Doc(1, new JsonObject
            {
                ["licenceAcceptances"] = new JsonArray(new JsonObject { ["modelId"] = "m", ["licence"] = "MIT", ["licenceUrl"] = url }),
            }));
            yield return ($"v1 unknown url member {url}", Doc(1, new JsonObject
            {
                ["translation"] = new JsonObject { ["endpoint"] = new JsonObject { ["baseUrl"] = "", ["fallbackUrl"] = url } },
            }));
        }

        yield return ("translation.apiKey", Doc(1, new JsonObject { ["translation"] = new JsonObject { ["apiKey"] = Marker } }));
        yield return ("translation.clientToken", Doc(1, new JsonObject { ["translation"] = new JsonObject { ["clientToken"] = Marker } }));
        yield return ("future.password", Doc(1, new JsonObject { ["future"] = new JsonObject { ["password"] = Marker } }));
        yield return ("future.nested.password", Doc(1, new JsonObject
        {
            ["future"] = new JsonObject { ["label"] = "kept?", ["nested"] = new JsonObject { ["password"] = Marker } },
        }));
        yield return ("v0 apiKey", Doc(null, new JsonObject { ["fontSize"] = 30, ["apiKey"] = Marker }));
        yield return ("root token", Doc(1, new JsonObject { ["token"] = Marker }));
        yield return ("member named with the placeholder", Doc(1, new JsonObject { [Marker] = 1 }));
        yield return ("endpoint authorization", Doc(1, new JsonObject
        {
            ["translation"] = new JsonObject { ["endpoint"] = new JsonObject { ["baseUrl"] = "", ["authorization"] = $"Bearer {Marker}" } },
        }));
        yield return ("discarded glossary entry", Doc(1, new JsonObject
        {
            ["translation"] = new JsonObject
            {
                ["glossary"] = new JsonArray(new JsonObject { ["source"] = "", ["target"] = "x", ["apiKey"] = Marker }),
            },
        }));
        yield return ("kept glossary entry", Doc(1, new JsonObject
        {
            ["translation"] = new JsonObject
            {
                ["glossary"] = new JsonArray(new JsonObject { ["source"] = "a", ["target"] = "b", ["apiKey"] = Marker }),
            },
        }));
        yield return ("discarded licence entry", Doc(1, new JsonObject
        {
            ["licenceAcceptances"] = new JsonArray(new JsonObject { ["modelId"] = "", ["apiKey"] = Marker }),
        }));
        yield return ("discarded placement", Doc(1, new JsonObject
        {
            ["overlay"] = new JsonObject { ["placements"] = new JsonObject { [""] = new JsonObject { ["x"] = 0.5, ["apiKey"] = Marker } } },
        }));
        yield return ("kept placement", Doc(1, new JsonObject
        {
            ["overlay"] = new JsonObject { ["placements"] = new JsonObject { ["Secretary desk"] = new JsonObject { ["x"] = 0.5, ["token"] = Marker } } },
        }));
        yield return ("gpu probe extra", Doc(1, new JsonObject
        {
            ["compute"] = new JsonObject { ["gpuProbe"] = new JsonObject { ["result"] = "Passed", ["sessionToken"] = Marker } },
        }));
    }

    private static IEnumerable<(string Name, string Json)> Damaged(string json)
    {
        string body = json.TrimStart()[1..];
        int markerAt = json.IndexOf(Marker, StringComparison.Ordinal);
        yield return ("truncated", json[..Math.Min(json.Length - 1, markerAt + Marker.Length + 2)]);
        yield return ("type-mismatch", """{ "captions": { "fontSize": "big" }, """ + body);
        yield return ("duplicate", """{ "dup": 1, "dup": 2, """ + body);
        yield return ("duplicate-value", $$"""{ "dup": "{{Marker}}", "Dup": 2, """ + body);
        yield return ("unpaired-surrogate-name", """{ "x\ud800": 1, """ + body);
        yield return ("unpaired-surrogate-duplicate", $$"""{ "d": "\ud800{{Marker}}", "d": "\udc00", """ + body);
        yield return ("unreadable-version", """{ "schemaVersion": "x", "SchemaVersion": "y", """ + body);
        yield return ("root-array", "[" + json + "]");
        yield return ("trailing-garbage", json + " {");
    }

    private static string Doc(int? version, JsonObject members)
    {
        var root = new JsonObject();
        if (version is int v)
        {
            root["schemaVersion"] = v;
        }

        foreach (string name in members.Select(pair => pair.Key).ToArray())
        {
            JsonNode? value = members[name];
            members.Remove(name);
            root[name] = value;
        }

        string json = root.ToJsonString();
        Assert.Contains(Marker, json, StringComparison.Ordinal);
        return json;
    }

    private void ProbeLoad(string name, string content, List<string> leaks, bool expectRecovered = false)
    {
        string directory = NewCaseDirectory();
        string path = Path.Combine(directory, "settings.json");
        File.WriteAllText(path, content);
        using (var store = new SettingsStore(path, TimeSpan.FromMilliseconds(1)))
        {
            SettingsLoadResult result;
            try
            {
                result = store.Load();
            }
            catch (Exception error)
            {
                leaks.Add($"{name}: Load threw {error.GetType().Name}");
                return;
            }

            if (expectRecovered && result.Status != SettingsLoadStatus.Recovered)
            {
                leaks.Add($"{name}: expected Recovered, got {result.Status}");
            }

            if (result.IsReadOnly)
            {
                Assert.Throws<SettingsReadOnlyException>(() => store.Save(result.Settings));
                Assert.Equal(content, File.ReadAllText(path));
                Assert.False(File.Exists(store.BackupPath));
                Assert.Equal(new[] { path, store.LockPath }, Directory.GetFiles(directory).Order(StringComparer.Ordinal));
                return;
            }

            // Check both the load's write-back or recovery and a subsequent save.
            CheckDirectory(name, directory, leaks);
            store.Save(result.Settings);
        }

        CheckDirectory(name, directory, leaks);
    }

    private void ProbeSave(string name, string json, bool scheduled, List<string> leaks)
    {
        string directory = NewCaseDirectory();
        string path = Path.Combine(directory, "settings.json");
        AppSettings settings;
        try
        {
            settings = SettingsJson.Bind(SettingsJson.Parse(json));
        }
        catch (SettingsFormatException)
        {
            return;
        }

        var time = new ManualTimeProvider();
        using (var store = new SettingsStore(path, TimeSpan.FromMilliseconds(10), time))
        {
            try
            {
                if (scheduled)
                {
                    store.ScheduleSave(settings);
                    time.Advance(TimeSpan.FromMilliseconds(10));
                    store.Flush();
                }
                else
                {
                    store.Save(settings);
                }
            }
            catch (ArgumentException)
            {
                // Fail-closed for a disallowed URL: nothing may have been written or left pending.
                if (store.HasPendingSave)
                {
                    leaks.Add($"{name}: a refused save stayed pending");
                }
            }
        }

        CheckDirectory(name, directory, leaks);
    }

    private string NewCaseDirectory()
    {
        string directory = _temp.Combine($"case{_case++}");
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void CheckDirectory(string name, string directory, List<string> leaks)
    {
        byte[] needle = Encoding.UTF8.GetBytes(Marker);
        foreach (string file in Directory.GetFiles(directory, "*", SearchOption.AllDirectories))
        {
            if (File.ReadAllBytes(file).AsSpan().IndexOf(needle) >= 0)
            {
                leaks.Add($"{name}: {Path.GetFileName(file)}");
            }
        }
    }
}
