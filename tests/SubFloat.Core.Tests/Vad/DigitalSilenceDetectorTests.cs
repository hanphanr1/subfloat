using SubFloat.Core.Audio;
using SubFloat.Core.Vad;
using Xunit;

namespace SubFloat.Core.Tests.Vad;

public sealed class DigitalSilenceDetectorTests
{
    private const int Frame = AudioFormat.CaptionFrameSize;

    [Fact]
    public void Starts_silent_and_resumes_on_the_first_audible_frame()
    {
        var detector = new DigitalSilenceDetector();
        Assert.True(detector.IsSilent);

        Assert.Equal(DigitalSilenceTransition.None, detector.Process(Level(0f)));
        Assert.Equal(DigitalSilenceTransition.Resumed, detector.Process(Level(0.01f)));
        Assert.False(detector.IsSilent);
    }

    [Fact]
    public void Enters_silence_only_after_the_full_hold_below_the_threshold()
    {
        var detector = new DigitalSilenceDetector();
        detector.Process(Level(0.05f));

        int frames = DigitalSilenceDetector.DefaultHoldSamples / Frame;
        for (int i = 1; i < frames; i++)
        {
            Assert.Equal(DigitalSilenceTransition.None, detector.Process(Level(1e-4f)));
        }

        Assert.Equal(DigitalSilenceTransition.Entered, detector.Process(Level(1e-4f)));
        Assert.True(detector.IsSilent);
        Assert.Equal(DigitalSilenceTransition.None, detector.Process(Level(0f)));
    }

    [Fact]
    public void A_quiet_music_bed_or_a_single_loud_frame_never_counts_as_silence()
    {
        var detector = new DigitalSilenceDetector();
        detector.Process(Level(0.05f));

        // -60 dBFS is quiet but far above digital silence: an hour of it never stops the model.
        for (int i = 0; i < 180_000; i++)
        {
            Assert.Equal(DigitalSilenceTransition.None, detector.Process(Level(1e-3f)));
        }

        // A near-silent stretch interrupted by one audible frame restarts the hold.
        int frames = DigitalSilenceDetector.DefaultHoldSamples / Frame;
        for (int i = 0; i < frames - 1; i++)
        {
            detector.Process(Level(0f));
        }

        detector.Process(Level(0.02f));
        for (int i = 0; i < frames - 1; i++)
        {
            Assert.Equal(DigitalSilenceTransition.None, detector.Process(Level(0f)));
        }

        Assert.False(detector.IsSilent);
    }

    [Fact]
    public void Keeps_the_last_320_ms_while_silent_oldest_first()
    {
        var detector = new DigitalSilenceDetector();
        float[] frame = new float[Frame];
        for (int i = 0; i < 30; i++)
        {
            frame.AsSpan().Fill(i * 1e-6f);
            detector.Process(frame);
        }

        Assert.Equal(DigitalSilenceDetector.DefaultPreRollSamples, detector.PreRollCount);
        float[] preRoll = new float[detector.PreRollSamples];
        Assert.Equal(preRoll.Length, detector.DrainPreRoll(preRoll));
        Assert.Equal(14 * 1e-6f, preRoll[0], 9);
        Assert.Equal(29 * 1e-6f, preRoll[^1], 9);
        Assert.Equal(0, detector.PreRollCount);
    }

    [Fact]
    public void Processing_and_draining_allocate_nothing()
    {
        var detector = new DigitalSilenceDetector();
        float[] quiet = Level(0f);
        float[] loud = Level(0.05f);
        float[] preRoll = new float[detector.PreRollSamples];
        detector.Process(loud);
        detector.Process(quiet);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++)
        {
            detector.Process(i % 200 == 0 ? loud : quiet);
            if (i % 500 == 0)
            {
                detector.DrainPreRoll(preRoll);
            }
        }

        detector.Reset();
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.True(detector.IsSilent);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(-1f)]
    [InlineData(1f)]
    [InlineData(float.NaN)]
    public void Rejects_a_threshold_outside_the_open_unit_interval(float threshold) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new DigitalSilenceDetector(threshold));

    private static float[] Level(float amplitude)
    {
        var frame = new float[Frame];
        for (int i = 0; i < frame.Length; i++)
        {
            frame[i] = i % 2 == 0 ? amplitude : -amplitude;
        }

        return frame;
    }
}
