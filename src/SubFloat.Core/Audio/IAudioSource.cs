namespace SubFloat.Core.Audio;

public interface IAudioSource : IAsyncDisposable
{
    /// <summary>
    /// Reads interleaved float frames. A source may reuse the memory after the next move or disposal
    /// of the enumerator. Copy samples before retaining them beyond that point.
    /// </summary>
    IAsyncEnumerable<AudioFrame> ReadFramesAsync(CancellationToken cancellationToken = default);
}
