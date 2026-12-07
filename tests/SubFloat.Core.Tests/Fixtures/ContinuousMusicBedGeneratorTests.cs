using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Xunit;

namespace SubFloat.Core.Tests.Fixtures;

public sealed class ContinuousMusicBedGeneratorTests
{
    [Fact]
    public void Four_minute_music_bed_stream_satisfies_duration_intro_zero_gaps_snr_and_no_clipping()
    {
        ContinuousMusicBedStream stream = ContinuousMusicBedGenerator.CreateRealSpeechFourMinuteMusicBed();

        Assert.True(
            stream.SpeechDuration >= TimeSpan.FromMinutes(4),
            $"Speech duration {stream.SpeechDuration.TotalSeconds:F2} s is shorter than 240 s.");
        Assert.Equal(TimeSpan.FromSeconds(2), stream.IntroDuration);
        Assert.True(
            stream.MaxSpeechBodySilenceRunMs <= ContinuousMusicBedStream.MaxAllowedSpeechSilenceRunMs,
            $"Speech body contained a {stream.MaxSpeechBodySilenceRunMs} ms low-RMS gap (> 300 ms).");

        // Bed calibration within +/- 0.5 dB of -16 dB relative to speech RMS.
        Assert.InRange(stream.MeasuredBedRelativeDb, -16.5, -15.5);

        // Peak normalized to -1 dBFS (~0.89125) with zero clipping.
        Assert.InRange(stream.MeasuredPeak, 0.88f, 0.90f);
        Assert.True(stream.SpeechSpans.Count >= 12);
        Assert.False(string.IsNullOrWhiteSpace(stream.Transcript));

        // Verify intro (first 2.0 s = 200 packets) has continuous non-zero stereo music bed (L != R) and zero clipping.
        int introPackets = (int)(stream.IntroDuration.TotalMilliseconds / ContinuousMusicBedStream.PacketDurationMs);
        double introEnergyL = 0;
        double introEnergyR = 0;
        double stereoDiffEnergy = 0;
        float observedPeak = 0f;
        int packetCount = 0;

        stream.StreamFloat32Packets(channels: 2, (packetIndex, bytes) =>
        {
            Assert.Equal(ContinuousMusicBedStream.PacketFrames * 2 * sizeof(float), bytes.Length);
            ReadOnlySpan<float> floats = MemoryMarshal.Cast<byte, float>(bytes);
            packetCount++;

            double pktEnergy = 0;
            for (int f = 0; f < ContinuousMusicBedStream.PacketFrames; f++)
            {
                float l = floats[f * 2];
                float r = floats[(f * 2) + 1];
                Assert.True(float.IsFinite(l) && float.IsFinite(r));
                float absL = MathF.Abs(l);
                float absR = MathF.Abs(r);
                if (absL > observedPeak)
                {
                    observedPeak = absL;
                }

                if (absR > observedPeak)
                {
                    observedPeak = absR;
                }

                pktEnergy += (l * l) + (r * r);
                if (packetIndex < introPackets)
                {
                    introEnergyL += l * l;
                    introEnergyR += r * r;
                    double diff = l - r;
                    stereoDiffEnergy += diff * diff;
                }
            }

            if (packetIndex < introPackets)
            {
                double pktRms = Math.Sqrt(pktEnergy / (ContinuousMusicBedStream.PacketFrames * 2));
                Assert.True(pktRms > 0.005, $"Intro packet {packetIndex} music bed RMS {pktRms:F5} dropped too low.");
            }
        });

        Assert.Equal(stream.TotalPackets, packetCount);
        Assert.InRange(observedPeak, 0.88f, 0.90f);
        Assert.True(introEnergyL > 0 && introEnergyR > 0);
        Assert.True(stereoDiffEnergy > 0.01, "Stereo music bed must carry non-zero L-R width.");
    }

