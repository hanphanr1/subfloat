using System.IO;
using System.Runtime.InteropServices;
using SubFloat.Core.Audio;
using SubFloat.Core.Pipeline;

namespace SubFloat.Core.Tests.Fixtures;

/// <summary>
/// Metadata and 16 kHz mono speech body for a deterministic 48 kHz stereo loopback stream with a continuous
/// procedural music bed (0 bytes of generated audio committed to git).
/// </summary>
public sealed class ContinuousMusicBedStream
{
    public const int OutputSampleRateHz = 48_000;
    public const int PacketDurationMs = 10;
    public const int PacketFrames = OutputSampleRateHz * PacketDurationMs / 1_000; // 480 frames
    public const float SpeechLowRmsThreshold = 0.005f;
    public const int MaxAllowedSpeechSilenceRunMs = 300;
    public const float TargetPeakAmplitude = 0.8912509f; // -1 dBFS = 10^(-1/20)

    private readonly float[] _speech16k;
    private readonly double? _musicBedRelativeDb;
    private readonly float _bedGain;
    private readonly float _outputGain;
    private readonly ulong _seed;

    internal ContinuousMusicBedStream(
        float[] speech16k,
        TimeSpan introDuration,
        TimeSpan trailingDuration,
        double? musicBedRelativeDb,
        float speechRms,
        float bedGain,
        float outputGain,
        double measuredBedRelativeDb,
        float measuredPeak,
        int maxSpeechBodySilenceRunMs,
        string transcript,
        IReadOnlyList<SpeechSpan> speechSpans,
        IReadOnlyList<string> sourceClipIds,
        ulong seed)
    {
        _speech16k = speech16k;
        IntroDuration = introDuration;
        TrailingDuration = trailingDuration;
        _musicBedRelativeDb = musicBedRelativeDb;
        SpeechRms = speechRms;
        _bedGain = bedGain;
        _outputGain = outputGain;
        MeasuredBedRelativeDb = measuredBedRelativeDb;
        MeasuredPeak = measuredPeak;
        MaxSpeechBodySilenceRunMs = maxSpeechBodySilenceRunMs;
        Transcript = transcript;
        SpeechSpans = speechSpans;
        SourceClipIds = sourceClipIds;
        _seed = seed;

        IntroFrames48k = (long)Math.Round(introDuration.TotalSeconds * OutputSampleRateHz);
        SpeechFrames48k = (long)speech16k.Length * 3L;
        TrailingFrames48k = (long)Math.Round(trailingDuration.TotalSeconds * OutputSampleRateHz);
        TotalFrames48k = IntroFrames48k + SpeechFrames48k + TrailingFrames48k;
        TotalPackets = (int)((TotalFrames48k + PacketFrames - 1) / PacketFrames);
    }

    public TimeSpan IntroDuration { get; }

    public TimeSpan SpeechDuration => TimeSpan.FromSeconds((double)_speech16k.Length / AudioFormat.CaptionSampleRate);

    public TimeSpan TrailingDuration { get; }

    public TimeSpan TotalDuration => TimeSpan.FromSeconds((double)TotalFrames48k / OutputSampleRateHz);

    public long IntroFrames48k { get; }

    public long SpeechFrames48k { get; }

    public long TrailingFrames48k { get; }

    public long TotalFrames48k { get; }

    public int TotalPackets { get; }

    public float SpeechRms { get; }

    public double MeasuredBedRelativeDb { get; }

    public float MeasuredPeak { get; }

    public int MaxSpeechBodySilenceRunMs { get; }

    public string Transcript { get; }

    public IReadOnlyList<SpeechSpan> SpeechSpans { get; }

    public IReadOnlyList<string> SourceClipIds { get; }

    public ReadOnlySpan<float> Speech16k => _speech16k;

    internal ulong Seed => _seed;

    /// <summary>
    /// Streams raw 48 kHz IEEE Float32 10 ms packets (480 frames/packet) into <paramref name="onPacket"/> using a single
    /// reusable buffer (zero per-packet heap allocations). Supports stereo (2 ch) or 7.1 stereo-in-surround (8 ch).
    /// </summary>
    public void StreamFloat32Packets(int channels, Action<int, ReadOnlySpan<byte>> onPacket)
    {
        ArgumentNullException.ThrowIfNull(onPacket);
        if (channels is not (2 or 8))
        {
            throw new ArgumentOutOfRangeException(nameof(channels), channels, "Only 2-channel stereo or 8-channel 7.1 surround is supported.");
        }

        var synth = new MusicBedSynthesizer(_seed);
        float[] packetFloats = new float[PacketFrames * channels];
        Span<byte> packetBytes = MemoryMarshal.AsBytes(packetFloats.AsSpan());

        for (int packetIndex = 0; packetIndex < TotalPackets; packetIndex++)
        {
            long frameStart = (long)packetIndex * PacketFrames;
            FillPacket(frameStart, channels, synth, packetFloats);
            onPacket(packetIndex, packetBytes);
        }
    }

