using SubFloat.Core.Audio;
using SubFloat.Core.Vad;
using Xunit;

namespace SubFloat.Core.Tests.Vad;

public sealed class SpeechSegmenterTests
{
    private const int SampleRate = AudioFormat.CaptionSampleRate;
    private const int FrameSize = AudioFormat.CaptionFrameSize;

    [Fact]
    public void Silence_ProducesNoSegments()
    {
        var segmenter = new SpeechSegmenter();
        var started = 0;
        var chunks = 0;
        var ended = 0;
        segmenter.SpeechStarted += _ => started++;
        segmenter.SpeechChunk += _ => chunks++;
        segmenter.SpeechEnded += _ => ended++;

        var silence = new float[FrameSize];
        for (int i = 0; i < 200; i++)
        {
            segmenter.ProcessFrame(silence);
        }

        segmenter.Flush();

        Assert.Equal(0, started);
        Assert.Equal(0, chunks);
        Assert.Equal(0, ended);
    }

    [Fact]
    public void StationaryNoise_ProducesNoSegments()
    {
        var segmenter = new SpeechSegmenter();
        var started = 0;
        segmenter.SpeechStarted += _ => started++;

        var rng = new Random(42);
        var noise = new float[FrameSize];
        for (int i = 0; i < 250; i++)
        {
            for (int s = 0; s < FrameSize; s++)
            {
                noise[s] = (float)((rng.NextDouble() * 2.0 - 1.0) * 0.003);
            }
            segmenter.ProcessFrame(noise);
        }

        segmenter.Flush();
        Assert.Equal(0, started);
    }

    [Fact]
    public void ToneBurstsWithGaps_ExactSegmentCountAndBoundariesWithin40Ms()
    {
        var options = new VadOptions
        {
            PreRollMs = 200,
            SpeechStartMs = 60,
            EndSilenceMs = 400,
        };
        var segmenter = new SpeechSegmenter(options);

        var startedEvents = new List<SpeechStartedEvent>();
        var endedEvents = new List<SpeechEndedEvent>();
        segmenter.SpeechStarted += e => startedEvents.Add(e);
        segmenter.SpeechEnded += e => endedEvents.Add(e);

        // 500 ms silence, 600 ms tone, 800 ms silence, 600 ms tone, 600 ms silence
        FeedSilence(segmenter, frames: 25);   // 0.0s - 0.5s
        FeedTone(segmenter, frames: 30);      // 0.5s - 1.1s
        FeedSilence(segmenter, frames: 40);   // 1.1s - 1.9s
        FeedTone(segmenter, frames: 30);      // 1.9s - 2.5s
        FeedSilence(segmenter, frames: 30);   // 2.5s - 3.1s

        Assert.Equal(2, startedEvents.Count);
        Assert.Equal(2, endedEvents.Count);

        // Segment 1: onset at 0.5s, pre-roll 200ms -> start around 0.3s; end at 1.1s + 0.4s = 1.5s
        Assert.InRange(startedEvents[0].StartTime.TotalMilliseconds, 300 - 40, 300 + 40);
        Assert.InRange(endedEvents[0].EndTime.TotalMilliseconds, 1500 - 40, 1500 + 40);

        // Segment 2: onset at 1.9s, pre-roll 200ms -> start around 1.7s; end at 2.5s + 0.4s = 2.9s
        Assert.InRange(startedEvents[1].StartTime.TotalMilliseconds, 1700 - 40, 1700 + 40);
        Assert.InRange(endedEvents[1].EndTime.TotalMilliseconds, 2900 - 40, 2900 + 40);
    }

    [Fact]
    public void PreRoll_IsIncludedInFirstChunk()
    {
        var options = new VadOptions
        {
            PreRollMs = 200,
            SpeechStartMs = 60,
            EndSilenceMs = 300,
        };
        var segmenter = new SpeechSegmenter(options);

        var chunks = new List<SpeechChunkEvent>();
        segmenter.SpeechChunk += e => chunks.Add(e);

        // 300 ms silence (15 frames), then 200 ms tone (10 frames), then 400 ms silence (20 frames)
        FeedSilence(segmenter, frames: 15);
        FeedTone(segmenter, frames: 10);
        FeedSilence(segmenter, frames: 20);

        Assert.NotEmpty(chunks);
        // First chunk should contain 200 ms pre-roll (3200 samples) + 60 ms onset (960 samples) = 4160 samples
        int expectedFirstChunkSamples = (200 + 60) * SampleRate / 1000;
        Assert.Equal(expectedFirstChunkSamples, chunks[0].Samples.Length);
    }

    [Fact]
    public void RisingNoiseFloor_AdaptsWithoutFalseStart()
    {
        var options = new VadOptions
        {
            InitialNoiseFloorRms = 0.002f,
            NoiseFloorAttackRate = 0.1f,
            StartThresholdMultiplier = 3.0f,
            MinStartThresholdRms = 0.005f,
        };
        var segmenter = new SpeechSegmenter(options);

        var started = 0;
        segmenter.SpeechStarted += _ => started++;

        var frame = new float[FrameSize];
        // Gradually ramp up stationary noise from 0.002 to 0.05 over 4 seconds (200 frames)
        for (int f = 0; f < 200; f++)
        {
            float amp = 0.002f + (0.048f * f / 200f);
            for (int s = 0; s < FrameSize; s++)
            {
                frame[s] = (s % 2 == 0 ? 1f : -1f) * amp;
            }
            segmenter.ProcessFrame(frame);
        }

        Assert.Equal(0, started);
    }

