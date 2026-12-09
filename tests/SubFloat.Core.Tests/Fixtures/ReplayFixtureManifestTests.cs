using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace SubFloat.Core.Tests.Fixtures;

public sealed class ReplayFixtureManifestTests
{
    private const long MaxReplayDirectoryBytes = 100_000;
    private const int ExpectedWordCount = 598;
    private const int ExpectedEnvelopeBuckets = 225;
    private const long ExpectedFrameCount = 10_766_400;

    [Fact]
    public void Replay_fixture_metadata_is_compact_verified_and_has_required_attributions()
    {
        string replayDir = ResolveReplayDirectory();
        string manifestPath = Path.Combine(replayDir, "replay-manifest.json");
        string refTextPath = Path.Combine(replayDir, "nasa424_ref.txt");
        string envelopePath = Path.Combine(replayDir, "nasa424_envelope.json");
        string provenancePath = Path.Combine(replayDir, "PROVENANCE.md");

        Assert.True(File.Exists(manifestPath), $"Missing {manifestPath}");
        Assert.True(File.Exists(refTextPath), $"Missing {refTextPath}");
        Assert.True(File.Exists(envelopePath), $"Missing {envelopePath}");
        Assert.True(File.Exists(provenancePath), $"Missing {provenancePath}");

        // Never commit MP3/WAV media into tests/fixtures/replay/.
        string[] allFiles = Directory.GetFiles(replayDir, "*", SearchOption.AllDirectories);
        long totalBytes = 0;
        foreach (string file in allFiles)
        {
            string ext = Path.GetExtension(file);
            Assert.False(
                ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".wav", StringComparison.OrdinalIgnoreCase),
                $"Audio media must not be committed under tests/fixtures/replay/: {file}");
            totalBytes += new FileInfo(file).Length;
        }

        Assert.True(totalBytes < MaxReplayDirectoryBytes, $"tests/fixtures/replay/ is {totalBytes} bytes (limit < {MaxReplayDirectoryBytes}).");

        using JsonDocument manifestDoc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        JsonElement root = manifestDoc.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("nasa424_music_48k", root.GetProperty("id").GetString());
        Assert.Equal(0.25, root.GetProperty("envelopeToleranceDb").GetDouble(), precision: 6);
        Assert.Equal(0.05, root.GetProperty("overallRmsToleranceDb").GetDouble(), precision: 6);

        JsonElement refNode = root.GetProperty("referenceTranscript");
        byte[] refBytes = File.ReadAllBytes(refTextPath);
        string actualRefSha = Convert.ToHexStringLower(SHA256.HashData(refBytes));
        Assert.Equal(refNode.GetProperty("bytes").GetInt64(), refBytes.LongLength);
        Assert.Equal(refNode.GetProperty("sha256").GetString(), actualRefSha);

        string refText = File.ReadAllText(refTextPath).Trim();
        Assert.StartsWith("Sure, artificial intelligence is typically used as a pretty broad term.", refText, StringComparison.Ordinal);
        Assert.EndsWith("burn scars looked in specific types of imagery.", refText, StringComparison.Ordinal);
        string[] words = refText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(ExpectedWordCount, words.Length);
        Assert.Equal(ExpectedWordCount, refNode.GetProperty("wordCount").GetInt32());

        JsonElement renderNode = root.GetProperty("render");
        Assert.Equal(48_000, renderNode.GetProperty("sampleRateHz").GetInt32());
        Assert.Equal(2, renderNode.GetProperty("channels").GetInt32());
        Assert.Equal(ExpectedFrameCount, renderNode.GetProperty("frameCount").GetInt64());
        Assert.Equal(ExpectedEnvelopeBuckets, renderNode.GetProperty("envelopeBuckets").GetInt32());

        using JsonDocument envDoc = JsonDocument.Parse(File.ReadAllText(envelopePath));
        JsonElement envRoot = envDoc.RootElement;
        Assert.Equal(ExpectedFrameCount, envRoot.GetProperty("frameCount").GetInt64());
        Assert.Equal(0.25, envRoot.GetProperty("toleranceDb").GetDouble(), precision: 6);
        Assert.Equal(0.05, envRoot.GetProperty("overallToleranceDb").GetDouble(), precision: 6);
        Assert.InRange(envRoot.GetProperty("overallRmsDbfs").GetDouble(), -40.0, 0.0);
        JsonElement buckets = envRoot.GetProperty("rmsDbfsPerSecond");
        Assert.Equal(ExpectedEnvelopeBuckets, buckets.GetArrayLength());
        foreach (JsonElement item in buckets.EnumerateArray())
        {
            double db = item.GetDouble();
            Assert.InRange(db, -80.0, 0.0);
        }

        string provenance = File.ReadAllText(provenancePath);
        Assert.Contains("\"Wallpaper\" Kevin MacLeod (incompetech.com)", provenance, StringComparison.Ordinal);
        Assert.Contains("http://creativecommons.org/licenses/by/4.0/", provenance, StringComparison.Ordinal);
        Assert.Contains("Public Domain", provenance, StringComparison.Ordinal);
    }

    private static string ResolveReplayDirectory()
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            string candidate = Path.Combine(dir, "tests", "fixtures", "replay");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException($"Could not locate tests/fixtures/replay walking up from {AppContext.BaseDirectory}.");
    }
}
