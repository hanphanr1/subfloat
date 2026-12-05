using System.Text;
using SubFloat.Core.History;
using SubFloat.Core.Tests.Settings;
using Xunit;

namespace SubFloat.Core.Tests.History;

/// <summary>MINOR-4 (LC-14 r1): append I/O failures become writer state and never corrupt the next entry.</summary>
public sealed class HistoryWriterFaultTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Append_WriteFailure_MarksWriterFaulted_WithoutThrowing()
    {
        using var dir = new TempDirectory();
        var streams = new List<FaultInjectingStream>();
        HistoryStore store = CreateStore(dir, streams);

        using HistorySessionWriter writer = store.StartSession();
        Assert.True(writer.Append(Entry(0, "Before the fault")));
        Assert.False(writer.IsFaulted);

        streams[0].FailAfterBytes = 7;
        Assert.False(writer.Append(Entry(2, "Torn by disk full")));

        Assert.True(writer.IsFaulted);
        Assert.False(writer.IsRecording);

        long lengthAfterFault = new FileInfo(dir.Combine(writer.Session.Id + ".jsonl")).Length;

        // Further writes are refused as state, not exceptions, and touch nothing on disk.
        HistoryEntry returned = writer.Append(TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(5), "While faulted");
        Assert.Equal("While faulted", returned.SourceText);
        Assert.False(writer.Append(Entry(6, "Still faulted")));
        Assert.False(writer.AppendTranslation("seg", "Faulted patch"));
        writer.Flush();

        Assert.Equal(lengthAfterFault, new FileInfo(dir.Combine(writer.Session.Id + ".jsonl")).Length);
    }

    [Fact]
    public void TryRecover_AfterTornWrite_TerminatesTheLineSoTheNextEntryIsReadable()
    {
        using var dir = new TempDirectory();
        var streams = new List<FaultInjectingStream>();
        HistoryStore store = CreateStore(dir, streams);

        string sessionId;
        using (HistorySessionWriter writer = store.StartSession())
        {
            sessionId = writer.Session.Id;
            Assert.True(writer.Append(Entry(0, "First")));

            streams[0].FailAfterBytes = 11;
            Assert.False(writer.Append(Entry(2, "Torn")));

            Assert.True(writer.TryRecover());
            Assert.False(writer.IsFaulted);
            Assert.True(writer.IsRecording);
            Assert.True(writer.Append(Entry(4, "After recovery")));
        }

        Assert.Equal(["First", "After recovery"], store.ReadEntries(sessionId).Select(e => e.SourceText));

        // The torn fragment sits on its own line instead of swallowing the next entry.
        string[] lines = File.ReadAllText(dir.Combine(sessionId + ".jsonl"), Encoding.UTF8).Split('\n');
        Assert.Contains(lines, line => line.Length == 11);
    }

    [Fact]
    public void TryRecover_WhenSessionFileWasDeleted_StaysFaultedAndNeverRecreatesTheFile()
    {
        using var dir = new TempDirectory();
        var streams = new List<FaultInjectingStream>();
        HistoryStore store = CreateStore(dir, streams);

        using HistorySessionWriter writer = store.StartSession();
        string path = dir.Combine(writer.Session.Id + ".jsonl");
        streams[0].FailAfterBytes = 0;
        Assert.False(writer.Append(Entry(0, "Lost")));

        File.Delete(path);

        Assert.False(writer.TryRecover());
        Assert.True(writer.IsFaulted);
        Assert.False(File.Exists(path));
        Assert.False(writer.Append(Entry(1, "Still lost")));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void TryRecover_WhileDiskStillFails_StaysFaulted_ThenSucceedsLater()
    {
        using var dir = new TempDirectory();
        var streams = new List<FaultInjectingStream>();
        bool diskBroken = false;
        var store = new HistoryStore(dir.Path, new ManualTimeProvider())
        {
            WriterStreamWrapper = inner =>
            {
                var stream = new FaultInjectingStream(inner) { FailAfterBytes = diskBroken ? 0 : null };
                streams.Add(stream);
                return stream;
            },
        };

        string sessionId;
        using (HistorySessionWriter writer = store.StartSession())
        {
            sessionId = writer.Session.Id;
            diskBroken = true;
            streams[0].FailAfterBytes = 3;
            Assert.False(writer.Append(Entry(0, "Fails")));

            Assert.False(writer.TryRecover());
            Assert.True(writer.IsFaulted);

            diskBroken = false;
            Assert.True(writer.TryRecover());
            Assert.True(writer.Append(Entry(2, "Recovered")));
        }

        Assert.Equal(["Recovered"], store.ReadEntries(sessionId).Select(e => e.SourceText));
    }

    [Fact]
    public void Flush_Failure_MarksWriterFaulted_WithoutThrowing()
    {
        using var dir = new TempDirectory();
        var streams = new List<FaultInjectingStream>();
        HistoryStore store = CreateStore(dir, streams);

        using HistorySessionWriter writer = store.StartSession();
        streams[0].FailFlush = true;

        writer.Flush();

        Assert.True(writer.IsFaulted);
        Assert.False(writer.IsRecording);
    }

    [Fact]
    public void TryRecover_OnHealthyOrDisabledWriter_WritesNothing()
    {
        using var dir = new TempDirectory();
        var store = new HistoryStore(dir.Path, new ManualTimeProvider());

        using (HistorySessionWriter healthy = store.StartSession())
        {
            string path = dir.Combine(healthy.Session.Id + ".jsonl");
            long before = new FileInfo(path).Length;
            Assert.True(healthy.TryRecover());
            Assert.Equal(before, new FileInfo(path).Length);
        }

        using var root = new TempDirectory();
        var disabledStore = new HistoryStore(root.Combine("off"), new ManualTimeProvider(), enabled: false);
        using HistorySessionWriter disabled = disabledStore.StartSession();
        Assert.False(disabled.TryRecover());
        Assert.False(disabled.IsFaulted);
        Assert.False(Directory.Exists(root.Combine("off")));
    }

    [Fact]
    public void Dispose_AfterFault_IsSafe()
    {
        using var dir = new TempDirectory();
        var streams = new List<FaultInjectingStream>();
        HistoryStore store = CreateStore(dir, streams);

        HistorySessionWriter writer = store.StartSession();
        streams[0].FailAfterBytes = 1;
        streams[0].FailDispose = true;
        Assert.False(writer.Append(Entry(0, "Fails")));

        writer.Dispose();
        writer.Dispose();
        Assert.Throws<ObjectDisposedException>(() => writer.TryRecover());
        Assert.Equal(1, store.DeleteAll());
    }

    private static HistoryStore CreateStore(TempDirectory dir, List<FaultInjectingStream> streams) =>
        new(dir.Path, new ManualTimeProvider())
        {
            WriterStreamWrapper = inner =>
            {
                var stream = new FaultInjectingStream(inner);
                streams.Add(stream);
                return stream;
            },
        };

    private static HistoryEntry Entry(double startSeconds, string text) =>
        new(TimeSpan.FromSeconds(startSeconds), TimeSpan.FromSeconds(startSeconds + 1), BaseTime, text);

    /// <summary>Passes writes through until told to fail, then writes a prefix (a torn line) and throws like ENOSPC.</summary>
    private sealed class FaultInjectingStream(Stream inner) : Stream
    {
        public int? FailAfterBytes { get; set; }

        public bool FailFlush { get; set; }

        public bool FailDispose { get; set; }

        public override bool CanRead => false;

        public override bool CanSeek => inner.CanSeek;

        public override bool CanWrite => true;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (FailAfterBytes is int limit)
            {
                inner.Write(buffer[..Math.Min(limit, buffer.Length)]);
                inner.Flush();
                throw new IOException("No space left on device.");
            }

            inner.Write(buffer);
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Flush()
        {
            if (FailFlush)
            {
                throw new IOException("Device removed.");
            }

            inner.Flush();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void SetLength(long value) => inner.SetLength(value);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                if (FailDispose)
                {
                    throw new IOException("Close failed.");
                }
            }

            base.Dispose(disposing);
        }
    }
}
