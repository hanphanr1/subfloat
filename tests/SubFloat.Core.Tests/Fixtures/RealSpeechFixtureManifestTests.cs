using System.Security.Cryptography;
using System.Text;
using SubFloat.Core.Audio;
using Xunit;

namespace SubFloat.Core.Tests.Fixtures;

public sealed class RealSpeechFixtureManifestTests
{
    private const long MaxSingleFileBytes = 1_000_000;
    private const long MaxTotalWavBytes = 4_955_492; // 1.455 MB base FLEURS + <= 3.5 MB P0-D additions
    private const string PinnedFleursRevision = "70bb2e84b976b7e960aa89f1c648e09c59f894dd";
    private const string PinnedTsvSha256 = "74c046239374deeb60fa63f258f907388093a32bcaa3140965f70ef05c79f7ca";
    private const string PinnedArchiveSha256 = "d9c2e37b41aacd41bc283554a0a82b5476b36887049774ecb2819dcaaa55a356";
    private const string PinnedAmiRevision = "46f28f2503e2ec48f8867a84eef356c70476beab";

    private static readonly string[] ExpectedFiles =
    [
        "ami_heating_system.wav",
        "ami_menus_programme.wav",
        "ami_parallel_programming.wav",
        "ami_volume_channels.wav",
        "fleurs_en_ai_cs.wav",
        "fleurs_en_space_telescopes.wav",
        "fleurs_en_tech_determinism.wav",
        "fleurs_tech_experimentation.wav",
        "fleurs_tech_internet.wav",
        "fleurs_tech_scaffolding.wav",
        "fleurs_tech_telescopes.wav",
    ];

    [Fact]
    public void Manifest_lists_curated_fleurs_narrated_tech_and_ami_suites()
    {
        RealSpeechFixtureManifest manifest = RealSpeechFixtureAudio.LoadManifest();

        Assert.Equal(1, manifest.SchemaVersion);
        Assert.Equal("google/fleurs", manifest.Dataset.Name);
        Assert.Equal("en_us/test", manifest.Dataset.Split);
        Assert.Equal(PinnedFleursRevision, manifest.Dataset.Revision);
        Assert.Equal(PinnedArchiveSha256, manifest.Dataset.ArchiveSha256);
        Assert.Equal("CC-BY-4.0", manifest.Dataset.Licence);

        Assert.NotNull(manifest.AdditionalDatasets);
        RealSpeechDatasetInfo amiDataset = Assert.Single(manifest.AdditionalDatasets);
        Assert.Equal("edinburghcstr/ami", amiDataset.Name);
        Assert.Equal("ihm/test", amiDataset.Split);
        Assert.Equal(PinnedAmiRevision, amiDataset.Revision);
        Assert.Equal("CC-BY-4.0", amiDataset.Licence);

        Assert.Equal(RealSpeechFixtureAudio.ExpectedSampleRateHz, manifest.Format.SampleRateHz);
        Assert.Equal(RealSpeechFixtureAudio.ExpectedChannels, manifest.Format.Channels);
        Assert.Equal("pcm16", manifest.Format.Encoding);
        Assert.Equal(ExpectedFiles.Length, manifest.Fixtures.Count);

        Assert.Equal(3, RealSpeechFixtureAudio.GetFixturesBySuite(manifest, RealSpeechSuites.Fleurs).Count);
        Assert.Equal(4, RealSpeechFixtureAudio.GetFixturesBySuite(manifest, RealSpeechSuites.NarratedTech).Count);
        Assert.Equal(4, RealSpeechFixtureAudio.GetFixturesBySuite(manifest, RealSpeechSuites.AmiConversational).Count);

        string realSpeechDir = RealSpeechFixtureAudio.ResolveRealSpeechDirectory();
        string[] diskWavs = Directory.GetFiles(realSpeechDir, "*.wav")
            .Select(Path.GetFileName)
            .OfType<string>()
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToArray();

        string[] manifestWavs = manifest.Fixtures
            .Select(static f => f.File)
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(ExpectedFiles, diskWavs);
        Assert.Equal(ExpectedFiles, manifestWavs);
    }

    [Fact]
    public void LoadConcatenatedClips_preserves_three_clip_fleurs_default_and_loads_new_suites()
    {
        (float[] defaultSamples, string defaultTranscript, TimeSpan defaultDuration) = RealSpeechFixtureAudio.LoadConcatenatedClips();
        (float[] fleursSamples, string fleursTranscript, TimeSpan fleursDuration, string[] fleursIds) =
            RealSpeechFixtureAudio.LoadConcatenatedClipsBySuite(RealSpeechSuites.Fleurs);
        (float[] techSamples, string techTranscript, TimeSpan techDuration, string[] techIds) =
            RealSpeechFixtureAudio.LoadConcatenatedClipsBySuite(RealSpeechSuites.NarratedTech);
        (float[] amiSamples, string amiTranscript, TimeSpan amiDuration, string[] amiIds) =
            RealSpeechFixtureAudio.LoadConcatenatedClipsBySuite(RealSpeechSuites.AmiConversational);

        Assert.Equal(fleursSamples.Length, defaultSamples.Length);
        Assert.Equal(fleursTranscript, defaultTranscript);
        Assert.Equal(fleursDuration, defaultDuration);
        Assert.Equal(3, fleursIds.Length);

        Assert.Equal(4, techIds.Length);
        Assert.InRange(techDuration.TotalSeconds, 35.0, 50.0);
        Assert.NotEmpty(techSamples);
        Assert.False(string.IsNullOrWhiteSpace(techTranscript));

        Assert.Equal(4, amiIds.Length);
        Assert.InRange(amiDuration.TotalSeconds, 30.0, 40.0);
        Assert.NotEmpty(amiSamples);
        Assert.False(string.IsNullOrWhiteSpace(amiTranscript));
    }

