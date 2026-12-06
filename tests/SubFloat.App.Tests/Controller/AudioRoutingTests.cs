using SubFloat.App.Features.Controller;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Controller;

/// <summary>The stored device id is a microphone id: only the microphone source opens it.</summary>
public sealed class AudioRoutingTests
{
    [Theory]
    [InlineData(AudioSourceKind.System, "mic-1", null)]
    [InlineData(AudioSourceKind.Application, "mic-1", null)]
    [InlineData(AudioSourceKind.Microphone, "mic-1", "mic-1")]
    [InlineData(AudioSourceKind.Microphone, " ", null)]
    [InlineData(AudioSourceKind.Microphone, null, null)]
    public void Only_the_microphone_uses_the_stored_device(AudioSourceKind source, string? deviceId, string? expected)
    {
        var audio = new AudioSettings { Source = source, DeviceId = deviceId };

        Assert.Equal(expected, AudioRouting.DeviceIdFor(audio));
    }
}
