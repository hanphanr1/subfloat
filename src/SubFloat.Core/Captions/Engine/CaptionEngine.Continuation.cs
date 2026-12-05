using System.Buffers;
using System.Text;
using SubFloat.Core.Audio;
using SubFloat.Core.Text;
using SubFloat.Core.Transcription;
using SubFloat.Core.Vad;

namespace SubFloat.Core.Captions.Engine;

public sealed partial class CaptionEngine
{
    private const int SoftCommitSamples = 12 * AudioFormat.CaptionSampleRate;
    private const int BacklogSamples = 6 * AudioFormat.CaptionSampleRate;
    private const int MaxHypothesisCharacters = 4_096;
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

    private void ObserveDecodeLocked(long startedAt, TimeSpan elapsed, int sampleCount)
    {
        var audioDuration = SampleDuration(sampleCount);
        if (elapsed <= audioDuration)
        {
            firstSlowDecode = null;
            if (slow)
            {
                slow = false;
                ChangeStateLocked(new(CaptionEngineState.Listening));
            }

            return;
        }

        ObserveSlowDecodeLocked(startedAt, elapsed);
    }

    private void ObserveSlowDecodeLocked(long startedAt, TimeSpan elapsed)
    {
        firstSlowDecode ??= startedAt;
        if (!slow && (elapsed >= SlowThreshold ||
            timeProvider.GetElapsedTime(firstSlowDecode.Value, startedAt) >= SlowThreshold - elapsed))
        {
            slow = true;
            ChangeStateLocked(new(CaptionEngineState.Slow));
        }
    }

    private FinalizedEvent? SoftCommitLocked(
        Segment segment, Decode decode, PartialUpdatedEvent? partial, (int Samples, int TextLength) wordCut)
    {
        string? text = partial?.Committed;
        string? language = partial?.Language;
        int cut = decode.SampleCount;
        if (partial is null && segment.LastPartial is { } last)
        {
            text = PartialText(last);
            language = last.Language;
            cut = segment.LastPartialSamples;
        }
        else if (wordCut.Samples > 0)
        {
            cut = wordCut.Samples;
            text = text![..wordCut.TextLength];
        }
        else if (!string.IsNullOrEmpty(text))
        {
            cut = decode.FallbackCut;
        }
        else
        {
            // With no agreement by the time limit, settle the decoded snapshot as a whole.
            text = partial?.Tail;
        }

        var end = segment.Start.StartTime + SampleDuration(cut);
        FinalizedEvent? final = string.IsNullOrEmpty(text)
            ? null
            : new(segment.Start.SegmentId, text, segment.Start.StartTime, end, language);
        ContinueLocked(segment, cut, text, pinsBuffer: false);
        segment.Stabilizer.Reset();
        return final;
    }

    private void JumpToLiveLocked(Segment segment)
    {
        bool decodingSegment = ReferenceEquals(inFlight?.Segment, segment);
        if (decodingSegment)
        {
            inFlight!.Discard = DecodeDiscard.Backlog;
            inFlight.Cancel();
        }

        if (segment.LastPartial is { } last)
        {
            string text = PartialText(last);
            var end = segment.Start.StartTime + SampleDuration(segment.LastPartialSamples);
            EnqueueFinalLocked(new Segment(segment.Start, null, segment.NoiseFloor, options)
            {
                End = new(segment.Start.SegmentId, segment.Start.StartSample,
                    segment.Start.StartSample + segment.LastPartialSamples, segment.Start.StartTime, end, false),
                ReadyFinal = new(segment.Start.SegmentId, text, segment.Start.StartTime, end, last.Language),
            });
        }

        DisarmTimerLocked();
        // Keep the newest first-partial window and leave any pinned snapshot untouched.
        int cut = segment.SampleCount - FirstPartialSamples;
        ContinueLocked(segment, cut, prompt: null, pinsBuffer: ReferenceEquals(inFlight?.Buffer, segment.Buffer));
        if (decodingSegment)
        {
            // The old decoder may still be updating its private stabilizer.
            segment.Stabilizer = new HypothesisStabilizer();
        }
        else
        {
            segment.Stabilizer.Reset();
        }
    }

    private void ContinueLocked(Segment segment, int cut, string? prompt, bool pinsBuffer)
    {
        float[] buffer = segment.Buffer!;
        int remaining = segment.SampleCount - cut;
        if (pinsBuffer)
        {
            segment.Buffer = ArrayPool<float>.Shared.Rent(Math.Max(initialSegmentSamples, remaining));
        }

        buffer.AsSpan(cut, remaining).CopyTo(segment.Buffer);
        energy.Reset();
        energy.Append(segment.Buffer.AsSpan(0, remaining));
        segment.Start = new(nextContinuationId++, segment.Start.StartSample + cut,
            segment.Start.StartTime + SampleDuration(cut));
        segment.SampleCount = remaining;
        segment.DecodedSamples = 0;
        segment.LastPartial = null;
        segment.LastPartialSamples = 0;
        if (prompt is { Length: > MaxHypothesisCharacters })
        {
            int start = prompt.Length - MaxHypothesisCharacters;
            prompt = prompt[(char.IsLowSurrogate(prompt[start]) ? start + 1 : start)..];
        }

        segment.PreviousFinal = prompt;
        segment.Options = prompt is null || prompt == options.Prompt ? options : options with { Prompt = prompt };
    }

    private static string PartialText(PartialUpdatedEvent partial)
    {
        if (partial.Committed.Length == 0)
        {
            return partial.Tail;
        }

        if (partial.Tail.Length == 0)
        {
            return partial.Committed;
        }

        return partial.Committed + (TextUnits.IsCharacterLanguage(partial.Language) ? "" : " ") + partial.Tail;
    }

    private static TimeSpan SampleDuration(int samples) =>
        TimeSpan.FromTicks(samples * TimeSpan.TicksPerSecond / AudioFormat.CaptionSampleRate);
}
