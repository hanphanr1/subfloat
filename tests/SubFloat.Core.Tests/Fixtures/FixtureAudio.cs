using System.IO;
using System.Text.Json;
using SubFloat.Core.Audio;
using SubFloat.Core.Vad;

namespace SubFloat.Core.Tests.Fixtures;

public sealed record SpeechAudioFormat(
    int SampleRateHz,
    int Channels,
    string Encoding);

public sealed record SpeechFixtureEntry(
    string Id,
    string File,
    string Language,
    string Role,
    string Voice,
    string Text,
    IReadOnlyList<string> ExpectedKeywords,
    int ExpectedSegments,
    int SpeechOnsetMs,
    int DurationMs,
    int SampleCount,
    long SizeBytes,
    string Sha256,
    IReadOnlyList<string>? Segments = null,
    int? PauseDurationMs = null);

public sealed record SpeechFixtureManifest(
    int SchemaVersion,
    SpeechAudioFormat Format,
    IReadOnlyList<SpeechFixtureEntry> Fixtures);

public sealed record LongSpeechFixture(
    float[] Samples,
    AudioFormat Format,
    TimeSpan Duration,
    string Text,
    IReadOnlyList<string> SourceFixtureIds);

/// <summary>
/// Loads committed synthetic speech fixtures and assembles the long-speech test input at test time
/// so no &gt;= 35 s audio file is committed to the repository.
/// </summary>
public static class FixtureAudio
{
    public const int ExpectedSampleRateHz = AudioFormat.CaptionSampleRate;
    public const int ExpectedChannels = 1;
    public const int DefaultLeadingSilenceMs = 240;
    public const int DefaultTrailingSilenceMs = 300;
    public const int DefaultInterUtteranceGapMs = 120;
    public const int MaxLongSpeechSeconds = 600;

    private const int SilencePadMs = 20;
    private const float SpeechRmsThreshold = 0.01f;

    public static readonly TimeSpan MinimumLongSpeechDuration = TimeSpan.FromSeconds(35);

    private static readonly JsonSerializerOptions ManifestJsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    public static string ResolveSpeechDirectory()
    {
        string copied = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Speech");
        if (Directory.Exists(copied))
        {
            return copied;
        }

        string? current = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(current))
        {
            string candidate = Path.Combine(current, "tests", "fixtures", "speech");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            current = Directory.GetParent(current)?.FullName;
        }

        throw new DirectoryNotFoundException(
            $"Could not locate speech fixtures directory at '{copied}' or under 'tests/fixtures/speech'.");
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

