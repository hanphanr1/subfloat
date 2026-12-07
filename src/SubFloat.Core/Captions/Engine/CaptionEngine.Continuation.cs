using System.Buffers;
using System.Text;
using SubFloat.Core.Audio;
using SubFloat.Core.Text;
using SubFloat.Core.Transcription;
using SubFloat.Core.Vad;

namespace SubFloat.Core.Captions.Engine;

public sealed partial class CaptionEngine
{
    /// <summary>Window length from which the agreed words are committed at a decoder timestamp (six seconds).</summary>
    internal const int CommitSamples = 6 * AudioFormat.CaptionSampleRate;

    /// <summary>Window bound: input splits the window here even while a partial decode is still running (eight seconds).</summary>
    internal const int MaxWindowSamples = 8 * AudioFormat.CaptionSampleRate;

    /// <summary>Shortest window committed early because its partial would overrun the bound (three seconds).</summary>
    private const int MinimumCommitSamples = 3 * AudioFormat.CaptionSampleRate;

    /// <summary>A window this long whose decode heard nothing is trimmed (two seconds).</summary>
    private const int MusicTrimSamples = 2 * AudioFormat.CaptionSampleRate;

    /// <summary>Audio a trimmed window keeps, so a word starting at its end is not lost (one second).</summary>
    private const int MusicKeepSamples = AudioFormat.CaptionSampleRate;

    private const int MaxHypothesisCharacters = 4_096;
    private const int RecentDecodes = 4;
    private const long MaxFinalLagSamples = 10L * AudioFormat.CaptionSampleRate;
    private const int LaggingFinalsForSlow = 2;
    private const double SlowRealTimeFactor = 0.8;
    private const double RecoveredRealTimeFactor = 0.7;

    private static readonly TimeSpan SlowThreshold = TimeSpan.FromSeconds(5);

    private CaptionEngineState ReadyState => slow ? CaptionEngineState.Slow : CaptionEngineState.Listening;

    private TranscriptionOptions OptionsFor(Decode decode)
    {
        if (!engineOptions.UseAudioContextHint)
        {
            return decode.Options;
        }

        const int samplesPerEncoderStep = AudioFormat.CaptionSampleRate / 50;
        int context = Math.Min(1_500, (decode.SampleCount + samplesPerEncoderStep - 1) / samplesPerEncoderStep);
        return decode.Options.AudioContextSize == context
            ? decode.Options
            : decode.Options with { AudioContextSize = context };
    }

    private string PrepareHypothesis(Decode decode, TranscriptionResult result, string? language)
    {
        if (result.Text is not { Length: > 0 and <= MaxHypothesisCharacters })
        {
            return string.Empty;
        }

        var filtered = hallucinations.Evaluate(result.Text, language, decode.Rms, decode.NoiseFloor);
        if (!filtered.IsKept)
        {
            return string.Empty;
        }

        return BoundaryDedup.RemoveOverlap(decode.PreviousText, filtered.CleanedText, language);
    }

    private static (int Samples, int TextLength) FindWordCut(
        Decode decode, TranscriptionResult result, string hypothesis, string committed, string? language)
    {
        var raw = result.Text.AsSpan().TrimEnd();
        if (committed.Length == 0 || result.WordBoundaries is not { Count: > 0 } boundaries ||
            boundaries.Count > raw.Length || !raw.EndsWith(hypothesis, StringComparison.Ordinal))
        {
            return default;
        }

        bool wordLanguage = !TextUnits.IsCharacterLanguage(language);
        int start = raw.Length - hypothesis.Length;
        // Only trust offsets that map to the shown committed prefix after normalisation and deduplication.
        for (int i = boundaries.Count - 1; i >= 0; i--)
        {
            var boundary = boundaries[i];
            if (boundary.TextEnd <= start || boundary.TextEnd > start + hypothesis.Length ||
                boundary.EndSample <= 0 || boundary.EndSample > decode.SampleCount)
            {
                continue;
            }

            int length = boundary.TextEnd - start;
            if (length > committed.Length || char.IsHighSurrogate(committed[length - 1]) ||
                (wordLanguage && ((length < committed.Length && committed[length] != ' ') ||
                    (length < hypothesis.Length && hypothesis[length] != ' '))))
            {
                continue;
            }

            if (committed.AsSpan().StartsWith(hypothesis.AsSpan(0, length), StringComparison.OrdinalIgnoreCase))
            {
                return (boundary.EndSample, length);
            }
        }

        return default;
    }

