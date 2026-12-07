using System.Text.Json;
using SubFloat.Core.Audio;
using SubFloat.Core.Catalog;
using SubFloat.Core.Pipeline;
using SubFloat.Engines.Translation.Local;

namespace SubFloat.Bench;

internal sealed record BenchFixtureSpec(
    string Id,
    string WavPath,
    string Language,
    double DurationSeconds,
    int? ExpectedSegments,
    int? SpeechOnsetMs,
    bool IsTemporary = false,
    IReadOnlyList<SpeechSpan>? SpeechSpans = null,
    string? ReferenceText = null);

internal sealed record ManifestFixtureEntry(
    string Id,
    string File,
    string Language,
    string Role,
    int ExpectedSegments,
    int SpeechOnsetMs,
    int DurationMs,
    string? Text = null);

internal sealed record ManifestDocument(
    int SchemaVersion,
    IReadOnlyList<ManifestFixtureEntry> Fixtures);

internal static class FixtureDiscovery
{
    private const int LeadingSilenceMs = 240;
    private const int TrailingSilenceMs = 300;
    private const int InterUtteranceGapMs = 120;
    private const int SilencePadMs = 20;
    private const float SpeechRmsThreshold = 0.01f;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    public static string ResolveFixturesDirectory(string? explicitDir)
    {
        if (!string.IsNullOrWhiteSpace(explicitDir))
        {
            string full = Path.GetFullPath(explicitDir.Trim());
            if (!Directory.Exists(full))
            {
                throw new DirectoryNotFoundException($"Fixtures directory not found: '{full}'.");
            }

            return full;
        }

        foreach (string start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            string? current = Path.GetFullPath(start);
            while (!string.IsNullOrEmpty(current))
            {
                string candidate = Path.Combine(current, "tests", "fixtures", "speech");
                if (File.Exists(Path.Combine(candidate, "scripts.json")))
                {
                    return candidate;
                }

                current = Directory.GetParent(current)?.FullName;
            }
        }

        throw new DirectoryNotFoundException(
            "Could not locate 'tests/fixtures/speech/scripts.json'. Pass --fixtures-dir <path>.");
    }

