using SubFloat.Core.Audio;
using SubFloat.Core.Transcription;

namespace SubFloat.Core.Pipeline;

/// <summary>
/// Pins the decoder language of a run whose source language is auto-detect, so decoding does not pay for language
/// detection on every partial.
/// </summary>
/// <remarks>
/// <para>
/// Whisper detects the language with an extra full-context encoder pass on every decode that has no language. Measured
/// with the base model on the bench fixtures, per-decode real-time factor was p50 0.28 with a fixed language and
/// p50 2.1 (max 7.4) with detection, so a run left on auto-detect decodes far slower than real time on a CPU and
/// skips most of the speech.
/// </para>
/// <para>
/// Policy: until a language is pinned, every decode detects. A detection on a window of at least
/// <see cref="ConfidentSamples"/> pins at once; shorter windows pin when two detections in a row agree. Once pinned,
/// decodes run with the pinned language. A re-probe (one detecting decode on a window of at least
/// <see cref="ConfidentSamples"/>) runs at most once per <see cref="ReprobeInterval"/> and never two at a time. When a
/// re-probe hears another language, the next long window probes again at once to confirm it, so a real switch takes
/// one interval and a single glitch changes nothing. Requests with an explicit language pass through untouched.
/// </para>
/// <para>
/// Only decodes that produced speech text count: Whisper still guesses a language for intro music or noise, and a run
/// must not lock onto that guess. A cancelled, failed or empty re-probe does not spend the interval.
/// </para>
/// <para>
/// Bounds: two language codes, one timestamp, two flags and one cached options pair; no timers; one small record per new source
/// options instance (one per segment), never per decode. A new run creates a new instance, so state never outlives a run.
/// </para>
/// </remarks>
internal sealed class AutoLanguageTranscriber(ITranscriber inner, TimeProvider time) : ITranscriber
{
    /// <summary>Two seconds of 16 kHz audio: long enough for a reliable detection.</summary>
    internal const int ConfidentSamples = 2 * AudioFormat.CaptionSampleRate;

    /// <summary>How often a pinned run checks whether the spoken language changed.</summary>
    internal static readonly TimeSpan ReprobeInterval = TimeSpan.FromMinutes(5);

    private readonly ITranscriber inner = inner ?? throw new ArgumentNullException(nameof(inner));
    private readonly TimeProvider time = time ?? throw new ArgumentNullException(nameof(time));
    private readonly Lock gate = new();
    private string? pinned;
    private string? candidate;
    private long lastProbe;
    private bool reprobing;
    private bool confirmPending;
    private TranscriptionOptions? cachedSource;
    private TranscriptionOptions? cachedPinned;

    /// <summary>The language decodes currently run with, or <see langword="null"/> while still detecting.</summary>
    internal string? PinnedLanguage
    {
        get
        {
            lock (gate)
            {
                return pinned;
            }
        }
    }

    public async Task<TranscriptionResult> TranscribeAsync(
        ReadOnlyMemory<float> samples, TranscriptionOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Language is not null)
        {
            return await inner.TranscribeAsync(samples, options, cancellationToken).ConfigureAwait(false);
        }

        TranscriptionOptions? fixedOptions = null;
        bool reprobe = false;
        bool confirming = false;
        lock (gate)
        {
            if (pinned is not null)
            {
                bool due = samples.Length >= ConfidentSamples
                    && !reprobing
                    && (confirmPending || time.GetElapsedTime(lastProbe) >= ReprobeInterval);
                if (due)
                {
                    reprobing = true;
                    reprobe = true;
                    confirming = confirmPending;
                    confirmPending = false;
                }
                else
                {
                    fixedOptions = PinnedOptionsLocked(options);
                }
            }
        }

        if (fixedOptions is not null)
        {
            return await inner.TranscribeAsync(samples, fixedOptions, cancellationToken).ConfigureAwait(false);
        }

        bool observed = false;
        try
        {
            TranscriptionResult result = await inner.TranscribeAsync(samples, options, cancellationToken).ConfigureAwait(false);
            observed = Observe(result, samples.Length, reprobe, confirming);
            return result;
        }
        finally
        {
            if (reprobe)
            {
                lock (gate)
                {
                    reprobing = false;

                    // A confirmation that heard nothing is kept for the next long window.
                    if (!observed && confirming)
                    {
                        confirmPending = true;
                    }
                }
            }
        }
    }

    /// <summary>Records a detection; returns <see langword="false"/> when the decode heard no speech to judge by.</summary>
    private bool Observe(TranscriptionResult result, int sampleCount, bool reprobe, bool confirming)
    {
        if (string.IsNullOrWhiteSpace(result.Text) || string.IsNullOrWhiteSpace(result.Language))
        {
            return false;
        }

        string language = result.Language.Trim();
        lock (gate)
        {
            if (reprobe)
            {
                lastProbe = time.GetTimestamp();
            }

            if (pinned is null)
            {
                if (sampleCount >= ConfidentSamples || string.Equals(candidate, language, StringComparison.OrdinalIgnoreCase))
                {
                    Pin(language);
                }
                else
                {
                    candidate = language;
                }
            }
            else if (string.Equals(pinned, language, StringComparison.OrdinalIgnoreCase))
            {
                candidate = null;
                confirmPending = false;
            }
            else if (string.Equals(candidate, language, StringComparison.OrdinalIgnoreCase))
            {
                Pin(language);
            }
            else
            {
                candidate = language;

                // Only a scheduled re-probe earns an immediate confirmation, so noisy guesses cannot chain probes.
                confirmPending = reprobe && !confirming;
            }
        }

        return true;
    }

    private void Pin(string language)
    {
        pinned = language;
        candidate = null;
        confirmPending = false;
        cachedSource = null;
        cachedPinned = null;
        lastProbe = time.GetTimestamp();
    }

    private TranscriptionOptions PinnedOptionsLocked(TranscriptionOptions source)
    {
        if (!ReferenceEquals(cachedSource, source) || cachedPinned is null)
        {
            cachedSource = source;
            cachedPinned = source with { Language = pinned };
        }

        return cachedPinned;
    }
}
