using System.IO;
using System.Text.Json;
using SubFloat.Core.Audio;

namespace SubFloat.Core.Tests.Fixtures;

public static class RealSpeechSuites
{
    public const string Fleurs = "fleurs";
    public const string NarratedTech = "narrated-tech";
    public const string AmiConversational = "ami-conversational";
}

public sealed record RealSpeechDatasetInfo(
    string Name,
    string Split,
    string Revision,
    string? ArchiveSha256,
    string Licence);

public sealed record RealSpeechAudioFormat(
    int SampleRateHz,
    int Channels,
    string Encoding);

public sealed record RealSpeechFixtureEntry(
    string Id,
    string File,
    string Language,
    string Topic,
    string SourceDataset,
    string SourceSplit,
    string FleursId,
    string SourceFile,
    string Licence,
    string Text,
    int SpeechOnsetMs,
    int DurationMs,
    int SampleCount,
    long SizeBytes,
    string Sha256,
    string? Suite = null,
    string? SourceRevision = null,
    string? UtteranceId = null,
    int? SourceRow = null)
{
    public string EffectiveSuite => string.IsNullOrWhiteSpace(Suite) ? RealSpeechSuites.Fleurs : Suite;
}

public sealed record RealSpeechFixtureManifest(
    int SchemaVersion,
    RealSpeechDatasetInfo Dataset,
    RealSpeechAudioFormat Format,
    IReadOnlyList<RealSpeechFixtureEntry> Fixtures,
    IReadOnlyList<RealSpeechDatasetInfo>? AdditionalDatasets = null);

/// <summary>
/// Loads the curated real human English speech fixtures from <c>tests/fixtures/real-speech/</c>.
/// Kept separate from the synthetic Piper corpus under <c>tests/fixtures/speech/</c>.
/// </summary>
public static class RealSpeechFixtureAudio
{
    public const int ExpectedSampleRateHz = AudioFormat.CaptionSampleRate;
    public const int ExpectedChannels = 1;

    private static readonly JsonSerializerOptions ManifestJsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    public static string ResolveRealSpeechDirectory()
    {
        string copied = Path.Combine(AppContext.BaseDirectory, "Fixtures", "RealSpeech");
        if (Directory.Exists(copied))
        {
            return copied;
        }

        string? current = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(current))
        {
            string candidate = Path.Combine(current, "tests", "fixtures", "real-speech");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            current = Directory.GetParent(current)?.FullName;
        }

