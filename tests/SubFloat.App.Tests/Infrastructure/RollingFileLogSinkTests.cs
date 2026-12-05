using System.IO;
using SubFloat.App.Infrastructure.Logging;
using Xunit;

namespace SubFloat.App.Tests.Infrastructure;

public sealed class RollingFileLogSinkTests : IDisposable
{
    private readonly TestTempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string LogDir => _temp.Combine("logs");

    [Fact]
    public void The_folder_is_created_on_the_first_write_not_before()
    {
        using var sink = new RollingFileLogSink(LogDir, maxFileBytes: 1024, maxFiles: 3);
        Assert.False(Directory.Exists(LogDir));

        sink.Write("first line");

        Assert.Equal(["first line"], File.ReadAllLines(Path.Combine(LogDir, RollingFileLogSink.FileName)));
    }

    [Fact]
    public void Lines_are_readable_while_the_sink_is_open()
    {
        using var sink = new RollingFileLogSink(LogDir, maxFileBytes: 1024, maxFiles: 3);
        sink.Write("a");
        sink.Write("b");

        using var stream = new FileStream(
            Path.Combine(LogDir, RollingFileLogSink.FileName), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);

        Assert.Equal("a\nb\n", reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal));
    }

    [Fact]
    public void Files_roll_over_at_the_size_limit_and_the_total_stays_bounded()
    {
        using (var sink = new RollingFileLogSink(LogDir, maxFileBytes: 100, maxFiles: 3))
        {
            for (int i = 0; i < 100; i++)
            {
                sink.Write($"line {i:D3} " + new string('x', 20));
            }
        }

        string[] files = Directory.GetFiles(LogDir);
        Assert.Equal(3, files.Length);
        Assert.All(files, f => Assert.True(new FileInfo(f).Length <= 100 + 64, f));
        // The newest line is in the current file.
        Assert.Contains("line 099", File.ReadAllText(Path.Combine(LogDir, RollingFileLogSink.FileName)), StringComparison.Ordinal);
    }

    [Fact]
    public void Writing_after_dispose_is_ignored()
    {
        var sink = new RollingFileLogSink(LogDir, maxFileBytes: 1024, maxFiles: 2);
        sink.Write("kept");
        sink.Dispose();

        sink.Write("dropped");

        Assert.Equal(["kept"], File.ReadAllLines(Path.Combine(LogDir, RollingFileLogSink.FileName)));
    }

    [Fact]
    public void An_unwritable_folder_does_not_throw()
    {
        string blocker = _temp.Combine("blocker");
        File.WriteAllText(blocker, "a file where the folder should be");
        using var sink = new RollingFileLogSink(Path.Combine(blocker, "logs"), maxFileBytes: 1024, maxFiles: 2);

        sink.Write("nowhere to go");
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(1024, 0)]
    public void Limits_must_be_positive(int bytes, int files) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new RollingFileLogSink(LogDir, bytes, files));
}
