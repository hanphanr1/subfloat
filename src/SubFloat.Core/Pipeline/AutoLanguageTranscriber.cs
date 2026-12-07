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
/// Policy: until a language is pinned, decodes detect. A detection on a window of at least
/// <see cref="ConfidentSamples"/> pins at once; shorter windows pin when two detections in a row agree. Once pinned,
/// decodes run with the pinned language and <see cref="LanguagePinned"/> is raised (once per pinned language). A
/// re-probe (one detecting decode on a window of at least <see cref="ConfidentSamples"/>) runs at most once per
/// <see cref="ReprobeInterval"/> and never two at a time. When a re-probe hears another language, the next long window
/// probes again at once to confirm it, so a real switch takes one interval and a single glitch changes nothing.
/// Requests with an explicit language pass through untouched.
/// </para>
/// <para>
/// Only decodes that produced speech text count: Whisper still guesses a language for intro music or noise, and a run
/// must not lock onto that guess. A cancelled, failed or empty re-probe does not spend the interval. Music must not keep
/// the decoder detecting either: after <see cref="MaxEmptyDetections"/> detecting decodes in a row heard nothing, a
/// run with a fallback language decodes provisionally in that language (no detection pass) and probes again only once
/// a provisional decode hears speech, at most once per <see cref="ProvisionalProbeInterval"/>. A provisional language
/// is never reported as detected.
/// </para>
/// <para>
/// Bounds: three language codes, two timestamps, a few counters and flags, and two cached options pairs; no timers;
/// one small record per new source options instance (one per segment), never per decode. A new run creates a new
/// instance, so state never outlives a run. <see cref="LanguagePinned"/> is raised outside the lock.
/// </para>
/// </remarks>
internal sealed class AutoLanguageTranscriber(ITranscriber inner, TimeProvider time, string? fallbackLanguage = null) : ITranscriber
{
    /// <summary>Two seconds of 16 kHz audio: long enough for a reliable detection.</summary>
    internal const int ConfidentSamples = 2 * AudioFormat.CaptionSampleRate;

    /// <summary>Detecting decodes in a row without speech after which a fallback language is used provisionally.</summary>
    internal const int MaxEmptyDetections = 3;

    /// <summary>How often a pinned run checks whether the spoken language changed.</summary>
    internal static readonly TimeSpan ReprobeInterval = TimeSpan.FromMinutes(5);

    /// <summary>The shortest time between two detection probes while decoding provisionally.</summary>
    internal static readonly TimeSpan ProvisionalProbeInterval = TimeSpan.FromSeconds(10);

    private readonly ITranscriber inner = inner ?? throw new ArgumentNullException(nameof(inner));
    private readonly TimeProvider time = time ?? throw new ArgumentNullException(nameof(time));
    private readonly string? fallback = string.IsNullOrWhiteSpace(fallbackLanguage) ? null : fallbackLanguage.Trim();
    private readonly Lock gate = new();
    private string? pinned;
    private string? candidate;
    private long lastProbe;
    private bool reprobing;
    private bool confirmPending;
    private int emptyDetections;
    private bool provisional;
    private bool probePending;
    private long lastProvisionalProbe;
    private bool hasProvisionalProbe;
    private TranscriptionOptions? cachedSource;
    private TranscriptionOptions? cachedPinned;
    private TranscriptionOptions? cachedFallbackSource;
    private TranscriptionOptions? cachedFallback;

    /// <summary>Raised once each time a language is pinned from speech, with its code. Never raised under the lock.</summary>
    public event Action<string>? LanguagePinned;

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

    /// <summary>Whether decodes currently run in the fallback language because nothing but music was heard.</summary>
    internal bool IsProvisional
    {
        get
        {
            lock (gate)
            {
                return provisional && pinned is null;
            }
        }
    }