    /// <summary>
    /// Streams 48 kHz stereo float32 frames downsampled through SubFloat's real <see cref="AudioResampler"/> to 16 kHz mono
    /// (for direct verification on Linux without Windows WASAPI types).
    /// </summary>
    public float[] RenderDownsampled16kMono()
    {
        var resampler = new AudioResampler(new AudioFormat(OutputSampleRateHz, 2));
        var output = new List<float>((int)(TotalFrames48k / 3) + 64);
        var synth = new MusicBedSynthesizer(_seed);
        float[] packetFloats = new float[PacketFrames * 2];
        float[] outChunk = new float[Math.Max(PacketFrames, 256)];

        for (int packetIndex = 0; packetIndex < TotalPackets; packetIndex++)
        {
            long frameStart = (long)packetIndex * PacketFrames;
            FillPacket(frameStart, channels: 2, synth, packetFloats);
            int required = resampler.GetOutputCount(PacketFrames);
            if (outChunk.Length < required)
            {
                outChunk = new float[required];
            }

            int produced = resampler.Process(packetFloats, outChunk);
            for (int i = 0; i < produced; i++)
            {
                output.Add(outChunk[i]);
            }
        }

        int tailPending = resampler.PendingOutputCount;
        if (tailPending > 0)
        {
            float[] tail = new float[tailPending];
            int flushed = resampler.Flush(tail);
            for (int i = 0; i < flushed; i++)
            {
                output.Add(tail[i]);
            }
        }

        return [.. output];
    }

    internal void FillPacket(long frameStart, int channels, MusicBedSynthesizer synth, Span<float> interleaved)
    {
        interleaved.Clear();
        bool hasMusic = _musicBedRelativeDb.HasValue;
        long speechEndFrame = IntroFrames48k + SpeechFrames48k;

        for (int i = 0; i < PacketFrames; i++)
        {
            long frame = frameStart + i;
            float speech = 0f;
            if (frame >= IntroFrames48k && frame < speechEndFrame)
            {
                speech = ContinuousMusicBedGenerator.Upsample3x(_speech16k, frame - IntroFrames48k);
            }

            float left = speech;
            float right = speech;
            if (hasMusic)
            {
                (float bedL, float bedR) = synth.NextStereoSample(frame);
                left += bedL * _bedGain;
                right += bedR * _bedGain;
            }

            left *= _outputGain;
            right *= _outputGain;

            int baseIdx = i * channels;
            interleaved[baseIdx] = left;
            interleaved[baseIdx + 1] = right;
        }
    }
}

/// <summary>
/// Deterministic generator producing continuous-talk (&gt;= 240 s, zero pauses &gt; 300 ms) + continuous 48 kHz stereo
/// music bed streams calibrated to a requested bed-to-speech ratio (default -16 dB) with a 2.0 s music-only intro.
/// Zero audio bytes are committed to git; all mixing and packetization run deterministically from a fixed seed.
/// </summary>
public static class ContinuousMusicBedGenerator
{
    public const int DefaultInterUtteranceGapMs = 150;
    public const int DefaultMaxInternalGapMs = 180;
    public const int DefaultCompressedInternalGapMs = 140;
    public const double DefaultMusicBedRelativeDb = -16.0;
    public const ulong DefaultSeed = 0x51A7_C0DE_2026_1207UL;

    public static readonly TimeSpan DefaultIntroDuration = TimeSpan.FromSeconds(2.0);
    public static readonly TimeSpan DefaultMinimumSpeechDuration = TimeSpan.FromMinutes(4);
    public static readonly TimeSpan DefaultTrailingDuration = TimeSpan.FromMilliseconds(500);

    // Precomputed Lanczos-3 weights for exact 3x upsampling at fractional offsets 1/3 and 2/3 (taps k = -2..+3).
    private static readonly float[] LanczosPhase1 = ComputeLanczos3Weights(1.0 / 3.0);
    private static readonly float[] LanczosPhase2 = ComputeLanczos3Weights(2.0 / 3.0);

    public sealed record SpeechClipInput(string Id, string Text, float[] Samples);

    /// <summary>
    /// Builds the default 4-minute continuous single-speaker English monologue + continuous -16 dB stereo music-bed stream
    /// (cycling the committed English utterances with trimmed silence, compressed internal pauses, 150 ms inter-utterance
    /// gaps, and a 2.0 s music-only intro; zero pauses &gt; 300 ms across the full 240+ s speech body).
    /// </summary>
    public static ContinuousMusicBedStream CreateFourMinuteContinuousTalkMusicBed(
        TimeSpan? minimumSpeechDuration = null,
        double musicBedRelativeDb = DefaultMusicBedRelativeDb,
        TimeSpan? introDuration = null,
        int interUtteranceGapMs = DefaultInterUtteranceGapMs,
        ulong seed = DefaultSeed)
    {
        SpeechFixtureManifest manifest = FixtureAudio.LoadManifest();
        var clips = new List<SpeechClipInput>();
        foreach (SpeechFixtureEntry entry in manifest.Fixtures)
        {
            if (!string.Equals(entry.Language, "en", StringComparison.Ordinal)
                || !string.Equals(entry.Role, "utterance", StringComparison.Ordinal))
            {
                continue;
            }

            float[] samples = FixtureAudio.ReadSamples(entry.File, out AudioFormat format, out WavEncoding encoding);
            if (format != AudioFormat.Caption || encoding != WavEncoding.Pcm16)
            {
                throw new InvalidDataException($"Fixture '{entry.File}' must be 16 kHz mono PCM16.");
            }

            clips.Add(new SpeechClipInput(entry.Id, entry.Text, samples));
        }

        return CreateContinuousStream(
            clips,
            minimumSpeechDuration ?? DefaultMinimumSpeechDuration,
            musicBedRelativeDb,
            introDuration ?? DefaultIntroDuration,
            DefaultTrailingDuration,
            interUtteranceGapMs,
            compressInternalPauses: true,
            seed: seed);
    }

