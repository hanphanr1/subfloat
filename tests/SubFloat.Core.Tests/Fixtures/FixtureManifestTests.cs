using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SubFloat.Core.Audio;
using SubFloat.Core.Vad;
using Xunit;

namespace SubFloat.Core.Tests.Fixtures;

public sealed class FixtureManifestTests
{
    private const long MaxSingleFileBytes = 1_000_000;
    private const long MaxTotalWavBytes = 2_500_000;
    private const int MaxFixtureDurationMs = 12_000;

    private static readonly string[] AllowedLanguages = ["en", "vi"];
    private static readonly string[] DisallowedLanguages = ["ja", "ko", "zh"];

    [Fact]
    public void Manifest_lists_required_english_vietnamese_and_pause_fixtures()
    {
        SpeechFixtureManifest manifest = FixtureAudio.LoadManifest();

        Assert.Equal(1, manifest.SchemaVersion);
        Assert.Equal(FixtureAudio.ExpectedSampleRateHz, manifest.Format.SampleRateHz);
        Assert.Equal(FixtureAudio.ExpectedChannels, manifest.Format.Channels);
        Assert.Equal("pcm16", manifest.Format.Encoding);
        Assert.Equal(6, manifest.Fixtures.Count);

        Assert.Equal(
            3,
            manifest.Fixtures.Count(static f => f.Language == "en" && f.Role == "utterance"));
        Assert.Equal(
            2,
            manifest.Fixtures.Count(static f => f.Language == "vi" && f.Role == "utterance"));
        Assert.Equal(
            1,
            manifest.Fixtures.Count(static f => f.Language == "en" && f.Role == "segmentation"));

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var seenFiles = new HashSet<string>(StringComparer.Ordinal);
        foreach (SpeechFixtureEntry entry in manifest.Fixtures)
        {
            Assert.True(seenIds.Add(entry.Id), $"Duplicate fixture id '{entry.Id}'.");
            Assert.True(seenFiles.Add(entry.File), $"Duplicate fixture file '{entry.File}'.");
            Assert.Contains(entry.Language, AllowedLanguages);
            Assert.DoesNotContain(entry.Language, DisallowedLanguages);
            Assert.False(string.IsNullOrWhiteSpace(entry.Voice));
            Assert.False(string.IsNullOrWhiteSpace(entry.Text));
            Assert.True(entry.ExpectedKeywords.Count >= 3, $"Fixture '{entry.Id}' must list at least 3 expected keywords.");
            Assert.True(entry.ExpectedSegments >= 1, $"Fixture '{entry.Id}' must expect at least 1 segment.");
            Assert.InRange(entry.SpeechOnsetMs, 1, entry.DurationMs - 1);

            string foldedText = FoldForKeywordCheck(entry.Text);
            foreach (string keyword in entry.ExpectedKeywords)
            {
                Assert.False(string.IsNullOrWhiteSpace(keyword));
                Assert.Contains(FoldForKeywordCheck(keyword), foldedText, StringComparison.Ordinal);
            }
        }

        string speechDir = FixtureAudio.ResolveSpeechDirectory();
        string[] diskWavs = Directory.GetFiles(speechDir, "*.wav")
            .Select(Path.GetFileName)
            .OfType<string>()
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToArray();

        string[] manifestWavs = manifest.Fixtures
            .Select(static f => f.File)
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(manifestWavs, diskWavs);
    }