    public static IReadOnlyList<BenchFixtureSpec> LoadFixtures(
        BenchCliOptions options,
        string tempDirectory)
    {
        if (!string.IsNullOrWhiteSpace(options.WavPath))
        {
            string wavPath = Path.GetFullPath(options.WavPath.Trim());
            if (!File.Exists(wavPath))
            {
                throw new FileNotFoundException($"WAV file not found: '{wavPath}'.", wavPath);
            }

            double durationSec = ReadWavDurationSeconds(wavPath);
            string id = Path.GetFileNameWithoutExtension(wavPath);
            string lang = string.IsNullOrWhiteSpace(options.SourceLanguageOverride)
                ? "auto"
                : options.SourceLanguageOverride.Trim();
            return [new BenchFixtureSpec(id, wavPath, lang, durationSec, ExpectedSegments: null, SpeechOnsetMs: null)];
        }

        string fixturesDir = ResolveFixturesDirectory(options.FixturesDir);
        string manifestPath = Path.Combine(fixturesDir, "scripts.json");
        if (!File.Exists(manifestPath))
        {
            throw new FileNotFoundException($"Manifest not found at '{manifestPath}'.", manifestPath);
        }

        ManifestDocument manifest;
        using (FileStream fs = File.OpenRead(manifestPath))
        {
            manifest = JsonSerializer.Deserialize<ManifestDocument>(fs, JsonOptions)
                ?? throw new InvalidDataException($"Fixture manifest '{manifestPath}' deserialized to null.");
        }

        var selected = new List<BenchFixtureSpec>();
        HashSet<string>? requestedIds = options.FixtureIds.Count > 0
            ? new HashSet<string>(options.FixtureIds, StringComparer.OrdinalIgnoreCase)
            : null;
        var matchedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (ManifestFixtureEntry entry in manifest.Fixtures)
        {
            if (options.LongOnly)
            {
                break;
            }

            if (requestedIds is not null)
            {
                if (!requestedIds.Contains(entry.Id))
                {
                    continue;
                }

                matchedIds.Add(entry.Id);
            }

            if (!string.IsNullOrWhiteSpace(options.LanguageFilter)
                && !string.Equals(entry.Language, options.LanguageFilter.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string wavPath = Path.Combine(fixturesDir, entry.File);
            if (!File.Exists(wavPath))
            {
                throw new FileNotFoundException($"Fixture WAV '{entry.File}' not found in '{fixturesDir}'.", wavPath);
            }

            string lang = string.IsNullOrWhiteSpace(options.SourceLanguageOverride)
                ? entry.Language
                : options.SourceLanguageOverride.Trim();

            selected.Add(new BenchFixtureSpec(
                Id: entry.Id,
                WavPath: wavPath,
                Language: lang,
                DurationSeconds: entry.DurationMs / 1000.0,
                ExpectedSegments: entry.ExpectedSegments,
                SpeechOnsetMs: entry.SpeechOnsetMs,
                ReferenceText: entry.Text));
        }

        if (requestedIds is not null)
        {
            string[] missing = requestedIds.Where(id => !matchedIds.Contains(id)).ToArray();
            if (missing.Length > 0)
            {
                throw new ArgumentException($"Unknown fixture id(s): {string.Join(", ", missing)}.");
            }
        }

        if (options.IncludeLongFixture)
        {
            BenchFixtureSpec longSpec = BuildLongEnglishFixture(
                fixturesDir, manifest, tempDirectory, options.SourceLanguageOverride, options.LongSeconds);
            selected.Add(longSpec);
        }

        if (selected.Count == 0)
        {
            throw new InvalidOperationException("No fixtures matched the specified filters.");
        }

        return selected;
    }

    public static async Task<(string ModelId, string ModelPath)> ResolveAsrModelAsync(
        BenchCliOptions options,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(options.ModelPath))
        {
            string explicitPath = Path.GetFullPath(options.ModelPath.Trim());
            if (AsrModelAdvisor.IsStreaming(options.ModelId) ? !Directory.Exists(explicitPath) : !File.Exists(explicitPath))
            {
                throw new FileNotFoundException($"Speech model not found: '{explicitPath}'.", explicitPath);
            }

            return (options.ModelId, explicitPath);
        }

        ModelCatalog catalog = ModelCatalog.LoadDefault();
        ModelCatalogEntry entry = catalog.GetRequired(options.ModelId);
        if (entry.Role != ModelRole.Asr)
        {
            throw new ArgumentException($"Model '{entry.Id}' has role '{entry.Role}', expected ASR.");
        }

        string fallbackCache = Path.Combine(Path.GetTempPath(), "subfloat-shared-models");
        string cacheRoot = !string.IsNullOrWhiteSpace(options.ModelDir)
            ? Path.GetFullPath(options.ModelDir.Trim())
            : ModelStore.ResolveRootDirectory(fallbackCache);

        var store = new ModelStore(cacheRoot);
        ModelInstallInfo info = store.GetInstallInfo(entry);
        if (info.IsInstalled)
        {
            return (entry.Id, info.ModelPath);
        }

        Console.Error.WriteLine($"Downloading ASR model '{entry.Id}' ({entry.TotalBytes / (1024.0 * 1024.0):F1} MB) into model cache...");
        using var downloader = new ModelDownloader(store);
        string downloaded = await downloader.DownloadAsync(entry, progress: null, cancellationToken).ConfigureAwait(false);
        return (entry.Id, downloaded);
    }

    public static (OpusMtTranslatorOptions? Options, string TranslatorId) ResolveLocalTranslator(BenchCliOptions cli)
    {
        if (cli.LocalTranslator == LocalTranslatorMode.None)
        {
            return (null, "none");
        }

        string? packRoot = FindOpusMtPackRoot(cli);
        string? nativePath = FindCt2NativeLibrary(cli);

        if (packRoot is null || nativePath is null)
        {
            if (cli.LocalTranslator == LocalTranslatorMode.Auto)
            {
                Console.Error.WriteLine(
                    "Note: --local-translator=auto did not find Opus-MT packs or native CT2 library; running ASR-only.");
                return (null, "none");
            }

            var missingParts = new List<string>(2);
            if (packRoot is null)
            {
                missingParts.Add("Opus-MT int8 packs (set SUBFLOAT_CT2_MODEL_DIR or --ct2-model-dir)");
            }

            if (nativePath is null)
            {
                string libName = OperatingSystem.IsWindows() ? "subfloat_ct2.dll" : "libsubfloat_ct2.so";
                missingParts.Add($"native shim {libName} (set SUBFLOAT_CT2_NATIVE or --ct2-native)");
            }

            throw new InvalidOperationException(
                $"Local translator 'opus-mt-ct2' requested, but missing: {string.Join(" and ", missingParts)}.");
        }

        var translatorOptions = new OpusMtTranslatorOptions(
            packRootDirectory: packRoot,
            nativeLibraryPath: nativePath,
            intraThreads: cli.TranslatorThreads);

        return (translatorOptions, "opus-mt-ct2");
    }

    private static string? FindOpusMtPackRoot(BenchCliOptions cli)
    {
        if (!string.IsNullOrWhiteSpace(cli.Ct2ModelDir))
        {
            string explicitRoot = Path.GetFullPath(cli.Ct2ModelDir.Trim());
            return HasOpusMtPack(explicitRoot) ? explicitRoot : null;
        }

        string?[] candidates =
        [
            Environment.GetEnvironmentVariable("SUBFLOAT_CT2_MODEL_DIR"),
            cli.ModelDir,
            Environment.GetEnvironmentVariable(ModelStore.ModelDirEnvironmentVariable),
        ];

        foreach (string? raw in candidates)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            string full = Path.GetFullPath(raw.Trim());
            if (HasOpusMtPack(full))
            {
                return full;
            }
        }

        return null;
    }

