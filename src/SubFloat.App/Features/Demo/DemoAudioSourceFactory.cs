using SubFloat.App.Features.Controller;
using SubFloat.Core.Audio;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.Demo;

/// <summary>
/// Replaces hardware audio capture during <c>--demo</c> with <see cref="FileAudioSource"/> reading the resolved WAV
/// clip at real-time pace so the full caption pipeline runs without requiring a Windows audio endpoint.
/// </summary>
public sealed class DemoAudioSourceFactory : IAudioSourceFactory
{
    private readonly string _demoFilePath;
    private readonly TimeProvider _time;
    private readonly double _speed;

    public DemoAudioSourceFactory(string demoFilePath, TimeProvider time, double speed = 1.0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(demoFilePath);
        _demoFilePath = demoFilePath;
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _speed = speed;
    }

    public string DemoFilePath => _demoFilePath;

    public IAudioSource Create(AudioSettings audio)
    {
        ArgumentNullException.ThrowIfNull(audio);
        return new FileAudioSource(_demoFilePath, _time, _speed);
    }

    public AppIssueCode Classify(Exception failure) => failure switch
    {
        ControllerIssueException typed => typed.Code,
        _ => AudioFailures.Classify(failure),
    };
}
