using System.Globalization;

namespace SubFloat.Bench;

internal enum LocalTranslatorMode
{
    None,
    OpusMtCt2,
    Auto,
}

internal enum OutputFormat
{
    Markdown,
    Json,
    Both,
}

internal sealed record BenchCliOptions
{
    public const string DefaultModelId = "whisper-tiny";
    public const int DefaultThreads = 2;
    public const int DefaultTranslatorThreads = 2;
    public const int DefaultVadEndSilenceMs = 500;
    public const int DefaultMinAudioContextSize = 256;
    public const string DefaultTargetLanguage = "vi";
    public const int DefaultLongSeconds = 35;

    public string ModelId { get; init; } = DefaultModelId;

    public string? ModelPath { get; init; }

    public string? ModelDir { get; init; }

    public string? FixturesDir { get; init; }

    public IReadOnlyList<string> FixtureIds { get; init; } = [];

    public string? LanguageFilter { get; init; }

    public string? WavPath { get; init; }

    public bool IncludeLongFixture { get; init; }

    /// <summary>Length of the synthesized continuous-speech fixture.</summary>
    public int LongSeconds { get; init; } = DefaultLongSeconds;

    /// <summary>Run only the synthesized long fixture.</summary>
    public bool LongOnly { get; init; }

    /// <summary>Replay through <c>CaptureReplaySource</c>: 10 ms packets on the wall clock, bursting after a stall.</summary>
    public bool Loopback { get; init; }

    /// <summary>Busy background threads competing for the CPU while the bench runs.</summary>
    public int CpuLoadThreads { get; init; }

    /// <summary>Fail (exit 4) when a fixture with known speech spans covers less than this fraction of them.</summary>
    public double? MinCoverage { get; init; }

    /// <summary>Fail (exit 5) when the first partial comes later than this after the speech onset (script or VAD p95).</summary>
    public double? MaxFirstPartialMs { get; init; }

    /// <summary>Fail (exit 6) when the active peak RSS / working set exceeds this many MB.</summary>
    public double? MaxRssMb { get; init; }

    /// <summary>Size ASR threads like the app does (one per physical core, at most four) instead of <see cref="Threads"/>.</summary>
    public bool AutoThreads { get; init; }

    public double Speed { get; init; } = 1.0;

    public int Threads { get; init; } = DefaultThreads;

    public bool AutoScaleAudioContext { get; init; } = true;

    public int MinAudioContextSize { get; init; } = DefaultMinAudioContextSize;

    public LocalTranslatorMode LocalTranslator { get; init; } = LocalTranslatorMode.None;

    public string? Ct2ModelDir { get; init; }

    public string? Ct2NativePath { get; init; }

    public int TranslatorThreads { get; init; } = DefaultTranslatorThreads;

    public string? SourceLanguageOverride { get; init; }

    public string TargetLanguage { get; init; } = DefaultTargetLanguage;

    public int VadEndSilenceMs { get; init; } = DefaultVadEndSilenceMs;

    public double? FixtureTimeoutSeconds { get; init; }

    public string? JsonOutputPath { get; init; }

    public string? MarkdownOutputPath { get; init; }

    public OutputFormat Format { get; init; } = OutputFormat.Markdown;

    public bool ShowHelp { get; init; }