        return Path.Combine(ResolveSpeechDirectory(), fileName);
    }

    public static SpeechFixtureManifest LoadManifest()
    {
        string path = ResolveFixturePath("scripts.json");
        using FileStream stream = File.OpenRead(path);
        SpeechFixtureManifest? manifest = JsonSerializer.Deserialize<SpeechFixtureManifest>(stream, ManifestJsonOptions);
        if (manifest is null)
        {
            throw new InvalidDataException($"Fixture manifest '{path}' deserialized to null.");
        }

        return manifest;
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
    /// Concatenates committed English utterance fixtures at test time into a continuous
    /// 16 kHz mono float32 signal of at least <paramref name="minimumDuration"/> (default 35 s).
    /// Leading and trailing silence are trimmed and replaced with a short inter-utterance gap
    /// shorter than <see cref="VadOptions.MinEndSilenceMs"/> so the speech segment stays continuous.
    /// </summary>
    public static LongSpeechFixture CreateLongSpeech(
        TimeSpan? minimumDuration = null,
        int interUtteranceGapMs = DefaultInterUtteranceGapMs)
    {
        TimeSpan targetDuration = minimumDuration ?? MinimumLongSpeechDuration;
        if (targetDuration <= TimeSpan.Zero || targetDuration > TimeSpan.FromSeconds(MaxLongSpeechSeconds))
        {
            throw new ArgumentOutOfRangeException(
                nameof(minimumDuration),
                targetDuration,
                $"Duration must be in (0, {MaxLongSpeechSeconds}] seconds.");
        }

        if (interUtteranceGapMs < 0 || interUtteranceGapMs >= VadOptions.MinEndSilenceMs)
        {
            throw new ArgumentOutOfRangeException(
                nameof(interUtteranceGapMs),
                interUtteranceGapMs,
                $"Gap must be in [0, {VadOptions.MinEndSilenceMs - 1}] ms so VAD does not split segments.");
        }

        SpeechFixtureManifest manifest = LoadManifest();
        List<SpeechFixtureEntry> englishUtterances = manifest.Fixtures
            .Where(static f => string.Equals(f.Language, "en", StringComparison.Ordinal)
                && string.Equals(f.Role, "utterance", StringComparison.Ordinal))
            .ToList();

        if (englishUtterances.Count == 0)
        {
            throw new InvalidOperationException("No English utterance fixtures found in scripts.json.");
        }

        var trimmedUtterances = new (SpeechFixtureEntry Entry, float[] Samples, int Start, int Length)[englishUtterances.Count];
        for (int i = 0; i < englishUtterances.Count; i++)
        {
            SpeechFixtureEntry entry = englishUtterances[i];
            float[] raw = ReadSamples(entry.File, out AudioFormat format, out WavEncoding encoding);
            if (format != AudioFormat.Caption || encoding != WavEncoding.Pcm16)
            {
                throw new InvalidDataException(
                    $"Fixture '{entry.File}' must be 16 kHz mono PCM16, got {format.SampleRate} Hz / {format.Channels} ch / {encoding}.");
            }

            (int start, int length) = TrimSilenceRange(raw, ExpectedSampleRateHz);
            if (length <= 0)
            {
                throw new InvalidDataException($"Fixture '{entry.File}' contains no audible speech.");
            }

            trimmedUtterances[i] = (entry, raw, start, length);
        }

        int targetSamples = checked((int)Math.Ceiling(targetDuration.TotalSeconds * ExpectedSampleRateHz));
        int leadSamples = DefaultLeadingSilenceMs * ExpectedSampleRateHz / 1000;
        int trailSamples = DefaultTrailingSilenceMs * ExpectedSampleRateHz / 1000;
        int gapSamples = interUtteranceGapMs * ExpectedSampleRateHz / 1000;

        var sequence = new List<int>();
        int totalSamples = leadSamples + trailSamples;
        int index = 0;
        while (totalSamples < targetSamples)
        {
            if (sequence.Count > 0)
            {
                totalSamples = checked(totalSamples + gapSamples);
            }

            int pick = index % trimmedUtterances.Length;
            sequence.Add(pick);
            totalSamples = checked(totalSamples + trimmedUtterances[pick].Length);
            index++;
        }

        var combined = new float[totalSamples];
        int writePos = leadSamples;
        var sourceIds = new string[sequence.Count];
        var texts = new string[sequence.Count];

        for (int i = 0; i < sequence.Count; i++)
        {
            if (i > 0)
            {
                writePos += gapSamples;
            }

            (SpeechFixtureEntry entry, float[] samples, int start, int length) = trimmedUtterances[sequence[i]];
            samples.AsSpan(start, length).CopyTo(combined.AsSpan(writePos, length));
            writePos += length;
            sourceIds[i] = entry.Id;
            texts[i] = entry.Text;
        }

        TimeSpan actualDuration = TimeSpan.FromSeconds((double)combined.Length / ExpectedSampleRateHz);
        return new LongSpeechFixture(
            combined,
            AudioFormat.Caption,
            actualDuration,
            string.Join(' ', texts),
            sourceIds);
    }

    public static LongSpeechFixture WriteLongSpeechWav(
        Stream destination,
        TimeSpan? minimumDuration = null,
        int interUtteranceGapMs = DefaultInterUtteranceGapMs)
    {
        ArgumentNullException.ThrowIfNull(destination);
        LongSpeechFixture fixture = CreateLongSpeech(minimumDuration, interUtteranceGapMs);
        WavWriter.Write(destination, fixture.Format, WavEncoding.Pcm16, fixture.Samples);
        return fixture;
    }

    public static int MeasureSpeechOnsetMs(ReadOnlySpan<float> samples, int sampleRateHz = ExpectedSampleRateHz)
    {
        int frameSize = AudioFormat.CaptionFrameSize;
        for (int offset = 0; offset + frameSize <= samples.Length; offset += frameSize)
        {
            if (ComputeRms(samples.Slice(offset, frameSize)) >= SpeechRmsThreshold)
            {
                return (int)Math.Round(offset * 1000.0 / sampleRateHz, MidpointRounding.AwayFromZero);
            }
        }

        return -1;
    }

    private static (int Start, int Length) TrimSilenceRange(ReadOnlySpan<float> samples, int sampleRateHz)
    {
        int frameSize = AudioFormat.CaptionFrameSize;
        int firstSpeech = -1;
        int lastSpeechEnd = -1;

        for (int offset = 0; offset + frameSize <= samples.Length; offset += frameSize)
        {
            if (ComputeRms(samples.Slice(offset, frameSize)) >= SpeechRmsThreshold)
            {
                if (firstSpeech < 0)
                {
                    firstSpeech = offset;
                }

                lastSpeechEnd = offset + frameSize;
            }
        }

        if (firstSpeech < 0)
        {
            return (0, 0);
        }

        int padSamples = SilencePadMs * sampleRateHz / 1000;
        int start = Math.Max(0, firstSpeech - padSamples);
        int end = Math.Min(samples.Length, lastSpeechEnd + padSamples);
        return (start, end - start);
    }

    private static float ComputeRms(ReadOnlySpan<float> frame)
    {
        double sumSquares = 0;
        for (int i = 0; i < frame.Length; i++)
        {
            double sample = frame[i];
            sumSquares += sample * sample;
        }

        return (float)Math.Sqrt(sumSquares / frame.Length);
    }
}
