using System.Collections.Concurrent;
using SubFloat.Core.Catalog;

namespace SubFloat.Core.Tests.Catalog;

/// <summary>
/// Real file operations with scripted failures: renames held by "another process" and writes hitting a full disk.
/// Records flush and move calls (by file name) so tests can assert their order.
/// </summary>
internal sealed class FakeFileOperations : IModelFileOperations
{
    private static readonly int SharingViolationHResult = unchecked((int)0x80070020);

    private int _moveFailuresLeft = -1;
    private int _moveAttempts;
    private int _directoryMoveFailuresLeft = -1;
    private int _directoryMoveAttempts;

    /// <summary>Number of leading <see cref="Move"/> calls that fail with a sharing-violation <see cref="IOException"/>.</summary>
    public int MoveFailures
    {
        get => _moveFailuresLeft;
        init => _moveFailuresLeft = value;
    }

    /// <summary>Number of leading <see cref="MoveDirectory"/> calls that fail with a sharing-violation <see cref="IOException"/>.</summary>
    public int DirectoryMoveFailures
    {
        get => _directoryMoveFailuresLeft;
        init => _directoryMoveFailuresLeft = value;
    }

    /// <summary>When set, a part-file write fails with the platform's disk-full error once this many bytes are written.</summary>
    public long? DiskFullAfterBytes { get; init; }

    public int MoveAttempts => Volatile.Read(ref _moveAttempts);

    public int DirectoryMoveAttempts => Volatile.Read(ref _directoryMoveAttempts);

    public ConcurrentQueue<string> Calls { get; } = new();

    /// <summary>The <see cref="IOException.HResult"/> the runtime uses for "no space left on device" on this platform.</summary>
    public static int DiskFullHResult => OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28;

    public Stream OpenPartForWrite(string partPath, long offset)
    {
        Stream inner = ModelFileOperations.Instance.OpenPartForWrite(partPath, offset);
        return DiskFullAfterBytes is long limit ? new DiskFullStream(inner, limit) : inner;
    }

    public void FlushToDisk(string path)
    {
        Calls.Enqueue("flush:" + Path.GetFileName(path));
        ModelFileOperations.Instance.FlushToDisk(path);
    }

    public void Move(string sourcePath, string destinationPath)
    {
        Interlocked.Increment(ref _moveAttempts);
        Calls.Enqueue("move:" + Path.GetFileName(sourcePath));
        if (Interlocked.Decrement(ref _moveFailuresLeft) >= 0)
        {
            throw new IOException(
                "The process cannot access the file because it is being used by another process.",
                SharingViolationHResult);
        }

        ModelFileOperations.Instance.Move(sourcePath, destinationPath);
    }

    public void MoveDirectory(string sourceDirectory, string destinationDirectory)
    {
        Interlocked.Increment(ref _directoryMoveAttempts);
        Calls.Enqueue("movedir:" + Path.GetFileName(sourceDirectory));
        if (Interlocked.Decrement(ref _directoryMoveFailuresLeft) >= 0)
        {
            throw new IOException(
                "The process cannot access the directory because it is being used by another process.",
                SharingViolationHResult);
        }

        ModelFileOperations.Instance.MoveDirectory(sourceDirectory, destinationDirectory);
    }

    private sealed class DiskFullStream(Stream inner, long limit) : Stream
    {
        private long _written;

        public override bool CanRead => false;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => true;
        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_written + buffer.Length > limit)
            {
                throw new IOException("No space left on device", DiskFullHResult);
            }

            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            _written += buffer.Length;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void SetLength(long value) => inner.SetLength(value);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