    /// <summary>
    /// Builds a continuous stream from the 3 committed FLEURS real-speech fixtures with a continuous stereo music bed.
    /// </summary>
    public static ContinuousMusicBedStream CreateRealSpeechFourMinuteMusicBed(
        TimeSpan? minimumSpeechDuration = null,
        double musicBedRelativeDb = DefaultMusicBedRelativeDb,
        TimeSpan? introDuration = null,
        int interUtteranceGapMs = DefaultInterUtteranceGapMs,
        ulong seed = DefaultSeed)
    {
        RealSpeechFixtureManifest manifest = RealSpeechFixtureAudio.LoadManifest();
        var clips = new List<SpeechClipInput>(manifest.Fixtures.Count);
        foreach (RealSpeechFixtureEntry entry in manifest.Fixtures)
        {
            float[] samples = RealSpeechFixtureAudio.ReadSamples(entry.File, out AudioFormat format, out WavEncoding encoding);
            if (format != AudioFormat.Caption || encoding != WavEncoding.Pcm16)
            {
                throw new InvalidDataException($"Fixture '{entry.File}' must be 16 kHz mono PCM16.");
            }

            clips.Add(new SpeechClipInput(entry.Id, entry.Text, samples));
        }

        return CreateContinuousStream(
            clips,
            minimumSpeechDuration ?? DefaultMinimumSpeechDuration,
            musicBedRelativeDb,
            introDuration ?? DefaultIntroDuration,
            DefaultTrailingDuration,
            interUtteranceGapMs,
            compressInternalPauses: true,
            seed: seed);
    }

    /// <summary>
    /// Builds a 48 kHz stereo float32 stream from unmodified 16 kHz mono speech (for clean or music-bed WER tests).
    /// </summary>
    public static ContinuousMusicBedStream CreateFromRawSpeech16k(
        float[] speech16k,
        string transcript,
        IReadOnlyList<string> sourceClipIds,
        double? musicBedRelativeDb = null,
        TimeSpan? introDuration = null,
        TimeSpan? trailingDuration = null,
        ulong seed = DefaultSeed)
    {
        ArgumentNullException.ThrowIfNull(speech16k);
        ArgumentNullException.ThrowIfNull(transcript);
        ArgumentNullException.ThrowIfNull(sourceClipIds);

        TimeSpan intro = introDuration ?? TimeSpan.Zero;
        TimeSpan trailing = trailingDuration ?? DefaultTrailingDuration;
        if (intro < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(introDuration), intro, "Intro duration cannot be negative.");
        }