    [Fact]
    public void Every_wav_exists_is_16khz_mono_pcm16_with_matching_duration_and_hash()
    {
        SpeechFixtureManifest manifest = FixtureAudio.LoadManifest();
        long totalWavBytes = 0;

        foreach (SpeechFixtureEntry entry in manifest.Fixtures)
        {
            string path = FixtureAudio.ResolveFixturePath(entry.File);
            Assert.True(File.Exists(path), $"Missing fixture WAV '{entry.File}'.");

            var fileInfo = new FileInfo(path);
            Assert.Equal(entry.SizeBytes, fileInfo.Length);
            Assert.True(
                fileInfo.Length < MaxSingleFileBytes,
                $"Fixture '{entry.File}' is {fileInfo.Length} bytes, which exceeds {MaxSingleFileBytes} bytes.");
            totalWavBytes += fileInfo.Length;

            string actualHash = ComputeSha256Hex(path);
            Assert.Equal(64, entry.Sha256.Length);
            Assert.Equal(entry.Sha256, actualHash);

            float[] samples = FixtureAudio.ReadSamples(entry.File, out AudioFormat format, out WavEncoding encoding);
            Assert.Equal(AudioFormat.Caption, format);
            Assert.Equal(WavEncoding.Pcm16, encoding);
            Assert.Equal(entry.SampleCount, samples.Length);

            double actualDurationMs = samples.Length * 1000.0 / format.SampleRate;
            Assert.True(
                actualDurationMs <= MaxFixtureDurationMs,
                $"Fixture '{entry.File}' duration {actualDurationMs:F1} ms exceeds {MaxFixtureDurationMs} ms.");
            Assert.True(
                Math.Abs(actualDurationMs - entry.DurationMs) <= 1.0,
                $"Fixture '{entry.File}' duration mismatch: actual {actualDurationMs:F2} ms vs manifest {entry.DurationMs} ms.");

            int measuredOnsetMs = FixtureAudio.MeasureSpeechOnsetMs(samples, format.SampleRate);
            Assert.True(measuredOnsetMs >= 0, $"Fixture '{entry.File}' contains no audible speech.");
            Assert.True(
                Math.Abs(measuredOnsetMs - entry.SpeechOnsetMs) <= 40,
                $"Fixture '{entry.File}' onset mismatch: measured {measuredOnsetMs} ms vs manifest {entry.SpeechOnsetMs} ms.");

            float peak = 0f;
            for (int i = 0; i < samples.Length; i++)
            {
                float magnitude = Math.Abs(samples[i]);
                if (magnitude > peak)
                {
                    peak = magnitude;
                }
            }

            Assert.True(peak > 0.1f, $"Fixture '{entry.File}' peak amplitude {peak:F4} is too quiet.");
        }

        Assert.True(
            totalWavBytes <= MaxTotalWavBytes,
            $"Total speech fixture WAV size {totalWavBytes} bytes exceeds {MaxTotalWavBytes} bytes.");
    }

    [Fact]
    public void Pause_fixture_segments_into_expected_count_under_energy_vad()
    {
        SpeechFixtureManifest manifest = FixtureAudio.LoadManifest();
        SpeechFixtureEntry pauseFixture = Assert.Single(
            manifest.Fixtures,
            static f => f.Role == "segmentation");

        Assert.True(pauseFixture.ExpectedSegments >= 3);
        float[] samples = FixtureAudio.ReadSamples(pauseFixture.File, out AudioFormat format, out _);
        Assert.Equal(AudioFormat.Caption, format);

        var vadOptions = new VadOptions();
        var segmenter = new SpeechSegmenter(vadOptions);
        int endedSegments = 0;
        segmenter.SpeechEnded += _ => endedSegments++;

        FeedAudio(segmenter, samples);
        segmenter.Flush();

        Assert.Equal(pauseFixture.ExpectedSegments, endedSegments);
    }

    [Fact]
    public void Utterance_fixtures_trigger_vad_near_recorded_onset()
    {
        SpeechFixtureManifest manifest = FixtureAudio.LoadManifest();
        var vadOptions = new VadOptions();

        foreach (SpeechFixtureEntry entry in manifest.Fixtures.Where(static f => f.Role == "utterance"))
        {
            float[] samples = FixtureAudio.ReadSamples(entry.File, out AudioFormat format, out _);
            var segmenter = new SpeechSegmenter(vadOptions);
            long? firstSpeechSample = null;
            int endedCount = 0;
            segmenter.SpeechStarted += e => firstSpeechSample ??= e.StartSample;
            segmenter.SpeechEnded += _ => endedCount++;

            FeedAudio(segmenter, samples);
            segmenter.Flush();

            Assert.NotNull(firstSpeechSample);
            Assert.True(endedCount >= 1, $"Fixture '{entry.Id}' did not produce a completed speech segment.");

            // SpeechStartedEvent.StartSample includes up to PreRollMs (200 ms) before the onset frame.
            double vadStartMs = firstSpeechSample.Value * 1000.0 / format.SampleRate;
            Assert.True(
                vadStartMs <= entry.SpeechOnsetMs + 100,
                $"Fixture '{entry.Id}' VAD start {vadStartMs:F1} ms lagged manifest onset {entry.SpeechOnsetMs} ms.");
        }
    }