    public static string Usage => """
        SubFloat.Bench - streaming caption pipeline benchmark (real-time simulation)

        Usage:
          dotnet run --project tools/SubFloat.Bench -c Release -- [options]

        Options:
          --model <id>                 Catalog ASR model id (default: whisper-tiny), e.g. sherpa-zipformer-en-int8
          --model-path <path>          Direct path to a ggml Whisper model file (or a streaming pack directory)
          --model-dir <dir>            Shared model cache directory (default: SUBFLOAT_MODEL_DIR)
          --fixtures-dir <dir>         Directory containing scripts.json and speech WAVs
          --fixture <id[,id...]>       Run only the named fixture id(s) (repeatable)
          --language <code>            Filter manifest fixtures by language (e.g. en, vi)
          --wav <path>                 Run a single WAV file instead of the fixture manifest
          --include-long               Also synthesize and run a >= 35 s continuous speech fixture
          --long-seconds <int>         Length of the continuous speech fixture, 10..3600 (implies --include-long)
          --long-only                  Run only the continuous speech fixture (implies --include-long)
          --loopback                   Replay like a capture device: 10 ms packets on the wall clock (needs --speed 1)
          --cpu-load <int>             Busy background threads competing for the CPU, 0..64 (default: 0)
          --min-coverage <0..1>        Exit 4 when captions cover less of the known speech than this
          --max-first-partial-ms <ms>  Exit 5 when the first partial after the script onset (max) or the VAD
                                       onset (p95) is later than this
          --max-rss-mb <MB>            Exit 6 when the active peak RSS / working set is above this
          --speed <number|inf>         Playback speed multiplier (default: 1.0 = real-time)
          --threads <int|auto>         ASR CPU threads, or 'auto' to size them like the app (default: 2; 'auto'
                                       gives the streaming model one thread, as the app does)
          --auto-audio-ctx[=bool]      Enable Whisper audio_ctx window scaling (default: true)
          --min-audio-ctx <int>        Lower bound on scaled audio_ctx steps, 1..1500 (default: 256)
          --local-translator <mode>    Local translator: none (default), opus-mt-ct2, auto
          --ct2-model-dir <dir>        Opus-MT CTranslate2 pack directory (default: SUBFLOAT_CT2_MODEL_DIR)
          --ct2-native <path>          Path to libsubfloat_ct2.so / subfloat_ct2.dll (default: SUBFLOAT_CT2_NATIVE)
          --translator-threads <int>   Opus-MT intra-op CPU threads (default: 2)
          --source-lang <code>         Override source language (or 'auto')
          --target-lang <code>         Target translation language (default: vi)
          --vad-end-ms <int>           VAD end-of-speech silence in ms, 300..800 (default: 500)
          --fixture-timeout <seconds>  Max wait per fixture for SourceEnded (default: audio/speed + 30 s)
          --json <path>                Write JSON report to file
          --markdown <path>            Write Markdown report to file
          --format <markdown|json|both> Output format printed to stdout (default: markdown)
          -h, --help                   Show this help text
        """;