    [Fact]
    public void Every_real_speech_wav_exists_is_16khz_mono_pcm16_under_1mb_and_matches_sha256()
    {
        RealSpeechFixtureManifest manifest = RealSpeechFixtureAudio.LoadManifest();
        long totalWavBytes = 0;

        foreach (RealSpeechFixtureEntry entry in manifest.Fixtures)
        {
            Assert.Equal("CC-BY-4.0", entry.Licence);
            string path = RealSpeechFixtureAudio.ResolveFixturePath(entry.File);
            Assert.True(File.Exists(path), $"Missing real-speech WAV '{entry.File}'.");

            var fileInfo = new FileInfo(path);
            Assert.Equal(entry.SizeBytes, fileInfo.Length);
            Assert.True(
                fileInfo.Length < MaxSingleFileBytes,
                $"Real-speech WAV '{entry.File}' is {fileInfo.Length} bytes, which exceeds {MaxSingleFileBytes} bytes.");
            totalWavBytes += fileInfo.Length;

            string actualHash = ComputeSha256Hex(path);
            Assert.Equal(64, entry.Sha256.Length);
            Assert.Equal(entry.Sha256, actualHash);

            float[] samples = RealSpeechFixtureAudio.ReadSamples(entry.File, out AudioFormat format, out WavEncoding encoding);
            Assert.Equal(AudioFormat.Caption, format);
            Assert.Equal(WavEncoding.Pcm16, encoding);
            Assert.Equal(entry.SampleCount, samples.Length);
            Assert.False(string.IsNullOrWhiteSpace(entry.Text));

            double actualDurationMs = samples.Length * 1000.0 / format.SampleRate;
            Assert.True(
                Math.Abs(actualDurationMs - entry.DurationMs) <= 1.0,
                $"Real-speech WAV '{entry.File}' duration mismatch: actual {actualDurationMs:F2} ms vs manifest {entry.DurationMs} ms.");

            float peak = 0f;
            for (int i = 0; i < samples.Length; i++)
            {
                float abs = MathF.Abs(samples[i]);
                if (abs > peak)
                {
                    peak = abs;
                }
            }

            Assert.InRange(peak, 0.5f, 0.99f);
        }

        Assert.True(
            totalWavBytes <= MaxTotalWavBytes,
            $"Total real-speech WAV size {totalWavBytes} bytes exceeds {MaxTotalWavBytes} bytes.");
    }

    [Fact]
    public void Provenance_document_lists_fleurs_and_ami_attribution_pinned_hashes_and_transcripts()
    {
        string provenancePath = RealSpeechFixtureAudio.ResolveFixturePath("PROVENANCE.md");
        Assert.True(File.Exists(provenancePath), "real-speech PROVENANCE.md is missing.");

        string content = File.ReadAllText(provenancePath, Encoding.UTF8);
        Assert.Contains("google/fleurs", content, StringComparison.Ordinal);
        Assert.Contains("Conneau", content, StringComparison.Ordinal);
        Assert.Contains("edinburghcstr/ami", content, StringComparison.Ordinal);
        Assert.Contains("Carletta", content, StringComparison.Ordinal);
        Assert.Contains("CC BY 4.0", content, StringComparison.Ordinal);
        Assert.Contains(PinnedFleursRevision, content, StringComparison.Ordinal);
        Assert.Contains(PinnedTsvSha256, content, StringComparison.Ordinal);
        Assert.Contains(PinnedArchiveSha256, content, StringComparison.Ordinal);
        Assert.Contains(PinnedAmiRevision, content, StringComparison.Ordinal);
        Assert.Contains("tools/fixtures/fetch-real-speech-fixtures.sh", content, StringComparison.Ordinal);

        RealSpeechFixtureManifest manifest = RealSpeechFixtureAudio.LoadManifest();
        foreach (RealSpeechFixtureEntry entry in manifest.Fixtures)
        {
            Assert.Contains(entry.File, content, StringComparison.Ordinal);
            if (!string.IsNullOrEmpty(entry.FleursId))
            {
                Assert.Contains(entry.FleursId, content, StringComparison.Ordinal);
            }

            if (!string.IsNullOrEmpty(entry.UtteranceId))
            {
                Assert.Contains(entry.UtteranceId, content, StringComparison.Ordinal);
            }

            Assert.Contains(entry.SourceFile, content, StringComparison.Ordinal);
            Assert.Contains(entry.Sha256, content, StringComparison.Ordinal);
            Assert.Contains(entry.Text, content, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("../scripts.json")]
    [InlineData("sub/file.wav")]
    [InlineData("sub\\file.wav")]
    [InlineData("/etc/passwd")]
    public void ResolveFixturePath_rejects_invalid_or_traversal_names(string invalidName)
    {
        Assert.Throws<ArgumentException>(() => RealSpeechFixtureAudio.ResolveFixturePath(invalidName));
    }

    private static string ComputeSha256Hex(string filePath)
    {
        using FileStream stream = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(stream);
        return Convert.ToHexStringLower(hash);
    }
}