        if (trailing < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(trailingDuration), trailing, "Trailing duration cannot be negative.");
        }

        float speechRms = ComputeActiveSpeechRms(speech16k);
        if (speechRms <= 0f)
        {
            throw new InvalidOperationException("Speech waveform has zero energy.");
        }

        int maxSilenceRunMs = MeasureMaxLowRmsRunMs(speech16k, ContinuousMusicBedStream.SpeechLowRmsThreshold);
        SpeechSpan span = new(intro, intro + TimeSpan.FromSeconds((double)speech16k.Length / AudioFormat.CaptionSampleRate));

        return FinalizeStream(
            speech16k,
            intro,
            trailing,
            musicBedRelativeDb,
            speechRms,
            maxSilenceRunMs,
            transcript,
            [span],
            sourceClipIds,
            seed);
    }

    /// <summary>
    /// Concatenates <paramref name="clips"/> into a continuous speech body of at least <paramref name="minimumSpeechDuration"/>,
    /// verifies no 20 ms frame run has RMS &lt; 0.005 for &gt; 300 ms, mixes a deterministic 48 kHz stereo music bed at
    /// <paramref name="musicBedRelativeDb"/> relative to speech RMS with a music-only intro, and peak-normalizes to -1 dBFS.
    /// </summary>
    public static ContinuousMusicBedStream CreateContinuousStream(
        IReadOnlyList<SpeechClipInput> clips,
        TimeSpan minimumSpeechDuration,
        double? musicBedRelativeDb = DefaultMusicBedRelativeDb,
        TimeSpan? introDuration = null,
        TimeSpan? trailingDuration = null,
        int interUtteranceGapMs = DefaultInterUtteranceGapMs,
        bool compressInternalPauses = true,
        ulong seed = DefaultSeed)
    {
        ArgumentNullException.ThrowIfNull(clips);
        if (clips.Count == 0)
        {
            throw new ArgumentException("At least one speech clip is required.", nameof(clips));
        }

        if (minimumSpeechDuration <= TimeSpan.Zero || minimumSpeechDuration > TimeSpan.FromMinutes(15))
        {
            throw new ArgumentOutOfRangeException(nameof(minimumSpeechDuration), minimumSpeechDuration, "Duration must be in (0, 15] minutes.");
        }

        if (interUtteranceGapMs < 0 || interUtteranceGapMs >= ContinuousMusicBedStream.MaxAllowedSpeechSilenceRunMs)
        {
            throw new ArgumentOutOfRangeException(
                nameof(interUtteranceGapMs),
                interUtteranceGapMs,
                $"Inter-utterance gap must be in [0, {ContinuousMusicBedStream.MaxAllowedSpeechSilenceRunMs - 1}] ms.");
        }

        TimeSpan intro = introDuration ?? DefaultIntroDuration;
        TimeSpan trailing = trailingDuration ?? DefaultTrailingDuration;
        if (intro < TimeSpan.Zero || trailing < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(introDuration), "Intro and trailing durations cannot be negative.");
        }

        var prepared = new (SpeechClipInput Clip, float[] Samples)[clips.Count];
        for (int i = 0; i < clips.Count; i++)
        {
            float[] trimmed = TrimSilence(clips[i].Samples);
            if (compressInternalPauses)
            {
                trimmed = CompressLongInternalPauses(
                    trimmed,
                    ContinuousMusicBedStream.SpeechLowRmsThreshold,
                    DefaultMaxInternalGapMs,
                    DefaultCompressedInternalGapMs);
            }

            if (trimmed.Length < AudioFormat.CaptionFrameSize)
            {
                throw new InvalidDataException($"Prepared clip '{clips[i].Id}' has insufficient audible speech.");
            }

            prepared[i] = (clips[i], trimmed);
        }

        int sampleRate = AudioFormat.CaptionSampleRate;
        int targetSamples = checked((int)Math.Ceiling(minimumSpeechDuration.TotalSeconds * sampleRate));
        int gapSamples = interUtteranceGapMs * sampleRate / 1_000;

        var picks = new List<int>();
        int totalSamples = 0;
        int index = 0;
        while (totalSamples < targetSamples)
        {
            if (picks.Count > 0)
            {
                totalSamples = checked(totalSamples + gapSamples);
            }

            int pick = index % prepared.Length;
            picks.Add(pick);
            totalSamples = checked(totalSamples + prepared[pick].Samples.Length);
            index++;
        }

        var speech16k = new float[totalSamples];
        var clipIds = new string[picks.Count];
        var texts = new string[picks.Count];
        var spans = new SpeechSpan[picks.Count];
        int writePos = 0;

        for (int i = 0; i < picks.Count; i++)
        {
            if (i > 0)
            {
                writePos += gapSamples;
            }

            (SpeechClipInput clip, float[] samples) = prepared[picks[i]];
            samples.CopyTo(speech16k.AsSpan(writePos));
            TimeSpan spanStart = intro + TimeSpan.FromSeconds((double)writePos / sampleRate);
            writePos += samples.Length;
            TimeSpan spanEnd = intro + TimeSpan.FromSeconds((double)writePos / sampleRate);
            spans[i] = new SpeechSpan(spanStart, spanEnd);
            clipIds[i] = clip.Id;
            texts[i] = clip.Text;
        }

        // Self-verifying invariant: NO contiguous run of 20 ms frames across the speech body has RMS < 0.005 for > 300 ms.
        int maxSilenceRunMs = MeasureMaxLowRmsRunMs(speech16k, ContinuousMusicBedStream.SpeechLowRmsThreshold);
        if (maxSilenceRunMs > ContinuousMusicBedStream.MaxAllowedSpeechSilenceRunMs)
        {
            throw new InvalidOperationException(
                $"Continuous speech invariant violated: longest low-RMS (< {ContinuousMusicBedStream.SpeechLowRmsThreshold}) run was {maxSilenceRunMs} ms (> {ContinuousMusicBedStream.MaxAllowedSpeechSilenceRunMs} ms).");
        }

        float speechRms = ComputeActiveSpeechRms(speech16k);
        return FinalizeStream(
            speech16k,
            intro,
            trailing,
            musicBedRelativeDb,
            speechRms,
            maxSilenceRunMs,
            string.Join(' ', texts),
            spans,
            clipIds,
            seed);
    }

    /// <summary>
    /// Scans all 20 ms frames (320 samples at 16 kHz) in <paramref name="samples16k"/> and returns the longest contiguous
    /// duration in milliseconds whose frame RMS is strictly below <paramref name="rmsThreshold"/>.
    /// </summary>
    public static int MeasureMaxLowRmsRunMs(ReadOnlySpan<float> samples16k, float rmsThreshold = ContinuousMusicBedStream.SpeechLowRmsThreshold)
    {
        const int frameSize = AudioFormat.CaptionFrameSize;
        int maxRunFrames = 0;
        int currentRunFrames = 0;

        for (int offset = 0; offset + frameSize <= samples16k.Length; offset += frameSize)
        {
            if (ComputeRms(samples16k.Slice(offset, frameSize)) < rmsThreshold)
            {
                currentRunFrames++;
                if (currentRunFrames > maxRunFrames)
                {
                    maxRunFrames = currentRunFrames;
                }
            }
            else
            {
                currentRunFrames = 0;
            }
        }

        return maxRunFrames * 20;
    }

    internal static float Upsample3x(float[] samples16k, long frame48k)
    {
        int baseIndex = (int)(frame48k / 3);
        int phase = (int)(frame48k % 3);
        if (phase == 0)
        {
            return baseIndex < samples16k.Length ? samples16k[baseIndex] : 0f;
        }

        float[] weights = phase == 1 ? LanczosPhase1 : LanczosPhase2;
        float acc = 0f;
        for (int tap = 0; tap < 6; tap++)
        {
            int srcIdx = baseIndex + tap - 2;
            if ((uint)srcIdx < (uint)samples16k.Length)
            {
                acc += samples16k[srcIdx] * weights[tap];
            }
        }

        return acc;
    }

    private static ContinuousMusicBedStream FinalizeStream(
        float[] speech16k,
        TimeSpan intro,
        TimeSpan trailing,
        double? musicBedRelativeDb,
        float speechRms,
        int maxSilenceRunMs,
        string transcript,
        IReadOnlyList<SpeechSpan> spans,
        IReadOnlyList<string> clipIds,
        ulong seed)
    {
        float bedGain = 0f;
        double measuredBedRelativeDb = double.NegativeInfinity;

        if (musicBedRelativeDb.HasValue)
        {
            if (!double.IsFinite(musicBedRelativeDb.Value) || musicBedRelativeDb.Value > 0.0 || musicBedRelativeDb.Value < -60.0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(musicBedRelativeDb),
                    musicBedRelativeDb,
                    "Music bed relative level must be in [-60, 0] dB.");
            }

            // Calibrate bed gain over one full 8-second (4-bar) cycle so mono-mixed bed RMS equals target SNR.
            const long calibrationFrames = ContinuousMusicBedStream.OutputSampleRateHz * 8L;
            var calSynth = new MusicBedSynthesizer(seed);
            double sumSquaresMono = 0;
            for (long f = 0; f < calibrationFrames; f++)
            {
                (float l, float r) = calSynth.NextStereoSample(f);
                double mono = 0.5 * (l + r);
                sumSquaresMono += mono * mono;
            }

            double bedUnitMonoRms = Math.Sqrt(sumSquaresMono / calibrationFrames);
            double targetBedRms = speechRms * Math.Pow(10.0, musicBedRelativeDb.Value / 20.0);
            bedGain = (float)(targetBedRms / bedUnitMonoRms);
        }

        // Streaming calibration pass (3.8 KiB buffer, zero big allocation) to compute exact peak and verified bed dB.
        long introFrames48k = (long)Math.Round(intro.TotalSeconds * ContinuousMusicBedStream.OutputSampleRateHz);
        long speechFrames48k = (long)speech16k.Length * 3L;
        long trailingFrames48k = (long)Math.Round(trailing.TotalSeconds * ContinuousMusicBedStream.OutputSampleRateHz);
        long totalFrames48k = introFrames48k + speechFrames48k + trailingFrames48k;
        long speechEndFrame = introFrames48k + speechFrames48k;

        var passSynth = new MusicBedSynthesizer(seed);
        float rawPeak = 0f;
        double bedMonoEnergyDuringSpeech = 0;
        long speechFramesCounted = 0;

        for (long f = 0; f < totalFrames48k; f++)
        {
            float speech = f >= introFrames48k && f < speechEndFrame
                ? Upsample3x(speech16k, f - introFrames48k)
                : 0f;

            float left = speech;
            float right = speech;
            if (musicBedRelativeDb.HasValue)
            {
                (float bedL, float bedR) = passSynth.NextStereoSample(f);
                float scaledL = bedL * bedGain;
                float scaledR = bedR * bedGain;
                left += scaledL;
                right += scaledR;

                if (f >= introFrames48k && f < speechEndFrame)
                {
                    double bedMono = 0.5 * (scaledL + scaledR);
                    bedMonoEnergyDuringSpeech += bedMono * bedMono;
                    speechFramesCounted++;
                }
            }

            float absL = MathF.Abs(left);
            float absR = MathF.Abs(right);
            if (absL > rawPeak)
            {
                rawPeak = absL;
            }

            if (absR > rawPeak)
            {
                rawPeak = absR;
            }
        }

        float outputGain = rawPeak > 0f ? ContinuousMusicBedStream.TargetPeakAmplitude / rawPeak : 1f;
        float measuredPeak = rawPeak * outputGain;
        if (musicBedRelativeDb.HasValue && speechFramesCounted > 0)
        {
            double actualBedMonoRms = Math.Sqrt(bedMonoEnergyDuringSpeech / speechFramesCounted);
            measuredBedRelativeDb = 20.0 * Math.Log10(actualBedMonoRms / speechRms);
        }

        return new ContinuousMusicBedStream(
            speech16k,
            intro,
            trailing,
            musicBedRelativeDb,
            speechRms,
            bedGain,
            outputGain,
            measuredBedRelativeDb,
            measuredPeak,
            maxSilenceRunMs,
            transcript,
            spans,
            clipIds,
            seed);
    }

    private static float[] TrimSilence(ReadOnlySpan<float> samples)
    {
        const int frameSize = AudioFormat.CaptionFrameSize;
        const int minConsecutiveSpeechFrames = 3; // 60 ms ignores isolated mic/mouse clicks after speech ends
        float clipRms = ComputeRms(samples);
        float activeThreshold = MathF.Max(0.030f, clipRms * 0.35f);
        int first = -1;
        int lastEnd = -1;
        int run = 0;

        for (int offset = 0; offset + frameSize <= samples.Length; offset += frameSize)
        {
            if (ComputeRms(samples.Slice(offset, frameSize)) >= activeThreshold)
            {
                run++;
                if (run >= minConsecutiveSpeechFrames)
                {
                    if (first < 0)
                    {
                        first = offset - ((minConsecutiveSpeechFrames - 1) * frameSize);
                    }

                    lastEnd = offset + frameSize;
                }
            }
            else
            {
                run = 0;
            }
        }

        if (first < 0)
        {
            // Fallback for very quiet synthetic clips in unit tests.
            for (int offset = 0; offset + frameSize <= samples.Length; offset += frameSize)
            {
                if (ComputeRms(samples.Slice(offset, frameSize)) >= 0.01f)
                {
                    if (first < 0)
                    {
                        first = offset;
                    }

                    lastEnd = offset + frameSize;
                }
            }
        }

        if (first < 0)
        {
            return [];
        }

        int pad = frameSize * 2; // 40 ms pad preserves leading/trailing consonants without leaving silent tails
        int start = Math.Max(0, first - pad);
        int end = Math.Min(samples.Length, lastEnd + pad);
        return samples.Slice(start, end - start).ToArray();
    }

    private static float[] CompressLongInternalPauses(
        float[] samples,
        float lowRmsThreshold,
        int maxAllowedGapMs,
        int targetGapMs)
    {
        const int frameSize = AudioFormat.CaptionFrameSize;
        int maxAllowedFrames = maxAllowedGapMs / 20;
        int targetFrames = targetGapMs / 20;
        int halfKeepFrames = targetFrames / 2;
        int totalFrames = samples.Length / frameSize;
        if (totalFrames <= maxAllowedFrames)
        {
            return samples;
        }

        var isLow = new bool[totalFrames];
        for (int f = 0; f < totalFrames; f++)
        {
            isLow[f] = ComputeRms(samples.AsSpan(f * frameSize, frameSize)) < lowRmsThreshold;
        }

        var result = new List<float>(samples.Length);
        int frame = 0;
        while (frame < totalFrames)
        {
            if (!isLow[frame])
            {
                AddRange(result, samples.AsSpan(frame * frameSize, frameSize));
                frame++;
                continue;
            }

            int runStart = frame;
            while (frame < totalFrames && isLow[frame])
            {
                frame++;
            }

            int runLen = frame - runStart;
            if (runLen <= maxAllowedFrames)
            {
                AddRange(result, samples.AsSpan(runStart * frameSize, runLen * frameSize));
            }
            else
            {
                int leftKeep = halfKeepFrames * frameSize;
                int rightKeep = (targetFrames - halfKeepFrames) * frameSize;
                int fadeSamples = Math.Min(160, Math.Min(leftKeep, rightKeep)); // 10 ms smooth crossfade

                ReadOnlySpan<float> leftSlice = samples.AsSpan(runStart * frameSize, leftKeep);
                ReadOnlySpan<float> rightSlice = samples.AsSpan((frame * frameSize) - rightKeep, rightKeep);

                AddRange(result, leftSlice[..(leftKeep - fadeSamples)]);
                for (int i = 0; i < fadeSamples; i++)
                {
                    float alpha = (float)(i + 1) / (fadeSamples + 1);
                    float blended = (leftSlice[leftKeep - fadeSamples + i] * (1f - alpha)) + (rightSlice[i] * alpha);
                    result.Add(blended);
                }

                AddRange(result, rightSlice[fadeSamples..]);
            }
        }

        int remainderStart = totalFrames * frameSize;
        if (remainderStart < samples.Length)
        {
            AddRange(result, samples.AsSpan(remainderStart));
        }

        return [.. result];
    }

    private static void AddRange(List<float> dest, ReadOnlySpan<float> source)
    {
        for (int i = 0; i < source.Length; i++)
        {
            dest.Add(source[i]);
        }
    }

    private static float ComputeActiveSpeechRms(ReadOnlySpan<float> samples)
    {
        const int frameSize = AudioFormat.CaptionFrameSize;
        double sumSquares = 0;
        long activeSamples = 0;
        for (int offset = 0; offset + frameSize <= samples.Length; offset += frameSize)
        {
            ReadOnlySpan<float> frame = samples.Slice(offset, frameSize);
            float rms = ComputeRms(frame);
            if (rms >= 0.01f)
            {
                for (int i = 0; i < frame.Length; i++)
                {
                    sumSquares += frame[i] * frame[i];
                }

                activeSamples += frame.Length;
            }
        }

        return activeSamples > 0 ? (float)Math.Sqrt(sumSquares / activeSamples) : ComputeRms(samples);
    }

    private static float ComputeRms(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
        {
            return 0f;
        }

        double sum = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            double s = samples[i];
            sum += s * s;
        }

        return (float)Math.Sqrt(sum / samples.Length);
    }

    private static float[] ComputeLanczos3Weights(double frac)
    {
        var weights = new float[6];
        double sum = 0;
        for (int i = 0; i < 6; i++)
        {
            double x = frac - (i - 2);
            double w = LanczosKernel(x, 3.0);
            weights[i] = (float)w;
            sum += w;
        }

        for (int i = 0; i < 6; i++)
        {
            weights[i] = (float)(weights[i] / sum);
        }

        return weights;
    }

    private static double LanczosKernel(double x, double a)
    {
        double abs = Math.Abs(x);
        if (abs < 1e-12)
        {
            return 1.0;
        }

        if (abs >= a)
        {
            return 0.0;
        }

        double pix = Math.PI * x;
        return (Math.Sin(pix) / pix) * (Math.Sin(pix / a) / (pix / a));
    }
}