    [Fact]
    public void ContinuousSignalFor30Seconds_RaisesMaxLengthSignal()
    {
        var options = new VadOptions
        {
            MaxSegmentMs = 30_000,
        };
        var segmenter = new SpeechSegmenter(options);

        var maxLengthEvents = new List<MaxLengthReachedEvent>();
        segmenter.MaxLengthReached += e => maxLengthEvents.Add(e);

        // Feed 31 seconds of continuous tone (1550 frames at 20 ms)
        FeedTone(segmenter, frames: 1550);

        Assert.Single(maxLengthEvents);
        Assert.True(maxLengthEvents[0].CurrentTime.TotalMilliseconds >= 30_000);
    }

    [Fact]
    public void Flush_FinalizesInProgressSegment()
    {
        var segmenter = new SpeechSegmenter();
        var ended = new List<SpeechEndedEvent>();
        segmenter.SpeechEnded += e => ended.Add(e);

        FeedSilence(segmenter, frames: 15);
        FeedTone(segmenter, frames: 10);

        Assert.Empty(ended);
        segmenter.Flush();
        Assert.Single(ended);
    }

    [Fact]
    public void NonFiniteSamples_DoNotPoisonNoiseFloorOrTriggerSpeech()
    {
        var vad = new EnergyVad();
        var badFrame = new float[FrameSize];
        badFrame[0] = float.NaN;
        badFrame[1] = float.PositiveInfinity;
        badFrame[2] = float.NegativeInfinity;

        Assert.False(vad.IsSpeechFrame(badFrame, currentlyInSpeech: false));
        Assert.True(float.IsFinite(vad.NoiseFloorRms));
        Assert.True(vad.NoiseFloorRms > 0f);
    }

    [Fact]
    public void ChunkSamples_AreContiguousAndMatchSegmentBounds()
    {
        var options = new VadOptions
        {
            PreRollMs = 200,
            SpeechStartMs = 60,
            EndSilenceMs = 300,
        };
        var segmenter = new SpeechSegmenter(options);
        var chunks = new List<SpeechChunkEvent>();
        SpeechEndedEvent? ended = null;
        segmenter.SpeechChunk += e => chunks.Add(e);
        segmenter.SpeechEnded += e => ended = e;

        FeedSilence(segmenter, frames: 20);
        FeedTone(segmenter, frames: 15);
        FeedSilence(segmenter, frames: 20);

        Assert.NotNull(ended);
        Assert.NotEmpty(chunks);
        long expectedSample = ended.Value.StartSample;
        foreach (var chunk in chunks)
        {
            Assert.Equal(ended.Value.SegmentId, chunk.SegmentId);
            Assert.Equal(expectedSample, chunk.StartSample);
            expectedSample += chunk.Samples.Length;
        }

        Assert.Equal(ended.Value.EndSample, expectedSample);
    }

    [Fact]
    public void OptionsValidation_RejectsInvalidValuesAndSupportsLongMaxSegment()
    {
        var longOptions = new VadOptions { MaxSegmentMs = 180_000 };
        longOptions.Validate();
        Assert.Equal(180L * SampleRate, longOptions.MaxSegmentSamples);

        Assert.Throws<ArgumentOutOfRangeException>(() => new VadOptions { InitialNoiseFloorRms = float.NaN }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new VadOptions { EndThresholdMultiplier = 4f, StartThresholdMultiplier = 3f }.Validate());
    }

    [Fact]
    public void Reset_ClearsStateAndRestartsSampleClock()
    {
        var segmenter = new SpeechSegmenter();
        var started = new List<SpeechStartedEvent>();
        segmenter.SpeechStarted += e => started.Add(e);

        FeedSilence(segmenter, frames: 15);
        FeedTone(segmenter, frames: 10);
        Assert.Single(started);

        segmenter.Reset();
        FeedSilence(segmenter, frames: 15);
        FeedTone(segmenter, frames: 10);
        Assert.Equal(2, started.Count);
        Assert.Equal(1, started[1].SegmentId);
        Assert.Equal(started[0].StartSample, started[1].StartSample);
    }

    private static void FeedSilence(SpeechSegmenter segmenter, int frames)
    {
        var silence = new float[FrameSize];
        for (int i = 0; i < frames; i++)
        {
            segmenter.ProcessFrame(silence);
        }
    }

    private static void FeedTone(SpeechSegmenter segmenter, int frames, float amplitude = 0.2f)
    {
        var tone = new float[FrameSize];
        for (int f = 0; f < frames; f++)
        {
            for (int s = 0; s < FrameSize; s++)
            {
                tone[s] = amplitude * MathF.Sin(2f * MathF.PI * 440f * (f * FrameSize + s) / SampleRate);
            }
            segmenter.ProcessFrame(tone);
        }
    }
}
