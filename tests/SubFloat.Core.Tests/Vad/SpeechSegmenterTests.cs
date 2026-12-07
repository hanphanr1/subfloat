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
    public void Skipped_input_ends_the_open_segment_and_advances_the_clock()
    {
        var segmenter = new SpeechSegmenter();
        var started = new List<SpeechStartedEvent>();
        var chunks = new List<SpeechChunkEvent>();
        var ended = new List<SpeechEndedEvent>();
        segmenter.SpeechStarted += started.Add;
        segmenter.SpeechChunk += chunks.Add;
        segmenter.SpeechEnded += ended.Add;
        float[] tone = ToneFrame();

        for (int i = 0; i < 20; i++)
        {
            segmenter.ProcessFrame(tone);
        }

        segmenter.SkipSamples(10 * FrameSize);
        SpeechEndedEvent end = Assert.Single(ended);
        Assert.Equal(20 * FrameSize, end.EndSample);

        for (int i = 0; i < 20; i++)
        {
            segmenter.ProcessFrame(tone);
        }

        Assert.Equal(2, started.Count);
        Assert.Equal(30 * FrameSize, started[1].StartSample);
        Assert.Equal(TimeSpan.FromMilliseconds(600), started[1].StartTime);
        Assert.Equal(50 * FrameSize, chunks[^1].StartSample + chunks[^1].Samples.Length);
    }

    [Fact]
    public void Skipping_while_idle_only_advances_the_clock()
    {
        var segmenter = new SpeechSegmenter();
        var started = new List<SpeechStartedEvent>();
        segmenter.SpeechStarted += started.Add;
        segmenter.SkipSamples(0);
        segmenter.SkipSamples(5 * FrameSize);

        float[] tone = ToneFrame();
        for (int i = 0; i < 10; i++)
        {
            segmenter.ProcessFrame(tone);
        }

        Assert.Equal(5 * FrameSize, Assert.Single(started).StartSample);
        Assert.Throws<ArgumentOutOfRangeException>(() => segmenter.SkipSamples(-1));
    }

    [Fact]
    public void Skipping_with_keep_speech_keeps_the_open_segment_and_advances_the_clock()
    {
        var segmenter = new SpeechSegmenter();
        var ended = new List<SpeechEndedEvent>();
        segmenter.SpeechEnded += ended.Add;
        float[] tone = ToneFrame();
        for (int i = 0; i < 20; i++)
        {
            segmenter.ProcessFrame(tone);
        }

        segmenter.SkipSamples(10 * FrameSize, keepSpeech: true);
        for (int i = 0; i < 5; i++)
        {
            segmenter.ProcessFrame(tone);
        }

        Assert.Empty(ended);
        segmenter.Flush();
        Assert.Equal(35 * FrameSize, Assert.Single(ended).EndSample);
    }

    /// <summary>
    /// Acceptance 10: speech mixed about 4 dB over a continuous music bed keeps the speaking state for a minute. The
    /// floor follows the quiet blocks between syllables (the bed), never the speech peaks over it.
    /// </summary>
    [Fact]
    public void Speech_over_a_music_bed_keeps_the_speaking_state()
    {
        var segmenter = new SpeechSegmenter();
        var started = new List<SpeechStartedEvent>();
        var ended = new List<SpeechEndedEvent>();
        segmenter.SpeechStarted += started.Add;
        segmenter.SpeechEnded += ended.Add;
        var random = new Random(4_004);
        var frame = new float[FrameSize];
        const float bed = 0.05f;
        // +4 dB of speech power over the bed: 10^(4/10) = 2.5 times the bed power.
        float speech = bed * MathF.Sqrt(2.5f);

        for (int index = 0; index < 60 * 50; index++)
        {
            // Syllables at about 4 Hz: 180 ms of voice, 80 ms of bed only.
            bool voiced = index % 13 < 9;
            for (int s = 0; s < FrameSize; s++)
            {
                float music = (float)((random.NextDouble() * 2) - 1) * bed * MathF.Sqrt(3f);
                float voice = voiced ? speech * MathF.Sin(2 * MathF.PI * 180 * (index * FrameSize + s) / SampleRate) * MathF.Sqrt(2f) : 0f;
                frame[s] = music + voice;
            }

            segmenter.ProcessFrame(frame);
        }

        Assert.Single(started);
        Assert.Empty(ended);
    }

    private static float[] ToneFrame()
    {
        var frame = new float[FrameSize];
        for (int i = 0; i < frame.Length; i++)
        {
            frame[i] = 0.3f * MathF.Sin(2 * MathF.PI * 440 * i / SampleRate);
        }

        return frame;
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
        Assert.Throws<ArgumentOutOfRangeException>(() => new VadOptions { EndSilenceMs = 299 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new VadOptions { EndSilenceMs = 801 }.Validate());
        new VadOptions { EndSilenceMs = 300 }.Validate();
        new VadOptions { EndSilenceMs = 800 }.Validate();
        Assert.Throws<ArgumentOutOfRangeException>(() => new VadOptions { PreRollMs = int.MaxValue }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new VadOptions { SpeechStartMs = int.MaxValue }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new VadOptions { InSpeechNoiseFloorAttackDbPerSec = 0.05f }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new VadOptions { InSpeechNoiseFloorAttackDbPerSec = float.NaN }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new VadOptions { NoiseFloorWindowMs = VadOptions.MinNoiseFloorWindowMs - 1 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new VadOptions { NoiseFloorWindowMs = VadOptions.MaxNoiseFloorWindowMs + 1 }.Validate());
        new VadOptions { NoiseFloorWindowMs = VadOptions.MinNoiseFloorWindowMs }.Validate();
        new VadOptions { NoiseFloorWindowMs = VadOptions.MaxNoiseFloorWindowMs }.Validate();
    }

    [Theory]
    [InlineData(1.0001f)]
    [InlineData(2f)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(0f)]
    [InlineData(-0.001f)]
    public void OptionsValidation_RejectsLevelsOutsideNormalizedRange(float level)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new VadOptions { InitialNoiseFloorRms = level }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new VadOptions { MinNoiseFloorRms = level }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new VadOptions { MinStartThresholdRms = level }.Validate());
    }

    [Fact]
    public void OptionsValidation_AcceptsLevelsAtFullScale()
    {
        new VadOptions { InitialNoiseFloorRms = 1f }.Validate();
        new VadOptions { MinNoiseFloorRms = 1f }.Validate();
        new VadOptions { MinStartThresholdRms = 1f }.Validate();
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

    [Theory]
    [InlineData(0.012f)]
    [InlineData(0.020f)]
    [InlineData(0.050f)]
    public void NoiseStep_AdaptsInSpeechAndEndsSegment(float noiseRms)
    {
        var segmenter = new SpeechSegmenter();
        var started = new List<SpeechStartedEvent>();
        var ended = new List<SpeechEndedEvent>();
        segmenter.SpeechStarted += e => started.Add(e);
        segmenter.SpeechEnded += e => ended.Add(e);

        FeedConstantRms(segmenter, rms: 0.002f, frames: 50);
        FeedConstantRms(segmenter, rms: noiseRms, frames: 3000);

        Assert.Single(started);
        Assert.Single(ended);
    }

    [Fact]
    public void SpeechFollowedByFluctuatingNoise_AdaptsAndEndsSegment()
    {
        var segmenter = new SpeechSegmenter();
        var started = new List<SpeechStartedEvent>();
        var ended = new List<SpeechEndedEvent>();
        segmenter.SpeechStarted += e => started.Add(e);
        segmenter.SpeechEnded += e => ended.Add(e);

        FeedSilence(segmenter, frames: 25);
        FeedTone(segmenter, frames: 100);
        for (int i = 0; i < 3000; i++)
        {
            float rms = (i % 2 == 0) ? 0.004f : 0.008f;
            FeedConstantRms(segmenter, rms, frames: 1);
        }

        Assert.Single(started);
        Assert.Single(ended);
    }

    [Fact]
    public void BorderlineChatter_DoesNotTriggerOrChatter()
    {
        var segmenter = new SpeechSegmenter();
        var started = new List<SpeechStartedEvent>();
        var ended = new List<SpeechEndedEvent>();
        segmenter.SpeechStarted += e => started.Add(e);
        segmenter.SpeechEnded += e => ended.Add(e);

        for (int i = 0; i < 100; i++)
        {
            FeedConstantRms(segmenter, (i % 2 == 0) ? 0.0099f : 0.0101f, frames: 1);
        }
        for (int i = 0; i < 100; i++)
        {
            FeedConstantRms(segmenter, (i % 2 == 0) ? 0.0059f : 0.0061f, frames: 1);
        }
        Assert.Empty(started);

        segmenter.Reset();
        FeedTone(segmenter, frames: 50);
        FeedConstantRms(segmenter, 0.007f, frames: 200);
        Assert.Single(started);
        Assert.Empty(ended);
    }

    [Theory]
    [InlineData(44_100, 882)]
    [InlineData(48_000, 960)]
    public void AlternateSampleRates_PreservePreRollAndBoundaries(int sampleRate, int frameSize)
    {
        var options = new VadOptions { SampleRate = sampleRate, FrameSize = frameSize };
        var segmenter = new SpeechSegmenter(options);
        var chunks = new List<SpeechChunkEvent>();
        SpeechEndedEvent? ended = null;
        segmenter.SpeechChunk += e => chunks.Add(e);
        segmenter.SpeechEnded += e => ended = e;

        var silence = new float[frameSize];
        var tone = new float[frameSize];
        Array.Fill(tone, 0.2f);

        for (int i = 0; i < 20; i++) segmenter.ProcessFrame(silence);
        for (int i = 0; i < 50; i++) segmenter.ProcessFrame(tone);
        for (int i = 0; i < 40; i++) segmenter.ProcessFrame(silence);

        Assert.NotNull(ended);
        int expectedPreRollSamples = sampleRate * 200 / 1000;
        int expectedOnsetSamples = options.SpeechStartFrames * frameSize;
        Assert.Equal(expectedPreRollSamples + expectedOnsetSamples, chunks[0].Samples.Length);
        Assert.InRange(ended.Value.StartTime.TotalMilliseconds, 160, 240);
    }

    [Fact]
    public void Flush_DuringPendingStart_DiscardsOnsetAndClearsPreRoll()
    {
        var segmenter = new SpeechSegmenter();
        var started = new List<SpeechStartedEvent>();
        var chunks = new List<SpeechChunkEvent>();
        var ended = new List<SpeechEndedEvent>();
        segmenter.SpeechStarted += e => started.Add(e);
        segmenter.SpeechChunk += e => chunks.Add(e);
        segmenter.SpeechEnded += e => ended.Add(e);

        FeedSilence(segmenter, frames: 15);
        FeedTone(segmenter, frames: 2);
        segmenter.Flush();

        Assert.Empty(started);
        Assert.Empty(chunks);
        Assert.Empty(ended);

        FeedTone(segmenter, frames: 10);
        Assert.Single(started);
        Assert.Equal(17L * FrameSize, started[0].StartSample);
        Assert.Equal(3 * FrameSize, chunks[0].Samples.Length);
    }

    [Fact]
    public void ProcessFrame_WrongFrameSize_ThrowsArgumentException()
    {
        var segmenter = new SpeechSegmenter();
        Assert.Throws<ArgumentException>(() => segmenter.ProcessFrame(new float[FrameSize - 1]));
    }

    [Fact]
    public void PreRoll_PreservesExactSampleContentAndPosition()
    {
        var segmenter = new SpeechSegmenter();
        float[]? firstChunkCopy = null;
        segmenter.SpeechChunk += e =>
        {
            firstChunkCopy ??= e.Samples.ToArray();
        };

        for (int f = 0; f < 15; f++)
        {
            var frame = new float[FrameSize];
            frame[0] = (f + 1) * 1e-4f;
            segmenter.ProcessFrame(frame);
        }

        FeedTone(segmenter, frames: 5);

        Assert.NotNull(firstChunkCopy);
        Assert.Equal(13 * FrameSize, firstChunkCopy.Length);
        for (int p = 0; p < 10; p++)
        {
            float expectedMarker = (5 + p + 1) * 1e-4f;
            Assert.Equal(expectedMarker, firstChunkCopy[p * FrameSize]);
        }
    }

    [Fact]
    public void NonFiniteSamples_SanitizedInChunksAndNotDilutedInRms()
    {
        var frame = new float[FrameSize];
        for (int i = 0; i < FrameSize / 2; i++)
        {
            frame[i] = 0.035f;
        }
        for (int i = FrameSize / 2; i < FrameSize; i++)
        {
            frame[i] = float.NaN;
        }
        Assert.Equal(0.035f, EnergyVad.ComputeRms(frame), precision: 4);

        var segmenter = new SpeechSegmenter();
        var chunks = new List<float[]>();
        segmenter.SpeechChunk += e => chunks.Add(e.Samples.ToArray());

        FeedTone(segmenter, frames: 5);
        var badTone = new float[FrameSize];
        Array.Fill(badTone, 0.2f);
        badTone[0] = float.NaN;
        badTone[1] = float.PositiveInfinity;
        badTone[2] = float.NegativeInfinity;
        segmenter.ProcessFrame(badTone);
        segmenter.Flush();

        Assert.NotEmpty(chunks);
        foreach (var chunk in chunks)
        {
            Assert.All(chunk, s => Assert.True(float.IsFinite(s)));
        }
        // Feed half-NaN frame with 0.012f clean half: diluted RMS would be ~0.0085 (< 0.01),
        // non-diluted RMS is 0.012 (>= 0.01), so 3 frames must trigger speech cleanly with finite chunks.
        var halfNanSpeech = new float[FrameSize];
        for (int i = 0; i < FrameSize / 2; i++)
        {
            halfNanSpeech[i] = 0.012f;
        }
        for (int i = FrameSize / 2; i < FrameSize; i++)
        {
            halfNanSpeech[i] = float.NaN;
        }

        var halfNanSegmenter = new SpeechSegmenter();
        var halfNanChunks = new List<float[]>();
        halfNanSegmenter.SpeechChunk += e => halfNanChunks.Add(e.Samples.ToArray());
        for (int i = 0; i < 4; i++)
        {
            halfNanSegmenter.ProcessFrame(halfNanSpeech);
        }
        halfNanSegmenter.Flush();
        Assert.NotEmpty(halfNanChunks);
        foreach (var chunk in halfNanChunks)
        {
            Assert.All(chunk, s => Assert.True(float.IsFinite(s)));
        }
    }

    [Fact]
    public void RisingNoiseFloor_WithDefaultOptions_AdaptsAboveInitialStartThresholdWithoutFalseStart()
    {
        var segmenter = new SpeechSegmenter();
        var started = new List<SpeechStartedEvent>();
        segmenter.SpeechStarted += e => started.Add(e);

        // Ramp RMS gradually from 0.002 to 0.030 (3x MinStartThresholdRms) over 20 seconds using default options.
        for (int f = 0; f < 1000; f++)
        {
            float rms = 0.002f + (0.028f * f / 1000f);
            FeedConstantRms(segmenter, rms, frames: 1);
        }

        Assert.Empty(started);
    }

    [Fact]
    public void ContinuousTone_ReachesMaxLengthAtExact30Seconds()
    {
        var segmenter = new SpeechSegmenter();
        var maxEvents = new List<MaxLengthReachedEvent>();
        var ended = new List<SpeechEndedEvent>();
        segmenter.MaxLengthReached += e => maxEvents.Add(e);
        segmenter.SpeechEnded += e => ended.Add(e);

        FeedTone(segmenter, frames: 1600);

        Assert.Single(maxEvents);
        Assert.InRange(maxEvents[0].CurrentTime.TotalMilliseconds, 30_000.0, 30_020.0);
        Assert.Empty(ended);
    }

    [Fact]
    public void MaxLength_IsMeasuredFromOnsetNotFromPreRoll()
    {
        var options = new VadOptions();
        var segmenter = new SpeechSegmenter(options);
        var started = new List<SpeechStartedEvent>();
        var maxEvents = new List<MaxLengthReachedEvent>();
        segmenter.SpeechStarted += e => started.Add(e);
        segmenter.MaxLengthReached += e => maxEvents.Add(e);

        // 500 ms silence fills the full 200 ms pre-roll; speech onset is at sample 25 * FrameSize (500 ms).
        FeedSilence(segmenter, frames: 25);
        FeedTone(segmenter, frames: 1530);

        long onsetSample = 25L * FrameSize;
        Assert.Single(started);
        Assert.Equal(onsetSample - options.PreRollSamples, started[0].StartSample);
        Assert.Single(maxEvents);
        Assert.Equal(onsetSample - options.PreRollSamples, maxEvents[0].StartSample);
        Assert.Equal(onsetSample + options.MaxSegmentSamples, maxEvents[0].CurrentSample);
        Assert.Equal(30_500.0, maxEvents[0].CurrentTime.TotalMilliseconds);
    }

    [Theory]
    [InlineData(SignalKind.Tone, 0.015f, 0.002f)]
    [InlineData(SignalKind.Tone, 0.020f, 0.002f)]
    [InlineData(SignalKind.Tone, 0.025f, 0.002f)]
    [InlineData(SignalKind.Tone, 0.030f, 0.002f)]
    [InlineData(SignalKind.Noise, 0.015f, 0.002f)]
    [InlineData(SignalKind.Noise, 0.020f, 0.002f)]
    [InlineData(SignalKind.Noise, 0.030f, 0.002f)]
    [InlineData(SignalKind.Voiced, 0.015f, 0.002f)]
    [InlineData(SignalKind.Voiced, 0.020f, 0.002f)]
    [InlineData(SignalKind.Voiced, 0.030f, 0.002f)]
    [InlineData(SignalKind.Tone, 0.030f, 0.006f)]
    [InlineData(SignalKind.Noise, 0.030f, 0.006f)]
    [InlineData(SignalKind.Voiced, 0.030f, 0.006f)]
    public void LongContinuousModulatedSpeech_IsNotCutBeforeItEnds(SignalKind kind, float peak, float bedRms)
    {
        var segmenter = new SpeechSegmenter();
        var started = new List<SpeechStartedEvent>();
        var ended = new List<SpeechEndedEvent>();
        var maxEvents = new List<MaxLengthReachedEvent>();
        segmenter.SpeechStarted += e => started.Add(e);
        segmenter.SpeechEnded += e => ended.Add(e);
        segmenter.MaxLengthReached += e => maxEvents.Add(e);

        // 1 s noise bed, 40 s of 4 Hz syllable-modulated speech over the same bed, 2 s bed tail.
        var signal = new SyntheticSignal(kind, peak, bedRms, seed: 1234);
        signal.Feed(segmenter, frames: 50, speech: false);
        signal.Feed(segmenter, frames: 2000, speech: true);
        Assert.Single(started);
        Assert.Empty(ended);
        signal.Feed(segmenter, frames: 100, speech: false);

        const double speechEndMs = 41_000;
        Assert.Single(started);
        Assert.InRange(started[0].StartTime.TotalMilliseconds, 800, 1_300);
        Assert.Single(maxEvents);
        Assert.Single(ended);
        Assert.True(ended[0].MaxLengthReached);
        Assert.InRange(ended[0].EndTime.TotalMilliseconds, speechEndMs, speechEndMs + 500 + 250);
    }

    [Fact]
    public void Constructor_WithLargestSegmentOptions_DoesNotPreallocateSegmentBuffer()
    {
        var options = new VadOptions { SampleRate = 192_000, MaxSegmentMs = 300_000 };

        long before = GC.GetAllocatedBytesForCurrentThread();
        var segmenter = new SpeechSegmenter(options);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        GC.KeepAlive(segmenter);
        Assert.InRange(allocated, 0L, 2L * 1024 * 1024);
    }

    [Fact]
    public void ChunkSlices_StayValidWhileSegmentBufferGrows()
    {
        var segmenter = new SpeechSegmenter();
        var chunks = new List<SpeechChunkEvent>();
        segmenter.SpeechChunk += e => chunks.Add(e);

        // 12 s of loud speech-level audio (> 65_536 initial samples) forces several buffer growths.
        var frame = new float[FrameSize];
        const int frames = 600;
        for (int f = 0; f < frames; f++)
        {
            Array.Fill(frame, FrameMarker(f));
            segmenter.ProcessFrame(frame);
        }

        Assert.Equal(frames - 2, chunks.Count);
        Assert.Equal(3 * FrameSize, chunks[0].Samples.Length);
        for (int c = 1; c < chunks.Count; c++)
        {
            float expected = FrameMarker(c + 2);
            Assert.All(chunks[c].Samples.ToArray(), s => Assert.Equal(expected, s));
        }

        static float FrameMarker(int f) => 0.1f + (f % 97) * 0.001f;
    }

    [Fact]
    public void SteadyStateInSpeech_AllocatesZeroBytesPerFrame()
    {
        var segmenter = new SpeechSegmenter();
        int chunkCount = 0;
        segmenter.SpeechChunk += _ => chunkCount++;
        var tone = new float[FrameSize];
        Array.Fill(tone, 0.2f);

        for (int i = 0; i < 10; i++)
        {
            segmenter.ProcessFrame(tone);
        }

        int chunksBefore = chunkCount;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            segmenter.ProcessFrame(tone);
        }
        long after = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(100, chunkCount - chunksBefore);
        Assert.Equal(0, after - before);
    }

    public enum SignalKind
    {
        Tone,
        Noise,
        Voiced,
    }

    private static void FeedConstantRms(SpeechSegmenter segmenter, float rms, int frames)
    {
        var frame = new float[FrameSize];
        Array.Fill(frame, rms);
        for (int i = 0; i < frames; i++)
        {
            segmenter.ProcessFrame(frame);
        }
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

    /// <summary>
    /// Deterministic speech-like signal: a uniform-noise bed plus a carrier under a 4 Hz syllable envelope
    /// (250 ms cycle: 70 ms gap, 30 ms raised-cosine rise, 120 ms nucleus, 30 ms fall). Carriers are scaled so
    /// their RMS equals that of a sine with amplitude <c>peak</c>.
    /// </summary>
    private sealed class SyntheticSignal(SignalKind kind, float peak, float bedRms, int seed)
    {
        private const double CycleMs = 250;
        private const double GapMs = 70;
        private const double RampMs = 30;
        private const double NucleusMs = 120;
        private static readonly float[] VoicedWeights = NormalizedHarmonicWeights(6);

        private readonly Random rng = new(seed);
        private readonly float[] frame = new float[FrameSize];
        private long sampleIndex;

        public void Feed(SpeechSegmenter segmenter, int frames, bool speech)
        {
            float bedAmplitude = bedRms * MathF.Sqrt(3f);
            float noiseAmplitude = peak * MathF.Sqrt(3f / 2f);
            for (int f = 0; f < frames; f++)
            {
                for (int s = 0; s < FrameSize; s++, sampleIndex++)
                {
                    float sample = NextUniform() * bedAmplitude;
                    if (speech)
                    {
                        double t = (double)sampleIndex / SampleRate;
                        float carrier = kind switch
                        {
                            SignalKind.Tone => peak * MathF.Sin((float)(2 * Math.PI * 220 * t)),
                            SignalKind.Noise => NextUniform() * noiseAmplitude,
                            _ => Voiced(t),
                        };
                        sample += Envelope(t) * carrier;
                    }

                    frame[s] = sample;
                }

                segmenter.ProcessFrame(frame);
            }
        }

        private float Voiced(double t)
        {
            float sum = 0f;
            for (int k = 0; k < VoicedWeights.Length; k++)
            {
                sum += VoicedWeights[k] * MathF.Sin((float)(2 * Math.PI * 120 * (k + 1) * t));
            }

            return peak * sum;
        }

        private float NextUniform() => (float)((rng.NextDouble() * 2.0) - 1.0);

        private static float Envelope(double t)
        {
            double ms = (t * 1000.0) % CycleMs;
            if (ms < GapMs)
            {
                return 0f;
            }

            ms -= GapMs;
            if (ms < RampMs)
            {
                return (float)(0.5 - (0.5 * Math.Cos(Math.PI * ms / RampMs)));
            }

            ms -= RampMs;
            if (ms < NucleusMs)
            {
                return 1f;
            }

            ms -= NucleusMs;
            return (float)(0.5 + (0.5 * Math.Cos(Math.PI * ms / RampMs)));
        }

        private static float[] NormalizedHarmonicWeights(int count)
        {
            var weights = new float[count];
            double sumSquares = 0;
            for (int k = 0; k < count; k++)
            {
                weights[k] = 1f / (k + 1);
                sumSquares += weights[k] * weights[k];
            }

            float scale = (float)(1.0 / Math.Sqrt(sumSquares));
            for (int k = 0; k < count; k++)
            {
                weights[k] *= scale;
            }

            return weights;
        }
    }
}