/// <summary>
/// Deterministic 48 kHz stereo lo-fi/tech-video continuous music bed: 4-bar chord progression
/// (Cmaj7 -&gt; Am7 -&gt; Fmaj7 -&gt; G7, 2 s/bar, fundamental + 2nd/3rd harmonics in 130-660 Hz),
/// band-limited stereo pink noise (200-3500 Hz), and a 2 Hz envelope (0.75..1.0) so energy never drops to zero.
/// </summary>
internal sealed class MusicBedSynthesizer
{
    private const double SampleRate = ContinuousMusicBedStream.OutputSampleRateHz;
    private const double BarSeconds = 2.0;
    private const long BarFrames = (long)(SampleRate * BarSeconds); // 96,000 frames per bar
    private const long CrossfadeFrames = 1_200; // 25 ms smooth crossfade at bar boundaries
    private const double TwoPi = 2.0 * Math.PI;
    private const int ResyncInterval = 480; // resync oscillator trig every 10 ms to eliminate drift

    // 4-bar chord progression (Cmaj7 -> Am7 -> Fmaj7 -> G7), warm voicing in 130-440 Hz (harmonics up to ~660 Hz).
    private static readonly double[][] Chords =
    [
        [130.81, 164.81, 196.00, 246.94, 329.63], // Cmaj7
        [110.00, 164.81, 196.00, 261.63, 329.63], // Am7
        [174.61, 220.00, 261.63, 329.63, 440.00], // Fmaj7
        [196.00, 246.94, 293.66, 349.23, 392.00], // G7
    ];