    public static bool TryParse(string[] args, out BenchCliOptions options, out string? error)
    {
        options = new BenchCliOptions();
        error = null;

        string modelId = DefaultModelId;
        string? modelPath = null;
        string? modelDir = null;
        string? fixturesDir = null;
        var fixtureIds = new List<string>();
        string? languageFilter = null;
        string? wavPath = null;
        bool includeLong = false;
        int longSeconds = DefaultLongSeconds;
        bool longOnly = false;
        bool loopback = false;
        int cpuLoad = 0;
        double? minCoverage = null;
        double? maxFirstPartialMs = null;
        double? maxRssMb = null;
        bool autoThreads = false;
        double speed = 1.0;
        int threads = DefaultThreads;
        bool autoAudioCtx = true;
        int minAudioCtx = DefaultMinAudioContextSize;
        LocalTranslatorMode localTranslator = LocalTranslatorMode.None;
        string? ct2ModelDir = null;
        string? ct2NativePath = null;
        int translatorThreads = DefaultTranslatorThreads;
        string? sourceLang = null;
        string targetLang = DefaultTargetLanguage;
        int vadEndMs = DefaultVadEndSilenceMs;
        double? fixtureTimeoutSec = null;
        string? jsonPath = null;
        string? markdownPath = null;
        OutputFormat format = OutputFormat.Markdown;
        bool showHelp = false;

        for (int i = 0; i < args.Length; i++)
        {
            string raw = args[i];
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            if (raw is "-h" or "--help")
            {
                showHelp = true;
                continue;
            }

            string key;
            string? inlineValue = null;
            int eq = raw.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0 && raw.StartsWith("--", StringComparison.Ordinal))
            {
                key = raw[..eq];
                inlineValue = raw[(eq + 1)..];
            }
            else
            {
                key = raw;
            }

            string? TakeValue(string flagName, out string? parseError)
            {
                if (inlineValue is not null)
                {
                    if (string.IsNullOrWhiteSpace(inlineValue))
                    {
                        parseError = $"Option '{flagName}' requires a non-empty value.";
                        return null;
                    }

                    parseError = null;
                    return inlineValue.Trim();
                }

                if (i + 1 >= args.Length)
                {
                    parseError = $"Option '{flagName}' requires a value.";
                    return null;
                }

                i++;
                string next = args[i].Trim();
                if (next.Length == 0)
                {
                    parseError = $"Option '{flagName}' requires a non-empty value.";
                    return null;
                }

                parseError = null;
                return next;
            }

            switch (key)
            {
                case "--model":
                    modelId = TakeValue(key, out error) ?? string.Empty;
                    if (error is not null)
                    {
                        return false;
                    }

                    break;

                case "--model-path":
                    modelPath = TakeValue(key, out error);
                    if (error is not null)
                    {
                        return false;
                    }

                    break;

                case "--model-dir":
                    modelDir = TakeValue(key, out error);
                    if (error is not null)
                    {
                        return false;
                    }

                    break;

                case "--fixtures-dir":
                    fixturesDir = TakeValue(key, out error);
                    if (error is not null)
                    {
                        return false;
                    }

                    break;

                case "--fixture":
                    string? fixtureArg = TakeValue(key, out error);
                    if (error is not null)
                    {
                        return false;
                    }

                    foreach (string part in fixtureArg!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        fixtureIds.Add(part);
                    }

                    break;

                case "--language":
                    languageFilter = TakeValue(key, out error);
                    if (error is not null)
                    {
                        return false;
                    }

                    break;

                case "--wav":
                    wavPath = TakeValue(key, out error);
                    if (error is not null)
                    {
                        return false;
                    }

                    break;

                case "--include-long":
                    if (inlineValue is null)
                    {
                        includeLong = true;
                    }
                    else if (!bool.TryParse(inlineValue, out includeLong))
                    {
                        error = $"Invalid boolean value for '--include-long': '{inlineValue}'.";
                        return false;
                    }

                    break;

                case "--long-seconds":
                    string? longArg = TakeValue(key, out error);
                    if (error is not null)
                    {
                        return false;
                    }

                    if (!int.TryParse(longArg, NumberStyles.Integer, CultureInfo.InvariantCulture, out longSeconds)
                        || longSeconds < 10
                        || longSeconds > 3600)
                    {
                        error = $"Invalid --long-seconds '{longArg}'. Expected an integer between 10 and 3600.";
                        return false;
                    }

                    includeLong = true;
                    break;

                case "--long-only":
                    longOnly = true;
                    includeLong = true;
                    break;

                case "--loopback":
                    loopback = true;
                    break;

                case "--cpu-load":
                    string? loadArg = TakeValue(key, out error);
                    if (error is not null)
                    {
                        return false;
                    }

                    if (!int.TryParse(loadArg, NumberStyles.Integer, CultureInfo.InvariantCulture, out cpuLoad)
                        || cpuLoad < 0
                        || cpuLoad > 64)
                    {
                        error = $"Invalid --cpu-load '{loadArg}'. Expected an integer between 0 and 64.";
                        return false;
                    }

                    break;

                case "--min-coverage":
                    string? coverageArg = TakeValue(key, out error);
                    if (error is not null)
                    {
                        return false;
                    }

                    if (!double.TryParse(coverageArg, NumberStyles.Float, CultureInfo.InvariantCulture, out double coverage)
                        || double.IsNaN(coverage)
                        || coverage < 0
                        || coverage > 1)
                    {
                        error = $"Invalid --min-coverage '{coverageArg}'. Expected a number between 0 and 1.";
                        return false;
                    }

                    minCoverage = coverage;
                    break;

                case "--max-first-partial-ms":
                case "--max-rss-mb":
                    string? limitArg = TakeValue(key, out error);
                    if (error is not null)
                    {
                        return false;
                    }

                    if (!double.TryParse(limitArg, NumberStyles.Float, CultureInfo.InvariantCulture, out double limit)
                        || !double.IsFinite(limit)
                        || limit <= 0)
                    {
                        error = $"Invalid {key} '{limitArg}'. Expected a positive number.";
                        return false;
                    }

                    if (key == "--max-rss-mb")
                    {
                        maxRssMb = limit;
                    }
                    else
                    {
                        maxFirstPartialMs = limit;
                    }

                    break;

                case "--speed":
                    string? speedArg = TakeValue(key, out error);
                    if (error is not null)
                    {
                        return false;
                    }

                    if (speedArg!.Equals("inf", StringComparison.OrdinalIgnoreCase)
                        || speedArg.Equals("infinity", StringComparison.OrdinalIgnoreCase))
                    {
                        speed = double.PositiveInfinity;
                    }
                    else if (!double.TryParse(speedArg, NumberStyles.Float, CultureInfo.InvariantCulture, out speed)
                        || double.IsNaN(speed)
                        || speed <= 0)
                    {
                        error = $"Invalid speed '{speedArg}'. Expected a positive number or 'inf'.";
                        return false;
                    }

                    break;

                case "--threads":
                    string? threadsArg = TakeValue(key, out error);
                    if (error is not null)
                    {
                        return false;
                    }

                    if (string.Equals(threadsArg, "auto", StringComparison.OrdinalIgnoreCase))
                    {
                        autoThreads = true;
                    }
                    else if (!int.TryParse(threadsArg, NumberStyles.Integer, CultureInfo.InvariantCulture, out threads)
                        || threads < 1
                        || threads > 64)
                    {
                        error = $"Invalid --threads '{threadsArg}'. Expected 'auto' or an integer between 1 and 64.";
                        return false;
                    }

                    break;

                case "--auto-audio-ctx":
                    if (inlineValue is null)
                    {
                        autoAudioCtx = true;
                    }
                    else if (!bool.TryParse(inlineValue, out autoAudioCtx))
                    {
                        error = $"Invalid boolean value for '--auto-audio-ctx': '{inlineValue}'.";
                        return false;
                    }

                    break;

                case "--min-audio-ctx":
                    string? minCtxArg = TakeValue(key, out error);
                    if (error is not null)
                    {
                        return false;
                    }

                    if (!int.TryParse(minCtxArg, NumberStyles.Integer, CultureInfo.InvariantCulture, out minAudioCtx)
                        || minAudioCtx < 1
                        || minAudioCtx > 1_500)
                    {
                        error = $"Invalid --min-audio-ctx '{minCtxArg}'. Expected an integer between 1 and 1500.";
                        return false;
                    }

                    break;

                case "--local-translator":
                    string? transArg = TakeValue(key, out error);
                    if (error is not null)
                    {
                        return false;
                    }

                    if (transArg!.Equals("none", StringComparison.OrdinalIgnoreCase)
                        || transArg.Equals("off", StringComparison.OrdinalIgnoreCase))
                    {
                        localTranslator = LocalTranslatorMode.None;
                    }
                    else if (transArg.Equals("opus-mt-ct2", StringComparison.OrdinalIgnoreCase))
                    {
                        localTranslator = LocalTranslatorMode.OpusMtCt2;
                    }
                    else if (transArg.Equals("auto", StringComparison.OrdinalIgnoreCase))
                    {
                        localTranslator = LocalTranslatorMode.Auto;
                    }
                    else
                    {
                        error = $"Unsupported --local-translator value '{transArg}'. Expected 'none', 'opus-mt-ct2', or 'auto'.";
                        return false;
                    }

                    break;

                case "--ct2-model-dir":
                    ct2ModelDir = TakeValue(key, out error);
                    if (error is not null)
                    {
                        return false;
                    }

                    break;

                case "--ct2-native":
                    ct2NativePath = TakeValue(key, out error);
                    if (error is not null)
                    {
                        return false;
                    }

                    break;

                case "--translator-threads":
                    string? tThreadsArg = TakeValue(key, out error);
                    if (error is not null)
                    {
                        return false;
                    }

                    if (!int.TryParse(tThreadsArg, NumberStyles.Integer, CultureInfo.InvariantCulture, out translatorThreads)
                        || translatorThreads < 1
                        || translatorThreads > 16)
                    {
                        error = $"Invalid --translator-threads '{tThreadsArg}'. Expected an integer between 1 and 16.";
                        return false;
                    }

                    break;

                case "--source-lang":
                    sourceLang = TakeValue(key, out error);
                    if (error is not null)
                    {
                        return false;
                    }

                    break;

                case "--target-lang":
                    targetLang = TakeValue(key, out error) ?? DefaultTargetLanguage;
                    if (error is not null)
                    {
                        return false;
                    }

                    break;

                case "--vad-end-ms":
                    string? vadArg = TakeValue(key, out error);
                    if (error is not null)
                    {
                        return false;
                    }

                    if (!int.TryParse(vadArg, NumberStyles.Integer, CultureInfo.InvariantCulture, out vadEndMs)
                        || vadEndMs < 300
                        || vadEndMs > 800)
                    {
                        error = $"Invalid --vad-end-ms '{vadArg}'. Expected an integer between 300 and 800.";
                        return false;
                    }

                    break;

                case "--fixture-timeout":
                    string? timeoutArg = TakeValue(key, out error);
                    if (error is not null)
                    {
                        return false;
                    }

                    if (!double.TryParse(timeoutArg, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedTimeout)
                        || !double.IsFinite(parsedTimeout)
                        || parsedTimeout <= 0)
                    {
                        error = $"Invalid --fixture-timeout '{timeoutArg}'. Expected a positive finite number of seconds.";
                        return false;
                    }

                    fixtureTimeoutSec = parsedTimeout;
                    break;

                case "--json":
                    jsonPath = TakeValue(key, out error);
                    if (error is not null)
                    {
                        return false;
                    }

                    break;

                case "--markdown":
                    markdownPath = TakeValue(key, out error);
                    if (error is not null)
                    {
                        return false;
                    }

                    break;

                case "--format":
                    string? fmtArg = TakeValue(key, out error);
                    if (error is not null)
                    {
                        return false;
                    }

                    if (fmtArg!.Equals("markdown", StringComparison.OrdinalIgnoreCase)
                        || fmtArg.Equals("md", StringComparison.OrdinalIgnoreCase))
                    {
                        format = OutputFormat.Markdown;
                    }
                    else if (fmtArg.Equals("json", StringComparison.OrdinalIgnoreCase))
                    {
                        format = OutputFormat.Json;
                    }
                    else if (fmtArg.Equals("both", StringComparison.OrdinalIgnoreCase))
                    {
                        format = OutputFormat.Both;
                    }
                    else
                    {
                        error = $"Invalid --format '{fmtArg}'. Expected 'markdown', 'json', or 'both'.";
                        return false;
                    }

                    break;

                default:
                    error = $"Unknown option '{raw}'. Pass --help for usage.";
                    return false;
            }
        }