    private static bool HasOpusMtPack(string directory) =>
        Directory.Exists(directory)
        && (File.Exists(Path.Combine(directory, "opus-mt-en-vi", "model.bin"))
            || File.Exists(Path.Combine(directory, "opus-mt-vi-en", "model.bin")));

    private static string? FindCt2NativeLibrary(BenchCliOptions cli)
    {
        if (!string.IsNullOrWhiteSpace(cli.Ct2NativePath))
        {
            string explicitLib = Path.GetFullPath(cli.Ct2NativePath.Trim());
            return File.Exists(explicitLib) ? explicitLib : null;
        }

        string libName = OperatingSystem.IsWindows() ? "subfloat_ct2.dll" : "libsubfloat_ct2.so";
        string rid = OperatingSystem.IsWindows() ? "win-x64" : "linux-x64";

        string?[] candidates =
        [
            Environment.GetEnvironmentVariable("SUBFLOAT_CT2_NATIVE"),
            Path.Combine(AppContext.BaseDirectory, "runtimes", rid, "native", libName),
            Path.Combine(AppContext.BaseDirectory, libName),
        ];

        foreach (string? raw in candidates)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            string full = Path.GetFullPath(raw.Trim());
            if (File.Exists(full))
            {
                return full;
            }
        }

        return null;
    }

    private static double ReadWavDurationSeconds(string wavPath)
    {
        using FileStream stream = File.OpenRead(wavPath);
        var reader = new WavReader(stream);
        return (double)reader.FrameCount / reader.Format.SampleRate;
    }

    private static BenchFixtureSpec BuildLongEnglishFixture(
        string fixturesDir,
        ManifestDocument manifest,
        string tempDirectory,
        string? sourceLangOverride,
        int targetSeconds)
    {
        List<ManifestFixtureEntry> utterances = manifest.Fixtures
            .Where(static f => string.Equals(f.Language, "en", StringComparison.Ordinal)
                && string.Equals(f.Role, "utterance", StringComparison.Ordinal))
            .ToList();

        if (utterances.Count == 0)
        {
            throw new InvalidOperationException("No English utterance fixtures found to build long speech fixture.");
        }

        var trimmed = new (float[] Samples, int Start, int Length)[utterances.Count];
        for (int i = 0; i < utterances.Count; i++)
        {
            string wavPath = Path.Combine(fixturesDir, utterances[i].File);
            float[] raw = ReadCaptionSamples(wavPath);
            (int start, int length) = TrimSilenceRange(raw);
            trimmed[i] = (raw, start, length);
        }

        int sampleRate = AudioFormat.CaptionSampleRate;
        int targetSamples = checked(targetSeconds * sampleRate);
        int leadSamples = LeadingSilenceMs * sampleRate / 1000;
        int trailSamples = TrailingSilenceMs * sampleRate / 1000;
        int gapSamples = InterUtteranceGapMs * sampleRate / 1000;

        var picks = new List<int>();
        int totalSamples = leadSamples + trailSamples;
        int idx = 0;
        while (totalSamples < targetSamples)
        {
            if (picks.Count > 0)
            {
                totalSamples = checked(totalSamples + gapSamples);
            }

            int pick = idx % trimmed.Length;
            picks.Add(pick);
            totalSamples = checked(totalSamples + trimmed[pick].Length);
            idx++;
        }

        var combined = new float[totalSamples];
        var speechSpans = new List<SpeechSpan>(picks.Count);
        int writePos = leadSamples;
        for (int i = 0; i < picks.Count; i++)
        {
            if (i > 0)
            {
                writePos += gapSamples;
            }

            (float[] samples, int start, int length) = trimmed[picks[i]];
            samples.AsSpan(start, length).CopyTo(combined.AsSpan(writePos, length));
            speechSpans.Add(new SpeechSpan(SampleTime(writePos, sampleRate), SampleTime(writePos + length, sampleRate)));
            writePos += length;
        }

        string destPath = Path.Combine(tempDirectory, "en_long_speech_synthetic.wav");
        using (FileStream fs = File.Create(destPath))
        {
            WavWriter.Write(fs, AudioFormat.Caption, WavEncoding.Pcm16, combined);
        }

        double durationSec = (double)combined.Length / sampleRate;
        string lang = string.IsNullOrWhiteSpace(sourceLangOverride) ? "en" : sourceLangOverride.Trim();
        return new BenchFixtureSpec(
            Id: "en_long_speech_synthetic",
            WavPath: destPath,
            Language: lang,
            DurationSeconds: durationSec,
            ExpectedSegments: null,
            SpeechOnsetMs: LeadingSilenceMs,
            IsTemporary: true,
            SpeechSpans: speechSpans,
            ReferenceText: string.Join(' ', picks.Select(pick => utterances[pick].Text ?? string.Empty)));
    }

    private static TimeSpan SampleTime(long sample, int sampleRate) =>
        TimeSpan.FromTicks(sample * TimeSpan.TicksPerSecond / sampleRate);

    private static float[] ReadCaptionSamples(string path)
    {
        using FileStream fs = File.OpenRead(path);
        var reader = new WavReader(fs);
        if (reader.Format != AudioFormat.Caption)
        {
            throw new InvalidDataException($"Expected 16 kHz mono WAV at '{path}'.");
        }

        int total = checked((int)reader.FrameCount);
        var samples = new float[total];
        int offset = 0;
        while (offset < total)
        {
            int read = reader.ReadFrames(samples.AsSpan(offset));
            if (read == 0)
            {
                break;
            }

            offset += read;
        }

        return samples;
    }

    private static (int Start, int Length) TrimSilenceRange(ReadOnlySpan<float> samples)
    {
        int frameSize = AudioFormat.CaptionFrameSize;
        int firstSpeech = -1;
        int lastSpeechEnd = -1;

        for (int offset = 0; offset + frameSize <= samples.Length; offset += frameSize)
        {
            double sumSq = 0;
            ReadOnlySpan<float> frame = samples.Slice(offset, frameSize);
            for (int i = 0; i < frame.Length; i++)
            {
                double s = frame[i];
                sumSq += s * s;
            }

            if (Math.Sqrt(sumSq / frame.Length) >= SpeechRmsThreshold)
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

        int pad = SilencePadMs * AudioFormat.CaptionSampleRate / 1000;
        int start = Math.Max(0, firstSpeech - pad);
        int end = Math.Min(samples.Length, lastSpeechEnd + pad);
        return (start, end - start);
    }
}
