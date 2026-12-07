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
/// <see cref="ConfidentSamples"/>) runs at most once per <see cref="ReprobeInterval"/>, and the pinned language changes
/// only when two re-probes in a row agree on another language. Requests with an explicit language pass through untouched.
/// </para>
/// <para>
/// Bounds: two language codes, one timestamp and one cached options pair; no timers; one small record per new source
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
        lock (gate)
        {
            if (pinned is not null &&
                (samples.Length < ConfidentSamples || time.GetElapsedTime(lastProbe) < ReprobeInterval))
            {
                fixedOptions = PinnedOptionsLocked(options);
            }
            else if (pinned is not null)
            {
                // Claim this interval's re-probe before decoding so a concurrent caller does not probe as well.
                lastProbe = time.GetTimestamp();
            }
        }

        if (fixedOptions is not null)
        {
            return await inner.TranscribeAsync(samples, fixedOptions, cancellationToken).ConfigureAwait(false);
        }

        TranscriptionResult result = await inner.TranscribeAsync(samples, options, cancellationToken).ConfigureAwait(false);
        Observe(result.Language, samples.Length);
        return result;
    }

    private void Observe(string? detected, int sampleCount)
    {
        if (string.IsNullOrWhiteSpace(detected))
        {
            return;
        }

        string language = detected.Trim();
        lock (gate)
        {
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
            }
            else if (string.Equals(candidate, language, StringComparison.OrdinalIgnoreCase))
            {
                Pin(language);
            }
            else
            {
                candidate = language;
            }
        }
    }

    private void Pin(string language)
    {
        pinned = language;
        candidate = null;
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