        if (!showHelp && wavPath is not null && (fixtureIds.Count > 0 || includeLong))
        {
            error = "Cannot combine --wav with --fixture or --include-long.";
            return false;
        }

        if (!showHelp && loopback && speed != 1.0)
        {
            error = "--loopback replays in real time; it cannot be combined with --speed.";
            return false;
        }

        if (!showHelp && longOnly && fixtureIds.Count > 0)
        {
            error = "Cannot combine --long-only with --fixture.";
            return false;
        }

        options = new BenchCliOptions
        {
            ModelId = modelId,
            ModelPath = modelPath,
            ModelDir = modelDir,
            FixturesDir = fixturesDir,
            FixtureIds = fixtureIds,
            LanguageFilter = languageFilter,
            WavPath = wavPath,
            IncludeLongFixture = includeLong,
            LongSeconds = longSeconds,
            LongOnly = longOnly,
            Loopback = loopback,
            CpuLoadThreads = cpuLoad,
            MinCoverage = minCoverage,
            MaxFirstPartialMs = maxFirstPartialMs,
            MaxRssMb = maxRssMb,
            AutoThreads = autoThreads,
            Speed = speed,
            Threads = threads,
            AutoScaleAudioContext = autoAudioCtx,
            MinAudioContextSize = minAudioCtx,
            LocalTranslator = localTranslator,
            Ct2ModelDir = ct2ModelDir,
            Ct2NativePath = ct2NativePath,
            TranslatorThreads = translatorThreads,
            SourceLanguageOverride = sourceLang,
            TargetLanguage = targetLang,
            VadEndSilenceMs = vadEndMs,
            FixtureTimeoutSeconds = fixtureTimeoutSec,
            JsonOutputPath = jsonPath,
            MarkdownOutputPath = markdownPath,
            Format = format,
            ShowHelp = showHelp,
        };
        return true;
    }
}