    private bool ExceedsVisibleLines(string text, string? language)
    {
        int width = engineOptions.VisibleCellsPerLine;
        int lines = 1;
        int used = 0;
        if (TextUnits.IsCharacterLanguage(language))
        {
            foreach (Rune rune in text.EnumerateRunes())
            {
                int cells = TextUnits.GetCellWidth(rune);
                if (cells > width - used)
                {
                    lines++;
                    used = 0;
                }

                used += cells;
            }

            return lines > 2;
        }

        foreach (Range range in text.AsSpan().Split(' '))
        {
            int cells = 0;
            foreach (Rune rune in text.AsSpan()[range].EnumerateRunes())
            {
                cells += TextUnits.GetCellWidth(rune);
            }

            if (cells == 0)
            {
                continue;
            }

            if (used > 0)
            {
                if (cells >= width - used)
                {
                    lines++;
                    used = 0;
                }
                else
                {
                    used++; // The separator occupies one cell.
                }
            }

            // A long unbreakable word wraps over as many lines as its cells require.
            lines += (used + cells - 1) / width;
            used = ((used + cells - 1) % width) + 1;
            if (lines > 2)
            {
                return true;
            }
        }

        return false;
    }
    private void ObserveDecodeLocked(TimeSpan elapsed, int sampleCount)
    {
        var audio = SampleDuration(sampleCount);
        if (elapsed > audio && elapsed >= SlowThreshold)
        {
            // One decode this long already leaves the captions seconds behind.
            MarkSlowLocked();
        }

        if (!warmedUp)
        {
            // The first decode of a run pays one-off costs (caches, thread start-up) and is not representative.
            warmedUp = true;
            return;
        }

        recentDecodeTicks[recentNext] = Math.Max(0, elapsed.Ticks);
        recentAudioTicks[recentNext] = audio.Ticks;
        recentNext = (recentNext + 1) % RecentDecodes;
        recentCount = Math.Min(recentCount + 1, RecentDecodes);
        if (recentCount < RecentDecodes)
        {
            return;
        }

        long decodeTotal = 0;
        long audioTotal = 0;
        for (int index = 0; index < RecentDecodes; index++)
        {
            decodeTotal += recentDecodeTicks[index];
            audioTotal += recentAudioTicks[index];
        }

        double factor = audioTotal > 0 ? (double)decodeTotal / audioTotal : double.MaxValue;
        Interlocked.Exchange(ref recentRealTimeFactor, BitConverter.DoubleToInt64Bits(factor));
        if (factor > SlowRealTimeFactor)
        {
            MarkSlowLocked();
        }
        else if (factor < RecoveredRealTimeFactor && slow)
        {
            slow = false;
            ChangeStateLocked(new(CaptionEngineState.Listening));
        }
    }

    /// <summary>
    /// Whether a partial of the active window would still be decoding when the window reaches its bound: at the recent
    /// factor the window grows past eight seconds during the decode, and the split would then cancel it, so the audio
    /// would be decoded twice. Windows under three seconds always get their partial, so commits never shrink to tiny
    /// finals. A committed window joins the single queued final, so this never builds a backlog.
    /// </summary>
    private bool PartialWouldOverrunLocked(Segment segment)
    {
        double load = RecentRealTimeFactor;
        return load > 0 && segment.SampleCount >= MinimumCommitSamples &&
            segment.SampleCount + (segment.SampleCount * Math.Min(load, 10)) >= maxWindowSamples;
    }

    /// <summary>
    /// A decoder just under real time can keep up on average yet leave finals far behind live audio: two finals in a
    /// row more than ten seconds behind the newest input also count as slow.
    /// </summary>
    private void ObserveLagLocked(long finalEndSample)
    {
        laggingFinals = liveSample - finalEndSample > MaxFinalLagSamples ? laggingFinals + 1 : 0;
        if (laggingFinals >= LaggingFinalsForSlow)
        {
            MarkSlowLocked();
        }
    }

    private void MarkSlowLocked()
    {
        if (!slow)
        {
            slow = true;
            ChangeStateLocked(new(CaptionEngineState.Slow));
        }
    }

    private void ResetRecentLocked()
    {
        laggingFinals = 0;
        liveSample = 0;
        recentCount = 0;
        recentNext = 0;
        warmedUp = false;
        Interlocked.Exchange(ref recentRealTimeFactor, 0);
    }

    /// <summary>Commits the words that end at a decoder timestamp and continues in place after them.</summary>
    private FinalizedEvent? CommitWordsLocked(
        Segment segment, PartialUpdatedEvent partial, (int Samples, int TextLength) wordCut)
    {
        string text = partial.Committed[..wordCut.TextLength];
        var end = segment.Start.StartTime + SampleDuration(wordCut.Samples);
        var final = new FinalizedEvent(segment.Start.SegmentId, text, segment.Start.StartTime, end, partial.Language);
        ContinueLocked(segment, wordCut.Samples, text);
        segment.Stabilizer.Reset();
        segment.Prefixes.Reset();
        return final;
    }