        throw new DirectoryNotFoundException(
            $"Could not locate real-speech fixtures directory at '{copied}' or under 'tests/fixtures/real-speech'.");
    }

    public static string ResolveFixturePath(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            throw new ArgumentException("Fixture file name must not be empty.", nameof(fileName));
        }

        if (Path.IsPathRooted(fileName)
            || fileName.Contains('/')
            || fileName.Contains('\\')
            || fileName.Contains("..", StringComparison.Ordinal)
            || !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Fixture file name must be a plain file name without path separators: '{fileName}'.",
                nameof(fileName));
        }

        return Path.Combine(ResolveRealSpeechDirectory(), fileName);
    }

    public static RealSpeechFixtureManifest LoadManifest()
    {
        string path = ResolveFixturePath("scripts.json");
        using FileStream stream = File.OpenRead(path);
        RealSpeechFixtureManifest? manifest = JsonSerializer.Deserialize<RealSpeechFixtureManifest>(stream, ManifestJsonOptions);
        if (manifest is null)
        {
            throw new InvalidDataException($"Real-speech fixture manifest '{path}' deserialized to null.");
        }

        return manifest;
    }

    public static IReadOnlyList<RealSpeechFixtureEntry> GetFixturesBySuite(RealSpeechFixtureManifest manifest, string suite)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentException.ThrowIfNullOrWhiteSpace(suite);

        var matched = new List<RealSpeechFixtureEntry>();
        foreach (RealSpeechFixtureEntry entry in manifest.Fixtures)
        {
            if (string.Equals(entry.EffectiveSuite, suite, StringComparison.OrdinalIgnoreCase))
            {
                matched.Add(entry);
            }
        }

        return matched;
    }

    public static float[] ReadSamples(string fileName, out AudioFormat format, out WavEncoding encoding)
    {
        string path = ResolveFixturePath(fileName);
        using FileStream stream = File.OpenRead(path);
        var reader = new WavReader(stream);
        format = reader.Format;
        encoding = reader.Encoding;

        int totalSamples = checked((int)(reader.FrameCount * format.Channels));
        var samples = new float[totalSamples];
        int framesRead = 0;
        while (framesRead < reader.FrameCount)
        {
            int read = reader.ReadFrames(samples.AsSpan(framesRead * format.Channels));
            if (read == 0)
            {
                break;
            }

            framesRead += read;
        }

        if (framesRead != reader.FrameCount)
        {
            throw new WavFormatException(
                $"Expected {reader.FrameCount} frames in '{fileName}', but read {framesRead}.");
        }

        return samples;
    }

    /// <summary>
    /// Concatenates the 3 baseline FLEURS real-human clips in manifest order with <paramref name="interClipGapMs"/> silence
    /// between them and returns the combined 16 kHz mono float32 waveform and ground-truth transcript.
    /// </summary>
    public static (float[] Samples, string Transcript, TimeSpan Duration) LoadConcatenatedClips(int interClipGapMs = 200)
    {
        (float[] samples, string transcript, TimeSpan duration, _) = LoadConcatenatedClipsBySuite(RealSpeechSuites.Fleurs, interClipGapMs);
        return (samples, transcript, duration);
    }

    /// <summary>
    /// Concatenates all real-speech clips in <paramref name="suite"/> in manifest order with <paramref name="interClipGapMs"/>
    /// silence between them and returns the combined 16 kHz mono float32 waveform, ground-truth transcript, duration, and clip IDs.
    /// </summary>
    public static (float[] Samples, string Transcript, TimeSpan Duration, string[] ClipIds) LoadConcatenatedClipsBySuite(
        string suite,
        int interClipGapMs = 200)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(suite);
        if (interClipGapMs < 0 || interClipGapMs > 5_000)
        {
            throw new ArgumentOutOfRangeException(nameof(interClipGapMs), interClipGapMs, "Gap must be in [0, 5000] ms.");
        }

        RealSpeechFixtureManifest manifest = LoadManifest();
        IReadOnlyList<RealSpeechFixtureEntry> selected = GetFixturesBySuite(manifest, suite);
        if (selected.Count == 0)
        {
            throw new InvalidDataException($"No real-speech fixtures matched suite '{suite}'.");
        }

        int gapSamples = interClipGapMs * ExpectedSampleRateHz / 1_000;
        var clips = new float[selected.Count][];
        var texts = new string[selected.Count];
        var clipIds = new string[selected.Count];
        int totalSamples = 0;

        for (int i = 0; i < selected.Count; i++)
        {
            RealSpeechFixtureEntry entry = selected[i];
            float[] clip = ReadSamples(entry.File, out AudioFormat format, out WavEncoding encoding);
            if (format != AudioFormat.Caption || encoding != WavEncoding.Pcm16)
            {
                throw new InvalidDataException(
                    $"Real-speech fixture '{entry.File}' must be 16 kHz mono PCM16, got {format.SampleRate} Hz / {format.Channels} ch / {encoding}.");
            }

            clips[i] = clip;
            texts[i] = entry.Text;
            clipIds[i] = entry.Id;
            if (i > 0)
            {
                totalSamples = checked(totalSamples + gapSamples);
            }

            totalSamples = checked(totalSamples + clip.Length);
        }

        var combined = new float[totalSamples];
        int writePos = 0;
        for (int i = 0; i < clips.Length; i++)
        {
            if (i > 0)
            {
                writePos += gapSamples;
            }

            clips[i].CopyTo(combined.AsSpan(writePos));
            writePos += clips[i].Length;
        }

        return (combined, string.Join(' ', texts), TimeSpan.FromSeconds((double)combined.Length / ExpectedSampleRateHz), clipIds);
    }
}