    // Precomputed 1-pole IIR coefficients for ~200 Hz HPF and ~3500 Hz LPF at 48 kHz.
    private static readonly double HpAlpha = 1.0 / (1.0 + (TwoPi * 200.0 / SampleRate));
    private static readonly double LpAlpha = (TwoPi * 3500.0 / SampleRate) / (1.0 + (TwoPi * 3500.0 / SampleRate));
    private static readonly (double Sin, double Cos) EnvStep = Math.SinCos(TwoPi * 2.0 / SampleRate);
    private static readonly (double Sin, double Cos)[][] StepL = BuildSteps(+0.35);
    private static readonly (double Sin, double Cos)[][] StepR = BuildSteps(-0.35);

    private readonly double[][] _sinL = CreateChordState();
    private readonly double[][] _cosL = CreateChordState();
    private readonly double[][] _sinR = CreateChordState();
    private readonly double[][] _cosR = CreateChordState();

    private double _envSin;
    private double _envCos = 1.0;
    private long _expectedFrame = -1;
    private ulong _rngState;
    private PinkChannel _pinkL;
    private PinkChannel _pinkR;

    public MusicBedSynthesizer(ulong seed)
    {
        _rngState = seed != 0 ? seed : 0x9E37_79B9_7F4A_7C15UL;
    }