    /// <summary>
    /// The language to decode in provisionally while music keeps detection from hearing speech: English unless the
    /// target already is English (then none, and detection continues).
    /// </summary>
    internal static string? FallbackFor(string? targetLanguage)
    {
        if (string.IsNullOrWhiteSpace(targetLanguage))
        {
            return "en";
        }

        ReadOnlySpan<char> code = targetLanguage.AsSpan().Trim();
        int separator = code.IndexOfAny('-', '_');
        return (separator < 0 ? code : code[..separator]).Equals("en", StringComparison.OrdinalIgnoreCase) ? null : "en";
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
        bool provisionalDecode = false;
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
            else if (provisional)
            {
                // The first speech after music is probed at once; later probes wait for the interval.
                bool probe = probePending && (candidate is not null || !hasProvisionalProbe ||
                    time.GetElapsedTime(lastProvisionalProbe) >= ProvisionalProbeInterval);
                if (probe)
                {
                    probePending = false;
                    hasProvisionalProbe = true;
                    lastProvisionalProbe = time.GetTimestamp();
                }
                else
                {
                    fixedOptions = FallbackOptionsLocked(options);
                    provisionalDecode = true;
                }
            }
        }

        if (fixedOptions is not null)
        {
            TranscriptionResult fixedResult = await inner.TranscribeAsync(samples, fixedOptions, cancellationToken).ConfigureAwait(false);
            if (provisionalDecode && !string.IsNullOrWhiteSpace(fixedResult.Text))
            {
                lock (gate)
                {
                    // Speech at last: detect it on the next window.
                    probePending = true;
                }
            }

            return fixedResult;
        }

        bool observed = false;
        string? pinnedNow = null;
        try
        {
            TranscriptionResult result = await inner.TranscribeAsync(samples, options, cancellationToken).ConfigureAwait(false);
            observed = Observe(result, samples.Length, reprobe, confirming, out pinnedNow);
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

            if (pinnedNow is not null)
            {
                RaisePinned(pinnedNow);
            }
        }
    }

    /// <summary>Records a detection; returns <see langword="false"/> when the decode heard no speech to judge by.</summary>
    private bool Observe(TranscriptionResult result, int sampleCount, bool reprobe, bool confirming, out string? pinnedNow)
    {
        pinnedNow = null;
        if (string.IsNullOrWhiteSpace(result.Text) || string.IsNullOrWhiteSpace(result.Language))
        {
            lock (gate)
            {
                if (pinned is null && !reprobe && ++emptyDetections >= MaxEmptyDetections && fallback is not null)
                {
                    provisional = true;
                }
            }

            return false;
        }

        string language = result.Language.Trim();
        lock (gate)
        {
            emptyDetections = 0;
            if (reprobe)
            {
                lastProbe = time.GetTimestamp();
            }

            if (pinned is null)
            {
                if (sampleCount >= ConfidentSamples || string.Equals(candidate, language, StringComparison.OrdinalIgnoreCase))
                {
                    pinnedNow = Pin(language);
                }
                else
                {
                    candidate = language;
                    probePending = provisional;
                }
            }
            else if (string.Equals(pinned, language, StringComparison.OrdinalIgnoreCase))
            {
                candidate = null;
                confirmPending = false;
            }
            else if (string.Equals(candidate, language, StringComparison.OrdinalIgnoreCase))
            {
                pinnedNow = Pin(language);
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

    private string Pin(string language)
    {
        pinned = language;
        candidate = null;
        confirmPending = false;
        provisional = false;
        probePending = false;
        cachedSource = null;
        cachedPinned = null;
        lastProbe = time.GetTimestamp();
        return language;
    }

    private void RaisePinned(string language)
    {
        if (LanguagePinned is not { } handlers)
        {
            return;
        }

        foreach (Action<string> handler in Delegate.EnumerateInvocationList(handlers))
        {
            try
            {
                handler(language);
            }
            catch (Exception)
            {
                // A subscriber must not fail the decode.
            }
        }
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

    private TranscriptionOptions FallbackOptionsLocked(TranscriptionOptions source)
    {
        if (!ReferenceEquals(cachedFallbackSource, source) || cachedFallback is null)
        {
            cachedFallbackSource = source;
            cachedFallback = source with { Language = fallback };
        }

        return cachedFallback;
    }
}