    /// <summary>Drops the first <paramref name="cut"/> samples of a window that has produced no text.</summary>
    private void TrimWindowLocked(Segment segment, int cut)
    {
        if (cut <= 0 || cut >= segment.SampleCount)
        {
            return;
        }

        ContinueLocked(segment, cut, segment.PreviousFinal);
        segment.Stabilizer.Reset();
        segment.Prefixes.Reset();
    }

    /// <summary>
    /// Ends the active window at the quietest 40 ms of its last two seconds and queues the audio before
    /// the cut as a final, so it is decoded once in full. The rest continues as a new active window whose
    /// prompt is the final's text once that is known. No audio is discarded.
    /// </summary>
    private void SplitLocked(Segment segment)
    {
        CancelPartialLocked();
        DisarmTimerLocked();
        int cut = energy.FindPause(segment.SampleCount);
        if (cut <= 0)
        {
            cut = segment.SampleCount;
        }

        int remaining = segment.SampleCount - cut;
        float[] buffer = segment.Buffer!;
        var next = new Segment(segment.Source, ArrayPool<float>.Shared.Rent(Math.Max(initialSegmentSamples, remaining)),
            segment.NoiseFloor, options)
        {
            Start = new(nextContinuationId++, segment.Start.StartSample + cut, segment.Start.StartTime + SampleDuration(cut)),
            SampleCount = remaining,
            Predecessor = segment,
        };
        buffer.AsSpan(cut, remaining).CopyTo(next.Buffer);
        energy.Reset();
        energy.Append(next.Buffer.AsSpan(0, remaining));

        segment.SampleCount = cut;
        segment.Rms = Rms(buffer.AsSpan(0, cut));
        segment.End = new(segment.Start.SegmentId, segment.Start.StartSample, segment.Start.StartSample + cut,
            segment.Start.StartTime, segment.Start.StartTime + SampleDuration(cut), MaxLengthReached: true);
        active = next;
        EnqueueFinalLocked(segment);
    }

    /// <summary>Gives a decoded split final's text (or its own prompt when it had none) to the window after it.</summary>
    private void HandOverPromptLocked(Segment final, string? text)
    {
        if (SuccessorLocked(final) is { } successor)
        {
            successor.Predecessor = null;
            SetPromptLocked(successor, string.IsNullOrEmpty(text) ? final.PreviousFinal : text);
        }
    }

    /// <summary>A final that is dropped or fails gives no prompt; unlink it so no chain of finals stays reachable.</summary>
    private void DetachSuccessorLocked(Segment final)
    {
        if (SuccessorLocked(final) is { } successor)
        {
            successor.Predecessor = null;
        }
    }

    // A split final's successor is the next queued final or, when none is queued, the active window.
    private Segment? SuccessorLocked(Segment final) =>
        pendingFinals.TryPeek(out var queued) && ReferenceEquals(queued.Predecessor, final) ? queued
        : active is { } current && ReferenceEquals(current.Predecessor, final) ? current
        : null;

    private void ContinueLocked(Segment segment, int cut, string? prompt)
    {
        float[] buffer = segment.Buffer!;
        int remaining = segment.SampleCount - cut;
        buffer.AsSpan(cut, remaining).CopyTo(buffer);
        energy.Reset();
        energy.Append(buffer.AsSpan(0, remaining));
        segment.Start = new(nextContinuationId++, segment.Start.StartSample + cut,
            segment.Start.StartTime + SampleDuration(cut));
        segment.SampleCount = remaining;
        segment.DecodedSamples = 0;
        SetPromptLocked(segment, prompt);
    }

    private void SetPromptLocked(Segment segment, string? prompt)
    {
        if (prompt is { Length: > MaxHypothesisCharacters })
        {
            int start = prompt.Length - MaxHypothesisCharacters;
            prompt = prompt[(char.IsLowSurrogate(prompt[start]) ? start + 1 : start)..];
        }

        segment.PreviousFinal = prompt;
        segment.Options = prompt is null || prompt == options.Prompt ? options : options with { Prompt = prompt };
    }

    private static float Rms(ReadOnlySpan<float> samples)
    {
        double power = 0;
        foreach (float sample in samples)
        {
            if (float.IsFinite(sample))
            {
                power += (double)sample * sample;
            }
        }

        return samples.IsEmpty ? 0 : (float)Math.Sqrt(power / samples.Length);
    }

    private static TimeSpan SampleDuration(int samples) =>
        TimeSpan.FromTicks(samples * TimeSpan.TicksPerSecond / AudioFormat.CaptionSampleRate);
}