    [Fact]
    public void Four_minute_continuous_talk_monologue_stream_satisfies_all_gate_invariants()
    {
        ContinuousMusicBedStream stream = ContinuousMusicBedGenerator.CreateFourMinuteContinuousTalkMusicBed();

        Assert.True(
            stream.SpeechDuration >= TimeSpan.FromMinutes(4),
            $"Monologue speech duration {stream.SpeechDuration.TotalSeconds:F2} s is shorter than 240 s.");
        Assert.Equal(TimeSpan.FromSeconds(2), stream.IntroDuration);
        Assert.True(
            stream.MaxSpeechBodySilenceRunMs <= ContinuousMusicBedStream.MaxAllowedSpeechSilenceRunMs,
            $"Monologue speech body contained a {stream.MaxSpeechBodySilenceRunMs} ms low-RMS gap (> 300 ms).");
        Assert.InRange(stream.MeasuredBedRelativeDb, -16.5, -15.5);
        Assert.InRange(stream.MeasuredPeak, 0.88f, 0.90f);
        Assert.True(stream.SpeechSpans.Count >= 20);
        Assert.False(string.IsNullOrWhiteSpace(stream.Transcript));

        ContinuousMusicBedStream a = ContinuousMusicBedGenerator.CreateFourMinuteContinuousTalkMusicBed(
            minimumSpeechDuration: TimeSpan.FromSeconds(15));
        ContinuousMusicBedStream b = ContinuousMusicBedGenerator.CreateFourMinuteContinuousTalkMusicBed(
            minimumSpeechDuration: TimeSpan.FromSeconds(15));
        Assert.Equal(HashStreamPackets(a, channels: 2), HashStreamPackets(b, channels: 2));
    }

    [Fact]
    public void Generator_output_is_bit_exact_deterministic_and_supports_7_1_surround_packets()
    {
        ContinuousMusicBedStream a = ContinuousMusicBedGenerator.CreateRealSpeechFourMinuteMusicBed(
            minimumSpeechDuration: TimeSpan.FromSeconds(15));
        ContinuousMusicBedStream b = ContinuousMusicBedGenerator.CreateRealSpeechFourMinuteMusicBed(
            minimumSpeechDuration: TimeSpan.FromSeconds(15));

        byte[] hashA = HashStreamPackets(a, channels: 2);
        byte[] hashB = HashStreamPackets(b, channels: 2);
        Assert.Equal(hashA, hashB);

        int surroundPacketCount = 0;
        a.StreamFloat32Packets(channels: 8, (_, bytes) =>
        {
            Assert.Equal(ContinuousMusicBedStream.PacketFrames * 8 * sizeof(float), bytes.Length);
            ReadOnlySpan<float> floats = MemoryMarshal.Cast<byte, float>(bytes);
            for (int f = 0; f < ContinuousMusicBedStream.PacketFrames; f++)
            {
                int baseIdx = f * 8;
                for (int ch = 2; ch < 8; ch++)
                {
                    Assert.Equal(0f, floats[baseIdx + ch]);
                }
            }

            surroundPacketCount++;
        });

        Assert.Equal(a.TotalPackets, surroundPacketCount);
    }

    [Fact]
    public void Generator_rejects_gaps_longer_than_300ms_when_internal_compression_is_disabled()
    {
        // Construct a clip with an explicit 500 ms digital silence hole in the middle.
        var samples = new float[16_000 * 3];
        for (int i = 0; i < 16_000; i++)
        {
            samples[i] = 0.25f * MathF.Sin(2f * MathF.PI * 440f * i / 16_000f);
            samples[24_000 + i] = 0.25f * MathF.Sin(2f * MathF.PI * 440f * i / 16_000f);
        }

        var clip = new ContinuousMusicBedGenerator.SpeechClipInput("gap_test", "one two", samples);
        Assert.Throws<InvalidOperationException>(() =>
            ContinuousMusicBedGenerator.CreateContinuousStream(
                [clip],
                TimeSpan.FromSeconds(5),
                compressInternalPauses: false));

        // With compression enabled, the 500 ms hole is compressed under 300 ms and passes the invariant.
        ContinuousMusicBedStream compressed = ContinuousMusicBedGenerator.CreateContinuousStream(
            [clip],
            TimeSpan.FromSeconds(5),
            compressInternalPauses: true);
        Assert.InRange(compressed.MaxSpeechBodySilenceRunMs, 0, ContinuousMusicBedStream.MaxAllowedSpeechSilenceRunMs);
    }

    private static byte[] HashStreamPackets(ContinuousMusicBedStream stream, int channels)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        stream.StreamFloat32Packets(channels, (_, bytes) => hasher.AppendData(bytes));
        return hasher.GetHashAndReset();
    }
}