    public (float Left, float Right) NextStereoSample(long frame)
    {
        int barIndex = (int)((frame / BarFrames) & 3);
        long barFrame = frame % BarFrames;
        bool inCrossfade = barFrame < CrossfadeFrames;

        if (frame != _expectedFrame || (frame % ResyncInterval) == 0 || barFrame == 0)
        {
            ResyncOscillators(frame, barIndex, inCrossfade);
        }

        (double curL, double curR) = EvalChord(barIndex);
        if (inCrossfade)
        {
            int prevBar = (barIndex + 3) & 3;
            (double prevL, double prevR) = EvalChord(prevBar);
            double alpha = 0.5 - (0.5 * Math.Cos(Math.PI * ((double)barFrame / CrossfadeFrames)));
            curL = (prevL * (1.0 - alpha)) + (curL * alpha);
            curR = (prevR * (1.0 - alpha)) + (curR * alpha);
        }

        double noiseL = _pinkL.Step(NextWhite());
        double noiseR = _pinkR.Step(NextWhite());

        // 2 Hz modulation strictly in [0.75, 1.0] so bed energy never drops to zero.
        double envelope = 0.875 + (0.125 * _envSin);
        double left = ((curL * 0.20) + (noiseL * 0.14)) * envelope;
        double right = ((curR * 0.20) + (noiseR * 0.14)) * envelope;

        AdvanceOscillators(barIndex, inCrossfade);
        _expectedFrame = frame + 1;
        return ((float)left, (float)right);
    }

    private void ResyncOscillators(long frame, int barIndex, bool inCrossfade)
    {
        double t = frame / SampleRate;
        (_envSin, _envCos) = Math.SinCos(TwoPi * 2.0 * t);

        ResyncChord(barIndex, t);
        if (inCrossfade)
        {
            ResyncChord((barIndex + 3) & 3, t);
        }
    }

