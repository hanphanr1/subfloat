using System.Runtime.CompilerServices;
using SubFloat.Core.Audio;

namespace SubFloat.App.Features.Controller;

/// <summary>
/// Passes frames through unchanged and remembers the exception that ended capture, so the controller can name the
/// failure (the pipeline only reports "unreadable" or "failed"). Adds one enumerator layer and no per-frame allocation;
/// frames are yielded before the inner source moves on, so the inner source's buffer-reuse contract still holds.
/// <paramref name="firstFrame"/> is told the capture format once per enumeration, at its first frame (for the log).
/// </summary>
internal sealed class ObservedAudioSource(IAudioSource inner, Action<AudioFormat>? firstFrame = null) : IAudioSource
{
    private Exception? failure;

    public IAudioSource Inner { get; } = inner ?? throw new ArgumentNullException(nameof(inner));

    /// <summary>The first exception the inner source threw, other than cancellation requested by the reader.</summary>
    public Exception? Failure => Volatile.Read(ref failure);

    public async IAsyncEnumerable<AudioFrame> ReadFramesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        IAsyncEnumerator<AudioFrame> frames;
        try
        {
            frames = Inner.ReadFramesAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
        }
        catch (Exception ex) when (Remember(ex, cancellationToken))
        {
            throw;
        }

        await using (frames.ConfigureAwait(false))
        {
            bool first = firstFrame is not null;
            while (true)
            {
                bool more;
                try
                {
                    more = await frames.MoveNextAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (Remember(ex, cancellationToken))
                {
                    throw;
                }

                if (!more)
                {
                    yield break;
                }

                if (first)
                {
                    first = false;
                    ReportFirstFrame(frames.Current.Format);
                }

                yield return frames.Current;
            }
        }
    }

    public ValueTask DisposeAsync() => Inner.DisposeAsync();

    private void ReportFirstFrame(AudioFormat format)
    {
        try
        {
            firstFrame!(format);
        }
        catch (Exception)
        {
            // Logging must never stop capture.
        }
    }

    /// <summary>Records the failure and returns false, so the filter never catches.</summary>
    private bool Remember(Exception ex, CancellationToken cancellationToken)
    {
        if (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Interlocked.CompareExchange(ref failure, ex, null);
        }

        return false;
    }
}
