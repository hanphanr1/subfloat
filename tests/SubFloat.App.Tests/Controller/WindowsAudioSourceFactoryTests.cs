using System.IO;
using Microsoft.Extensions.Logging;
using SubFloat.App.Features.Controller.Runtime;
using SubFloat.Audio.Windows;
using SubFloat.Core.Audio;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Controller;

/// <summary>The real factory opens nothing on create and never sends the microphone id to loopback capture.</summary>
public sealed class WindowsAudioSourceFactoryTests
{
    [Fact]
    public async Task System_audio_follows_the_default_output_even_with_a_microphone_chosen()
    {
        var factory = new WindowsAudioSourceFactory(TimeProvider.System);

        await using IAudioSource source = factory.Create(new AudioSettings { Source = AudioSourceKind.System, DeviceId = "mic-1" });

        Assert.Null(Assert.IsType<LoopbackAudioSource>(source).RequestedDeviceId);
    }

    [Fact]
    public async Task The_microphone_opens_the_chosen_device()
    {
        var factory = new WindowsAudioSourceFactory(TimeProvider.System);

        await using IAudioSource source = factory.Create(new AudioSettings { Source = AudioSourceKind.Microphone, DeviceId = "mic-1" });

        Assert.Equal("mic-1", Assert.IsType<MicrophoneAudioSource>(source).RequestedDeviceId);
    }

    [Fact]
    public async Task Dump_asr_wav_wraps_sources_with_incrementing_suffix_and_logs_single_redacted_warning()
    {
        var logger = new RecordingLogger();
        string basePath = Path.Combine(Path.GetTempPath(), "private-user-dir", "clip.wav");
        var factory = new WindowsAudioSourceFactory(TimeProvider.System, dumpAsrWavPath: basePath, logger: logger);

        // Single startup warning, never containing the raw file path.
        (LogLevel level, string message) = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, level);
        Assert.Contains("--dump-asr-wav", message, StringComparison.Ordinal);
        Assert.DoesNotContain("private-user-dir", message, StringComparison.Ordinal);
        Assert.DoesNotContain("clip.wav", message, StringComparison.Ordinal);

        await using IAudioSource first = factory.Create(new AudioSettings { Source = AudioSourceKind.System });
        await using IAudioSource second = factory.Create(new AudioSettings { Source = AudioSourceKind.System });
        await using IAudioSource third = factory.Create(new AudioSettings { Source = AudioSourceKind.Microphone, DeviceId = "mic-1" });

        Assert.Equal(basePath, Assert.IsType<WavTapAudioSource>(first).OutputPath);
        Assert.Equal(
            Path.Combine(Path.GetTempPath(), "private-user-dir", "clip.2.wav"),
            Assert.IsType<WavTapAudioSource>(second).OutputPath);
        Assert.Equal(
            Path.Combine(Path.GetTempPath(), "private-user-dir", "clip.3.wav"),
            Assert.IsType<WavTapAudioSource>(third).OutputPath);
    }

    [Fact]
    public void LogDiagnostics_records_raw_format_and_health_counters_without_device_names()
    {
        var logger = new RecordingLogger();
        var rawFormat = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32, 0x3);

        WindowsAudioSourceFactory.LogDiagnostics(
            logger,
            "loopback",
            new CaptureDiagnosticsEvent(
                CaptureDiagnosticsKind.SessionOpened,
                rawFormat,
                DroppedPackets: 0,
                SynthesizedSilenceFrames: 0,
                DiscontinuityPackets: 0,
                DeviceSwitchCount: 0,
                UsingPollingFallback: false));

        WindowsAudioSourceFactory.LogDiagnostics(
            logger,
            "loopback",
            new CaptureDiagnosticsEvent(
                CaptureDiagnosticsKind.PollingFallbackActivated,
                rawFormat,
                DroppedPackets: 1,
                SynthesizedSilenceFrames: 2,
                DiscontinuityPackets: 4,
                DeviceSwitchCount: 0,
                UsingPollingFallback: true));

        WindowsAudioSourceFactory.LogDiagnostics(
            logger,
            "loopback",
            new CaptureDiagnosticsEvent(
                CaptureDiagnosticsKind.PollingFallbackFailed,
                rawFormat,
                DroppedPackets: 1,
                SynthesizedSilenceFrames: 2,
                DiscontinuityPackets: 4,
                DeviceSwitchCount: 0,
                UsingPollingFallback: false));

        WindowsAudioSourceFactory.LogDiagnostics(
            logger,
            "loopback",
            new CaptureDiagnosticsEvent(
                CaptureDiagnosticsKind.SessionStopped,
                rawFormat,
                DroppedPackets: 3,
                SynthesizedSilenceFrames: 5,
                DiscontinuityPackets: 4,
                DeviceSwitchCount: 1,
                UsingPollingFallback: true,
                DiscontinuityGapMs: 1_250,
                MaxDiscontinuityGapMs: 800));

        Assert.Equal(4, logger.Entries.Count);
        Assert.Equal(LogLevel.Information, logger.Entries[0].Level);
        Assert.Contains("48000 Hz, 2 ch, mask 0x3, IeeeFloat32", logger.Entries[0].Message, StringComparison.Ordinal);

        Assert.Equal(LogLevel.Warning, logger.Entries[1].Level);
        Assert.Contains("polling sync", logger.Entries[1].Message, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(LogLevel.Warning, logger.Entries[2].Level);
        Assert.Contains("event-sync", logger.Entries[2].Message, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(LogLevel.Information, logger.Entries[3].Level);
        Assert.Contains("dropped=3", logger.Entries[3].Message, StringComparison.Ordinal);
        Assert.Contains("silenceFrames=5", logger.Entries[3].Message, StringComparison.Ordinal);
        Assert.Contains("discontinuities=4", logger.Entries[3].Message, StringComparison.Ordinal);
        Assert.Contains("discontinuityGapMs=1250", logger.Entries[3].Message, StringComparison.Ordinal);
        Assert.Contains("maxDiscontinuityGapMs=800", logger.Entries[3].Message, StringComparison.Ordinal);
        Assert.Contains("switches=1", logger.Entries[3].Message, StringComparison.Ordinal);
    }

    private sealed class RecordingLogger : ILogger<WindowsAudioSourceFactory>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