    [Fact]
    public void Provenance_document_lists_pinned_voices_hashes_licences_and_attribution()
    {
        string provenancePath = FixtureAudio.ResolveFixturePath("PROVENANCE.md");
        Assert.True(File.Exists(provenancePath), "PROVENANCE.md is missing.");

        string content = File.ReadAllText(provenancePath, Encoding.UTF8);
        Assert.Contains("en_US-ljspeech-medium", content, StringComparison.Ordinal);
        Assert.Contains("vi_VN-vais1000-medium", content, StringComparison.Ordinal);
        Assert.Contains("0e65c26a78e9a841beb05f417d0240aca74d38cb", content, StringComparison.Ordinal);
        Assert.Contains("6f52a751e2349abe7a76735eb09dc1875298c77ea2342ffd2fef79ff81b87f22", content, StringComparison.Ordinal);
        Assert.Contains("0567643f67b8329a46b3f0b549befc58e1e7e21ef558677768068d23a41d8471", content, StringComparison.Ordinal);
        Assert.Contains("Public Domain", content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CC BY 4.0", content, StringComparison.Ordinal);
        Assert.Contains("VAIS-1000", content, StringComparison.Ordinal);
        Assert.Contains("tools/fixtures/make-speech-fixtures.sh", content, StringComparison.Ordinal);

        SpeechFixtureManifest manifest = FixtureAudio.LoadManifest();
        foreach (SpeechFixtureEntry entry in manifest.Fixtures)
        {
            Assert.Contains(entry.File, content, StringComparison.Ordinal);
            Assert.Contains(entry.Text, content, StringComparison.Ordinal);
            Assert.Contains(entry.Sha256, content, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void CreateLongSpeech_concatenates_committed_utterances_to_at_least_35_seconds()
    {
        LongSpeechFixture longSpeech = FixtureAudio.CreateLongSpeech();

        Assert.Equal(AudioFormat.Caption, longSpeech.Format);
        Assert.True(
            longSpeech.Duration >= FixtureAudio.MinimumLongSpeechDuration,
            $"Long speech duration {longSpeech.Duration.TotalSeconds:F2} s is shorter than 35 s.");
        Assert.Equal(
            (int)Math.Round(longSpeech.Duration.TotalSeconds * AudioFormat.CaptionSampleRate, MidpointRounding.AwayFromZero),
            longSpeech.Samples.Length);
        Assert.True(longSpeech.SourceFixtureIds.Count >= 4);
        Assert.False(string.IsNullOrWhiteSpace(longSpeech.Text));

        using var wavStream = new MemoryStream();
        LongSpeechFixture written = FixtureAudio.WriteLongSpeechWav(wavStream);
        Assert.Equal(longSpeech.Samples.Length, written.Samples.Length);
        wavStream.Position = 0;

        var reader = new WavReader(wavStream);
        Assert.Equal(AudioFormat.Caption, reader.Format);
        Assert.Equal(WavEncoding.Pcm16, reader.Encoding);
        Assert.Equal(longSpeech.Samples.Length, reader.FrameCount);

        // Verify the assembled long-speech audio triggers VAD max-segment signaling without premature splits.
        var vadOptions = new VadOptions { MaxSegmentMs = 30_000 };
        var segmenter = new SpeechSegmenter(vadOptions);
        bool maxSegmentReached = false;
        segmenter.MaxLengthReached += _ => maxSegmentReached = true;

        FeedAudio(segmenter, longSpeech.Samples);
        segmenter.Flush();

        Assert.True(
            maxSegmentReached,
            "Assembled >= 35 s long speech should sustain continuous speech past the 30 s VAD max-segment threshold.");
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
        Assert.Throws<ArgumentException>(() => FixtureAudio.ResolveFixturePath(invalidName));
    }

    [Fact]
    public void CreateLongSpeech_validates_duration_and_gap_bounds()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => FixtureAudio.CreateLongSpeech(TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => FixtureAudio.CreateLongSpeech(TimeSpan.FromSeconds(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => FixtureAudio.CreateLongSpeech(TimeSpan.FromSeconds(FixtureAudio.MaxLongSpeechSeconds + 1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => FixtureAudio.CreateLongSpeech(interUtteranceGapMs: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => FixtureAudio.CreateLongSpeech(interUtteranceGapMs: VadOptions.MinEndSilenceMs));
        Assert.Throws<ArgumentNullException>(() => FixtureAudio.WriteLongSpeechWav(null!));
    }

    private static void FeedAudio(SpeechSegmenter segmenter, ReadOnlySpan<float> samples)
    {
        int frameSize = AudioFormat.CaptionFrameSize;
        for (int offset = 0; offset + frameSize <= samples.Length; offset += frameSize)
        {
            segmenter.ProcessFrame(samples.Slice(offset, frameSize));
        }
    }

    private static string ComputeSha256Hex(string filePath)
    {
        using FileStream stream = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(stream);
        return Convert.ToHexStringLower(hash);
    }

    private static string FoldForKeywordCheck(string value)
    {
        string normalized = value.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(normalized.Length);
        foreach (char ch in normalized)
        {
            UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (category == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            char folded = ch switch
            {
                'đ' or 'Đ' => 'd',
                _ => char.ToLowerInvariant(ch),
            };
            builder.Append(folded);
        }

        return builder.ToString();
    }
}
