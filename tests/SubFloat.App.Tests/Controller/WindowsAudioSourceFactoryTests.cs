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
}
