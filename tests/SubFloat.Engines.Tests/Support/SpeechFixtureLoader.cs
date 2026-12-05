using System.Text.Json;
using SubFloat.Core.Audio;
using SubFloat.Core.Text;

namespace SubFloat.Engines.Tests.Support;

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
    IReadOnlyList<SpeechFixtureEntry> Fixtures);

/// <summary>
/// Loads committed synthetic speech fixtures and provides deterministic synthetic non-speech signals
/// plus WER and diacritic-insensitive keyword recall helpers for engine integration tests.
/// </summary>
public static class SpeechFixtureLoader
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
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

    public static SpeechFixtureManifest LoadManifest()
    {
        string path = Path.Combine(ResolveSpeechDirectory(), "scripts.json");
        using FileStream stream = File.OpenRead(path);
        return JsonSerializer.Deserialize<SpeechFixtureManifest>(stream, JsonOptions)
            ?? throw new InvalidDataException($"Fixture manifest '{path}' deserialized to null.");
    }

    public static float[] ReadSamples(string fileName)
    {
        string path = Path.Combine(ResolveSpeechDirectory(), fileName);
        using FileStream stream = File.OpenRead(path);
        var reader = new WavReader(stream);
        if (reader.Format != AudioFormat.Caption)
        {
            throw new InvalidDataException(
                $"Expected 16 kHz mono fixture '{fileName}', got {reader.Format.SampleRate} Hz / {reader.Format.Channels} ch.");
        }

        int totalSamples = checked((int)reader.FrameCount);
        var samples = new float[totalSamples];
        int framesRead = 0;
        while (framesRead < totalSamples)
        {
            int read = reader.ReadFrames(samples.AsSpan(framesRead));
            if (read == 0)
            {
                break;
            }

            framesRead += read;
        }

        if (framesRead != totalSamples)
        {
            throw new WavFormatException(
                $"Expected {totalSamples} frames in '{fileName}', but read {framesRead}.");
        }

        return samples;
    }

    public static float[] CreateSilence(TimeSpan duration)
    {
        int sampleCount = checked((int)Math.Round(duration.TotalSeconds * AudioFormat.CaptionSampleRate));
        return new float[sampleCount];
    }

    public static float[] CreateSineTone(double frequencyHz, TimeSpan duration, float amplitude = 0.2f)
    {
        int sampleCount = checked((int)Math.Round(duration.TotalSeconds * AudioFormat.CaptionSampleRate));
        var samples = new float[sampleCount];
        double angularStep = 2.0 * Math.PI * frequencyHz / AudioFormat.CaptionSampleRate;
        for (int i = 0; i < sampleCount; i++)
        {
            samples[i] = (float)(Math.Sin(angularStep * i) * amplitude);
        }

        return samples;
    }

    public static float[] CreateWhiteNoise(TimeSpan duration, float amplitude = 0.05f, int seed = 19042)
    {
        int sampleCount = checked((int)Math.Round(duration.TotalSeconds * AudioFormat.CaptionSampleRate));
        var samples = new float[sampleCount];
        var rng = new Random(seed);
        for (int i = 0; i < sampleCount; i++)
        {
            samples[i] = (float)((rng.NextDouble() * 2.0 - 1.0) * amplitude);
        }

        return samples;
    }

    public static float ComputeRms(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
        {
            return 0f;
        }

        double sumSquares = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            double s = samples[i];
            sumSquares += s * s;
        }

        return (float)Math.Sqrt(sumSquares / samples.Length);
    }

    /// <summary>
    /// Computes standard Levenshtein Word Error Rate (WER) on lowercased, punctuation-stripped words.
    /// </summary>
    public static double ComputeWordErrorRate(string reference, string hypothesis)
    {
        (int errors, int refCount) = ComputeWordErrors(reference, hypothesis);
        if (refCount == 0)
        {
            return errors == 0 ? 0.0 : 1.0;
        }

        return (double)errors / refCount;
    }

    public static (int Errors, int ReferenceWordCount) ComputeWordErrors(string reference, string hypothesis)
    {
        string[] refWords = NormalizeWords(reference, foldDiacritics: false);
        string[] hypWords = NormalizeWords(hypothesis, foldDiacritics: false);

        if (refWords.Length == 0)
        {
            return (hypWords.Length, 0);
        }

        return (LevenshteinDistance(refWords, hypWords), refWords.Length);
    }

    /// <summary>
    /// Computes the fraction of expected keywords (single- or multi-word) present in the hypothesis
    /// using diacritic-insensitive, case-insensitive, punctuation-stripped token matching.
    /// </summary>
    public static (int Matched, int Total, double Recall, IReadOnlyList<string> Missing) ComputeKeywordRecall(
        IReadOnlyList<string> expectedKeywords,
        string hypothesis)
    {
        if (expectedKeywords.Count == 0)
        {
            return (0, 0, 1.0, Array.Empty<string>());
        }

        string[] hypWords = NormalizeWords(hypothesis, foldDiacritics: true);
        var missing = new List<string>();
        int matched = 0;

        for (int i = 0; i < expectedKeywords.Count; i++)
        {
            string keyword = expectedKeywords[i];
            string[] keyWords = NormalizeWords(keyword, foldDiacritics: true);
            if (keyWords.Length > 0 && ContainsSubsequence(hypWords, keyWords))
            {
                matched++;
            }
            else
            {
                missing.Add(keyword);
            }
        }

        double recall = (double)matched / expectedKeywords.Count;
        return (matched, expectedKeywords.Count, recall, missing);
    }

    private static string[] NormalizeWords(string? text, bool foldDiacritics)
    {
        IReadOnlyList<TextUnit> units = TextUnits.Tokenize(text, language: "en");
        var words = new List<string>(units.Count);
        for (int i = 0; i < units.Count; i++)
        {
            string key = foldDiacritics ? units[i].DiacriticFoldedKey : units[i].NormalizedKey;
            if (key.Length > 0 && ContainsLetterOrDigit(key))
            {
                words.Add(key);
            }
        }

        return [.. words];
    }

    private static bool ContainsLetterOrDigit(string text)
    {
        foreach (System.Text.Rune rune in text.EnumerateRunes())
        {
            if (System.Text.Rune.IsLetterOrDigit(rune))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsSubsequence(string[] haystack, string[] needle)
    {
        if (needle.Length == 0 || needle.Length > haystack.Length)
        {
            return false;
        }

        for (int start = 0; start <= haystack.Length - needle.Length; start++)
        {
            bool match = true;
            for (int j = 0; j < needle.Length; j++)
            {
                if (!string.Equals(haystack[start + j], needle[j], StringComparison.Ordinal))
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return true;
            }
        }

        return false;
    }

    private static int LevenshteinDistance(string[] reference, string[] hypothesis)
    {
        int rows = reference.Length;
        int cols = hypothesis.Length;
        var prev = new int[cols + 1];
        var curr = new int[cols + 1];

        for (int j = 0; j <= cols; j++)
        {
            prev[j] = j;
        }

        for (int i = 1; i <= rows; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= cols; j++)
            {
                int cost = string.Equals(reference[i - 1], hypothesis[j - 1], StringComparison.Ordinal) ? 0 : 1;
                int deletion = prev[j] + 1;
                int insertion = curr[j - 1] + 1;
                int substitution = prev[j - 1] + cost;
                curr[j] = Math.Min(Math.Min(deletion, insertion), substitution);
            }

            (prev, curr) = (curr, prev);
        }

        return prev[cols];
    }
}