    private void ResyncChord(int barIndex, double t)
    {
        double[] notes = Chords[barIndex];
        for (int i = 0; i < notes.Length; i++)
        {
            double detune = (i & 1) == 0 ? 0.35 : -0.35;
            (_sinL[barIndex][i], _cosL[barIndex][i]) = Math.SinCos(TwoPi * (notes[i] + detune) * t);
            (_sinR[barIndex][i], _cosR[barIndex][i]) = Math.SinCos(TwoPi * (notes[i] - detune) * t);
        }
    }

    private (double Left, double Right) EvalChord(int barIndex)
    {
        double[] sL = _sinL[barIndex];
        double[] cL = _cosL[barIndex];
        double[] sR = _sinR[barIndex];
        double[] cR = _cosR[barIndex];

        double left = 0;
        double right = 0;
        int count = sL.Length;
        for (int i = 0; i < count; i++)
        {
            double sl = sL[i];
            double cl = cL[i];
            double sr = sR[i];
            double cr = cR[i];

            // Exact identities: sin(2x) = 2*sin(x)*cos(x), sin(3x) = sin(x)*(3 - 4*sin(x)^2).
            double waveL = sl + (0.70 * sl * cl) + (0.15 * sl * (3.0 - (4.0 * sl * sl)));
            double waveR = sr + (0.70 * sr * cr) + (0.15 * sr * (3.0 - (4.0 * sr * sr)));

            double panL = (i & 1) == 0 ? 0.60 : 0.40;
            double panR = 1.0 - panL;
            left += waveL * panL;
            right += waveR * panR;
        }

        return (left / count, right / count);
    }

    private void AdvanceOscillators(int barIndex, bool inCrossfade)
    {
        double nextEnvSin = (_envSin * EnvStep.Cos) + (_envCos * EnvStep.Sin);
        double nextEnvCos = (_envCos * EnvStep.Cos) - (_envSin * EnvStep.Sin);
        _envSin = nextEnvSin;
        _envCos = nextEnvCos;

        AdvanceChord(barIndex);
        if (inCrossfade)
        {
            AdvanceChord((barIndex + 3) & 3);
        }
    }

    private void AdvanceChord(int barIndex)
    {
        double[] sL = _sinL[barIndex];
        double[] cL = _cosL[barIndex];
        double[] sR = _sinR[barIndex];
        double[] cR = _cosR[barIndex];
        (double Sin, double Cos)[] stepL = StepL[barIndex];
        (double Sin, double Cos)[] stepR = StepR[barIndex];

        for (int i = 0; i < sL.Length; i++)
        {
            double nsL = (sL[i] * stepL[i].Cos) + (cL[i] * stepL[i].Sin);
            double ncL = (cL[i] * stepL[i].Cos) - (sL[i] * stepL[i].Sin);
            sL[i] = nsL;
            cL[i] = ncL;

            double nsR = (sR[i] * stepR[i].Cos) + (cR[i] * stepR[i].Sin);
            double ncR = (cR[i] * stepR[i].Cos) - (sR[i] * stepR[i].Sin);
            sR[i] = nsR;
            cR[i] = ncR;
        }
    }

    private static double[][] CreateChordState()
    {
        var state = new double[Chords.Length][];
        for (int b = 0; b < Chords.Length; b++)
        {
            state[b] = new double[Chords[b].Length];
        }

        return state;
    }

    private static (double Sin, double Cos)[][] BuildSteps(double detuneSign)
    {
        var steps = new (double Sin, double Cos)[Chords.Length][];
        for (int b = 0; b < Chords.Length; b++)
        {
            double[] notes = Chords[b];
            steps[b] = new (double, double)[notes.Length];
            for (int i = 0; i < notes.Length; i++)
            {
                double detune = (i & 1) == 0 ? detuneSign : -detuneSign;
                steps[b][i] = Math.SinCos(TwoPi * (notes[i] + detune) / SampleRate);
            }
        }

        return steps;
    }

    private double NextWhite()
    {
        ulong x = _rngState;
        x ^= x << 13;
        x ^= x >> 7;
        x ^= x << 17;
        _rngState = x;
        // Uniform in [-1, 1].
        return ((x >> 11) * (1.0 / (1UL << 53)) * 2.0) - 1.0;
    }

    private struct PinkChannel
    {
        private double _b0;
        private double _b1;
        private double _b2;
        private double _b3;
        private double _b4;
        private double _b5;
        private double _b6;
        private double _hpPrevX;
        private double _hpPrevY;
        private double _lpPrevY;

        public double Step(double white)
        {
            _b0 = (0.99886 * _b0) + (white * 0.0555179);
            _b1 = (0.99332 * _b1) + (white * 0.0750759);
            _b2 = (0.96900 * _b2) + (white * 0.1538520);
            _b3 = (0.86650 * _b3) + (white * 0.3104856);
            _b4 = (0.55000 * _b4) + (white * 0.5329522);
            _b5 = (-0.7616 * _b5) - (white * 0.0168980);
            double pink = (_b0 + _b1 + _b2 + _b3 + _b4 + _b5 + _b6 + (white * 0.5362)) * 0.11;
            _b6 = white * 0.115926;

            // Band-limit 200-3500 Hz.
            double hp = HpAlpha * (_hpPrevY + pink - _hpPrevX);
            _hpPrevX = pink;
            _hpPrevY = hp;

            double lp = _lpPrevY + (LpAlpha * (hp - _lpPrevY));
            _lpPrevY = lp;
            return lp;
        }
    }
}
