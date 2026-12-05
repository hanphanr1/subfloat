using System.IO;
using System.Text;

namespace SubFloat.App.Infrastructure.Logging;

/// <summary>
/// Appends lines to <c>subfloat.log</c> and rolls it to <c>subfloat.1.log</c> … when it reaches the size limit, so
/// the logs never take more than <c>maxFiles × maxFileBytes</c> on disk. Each line is flushed (a crash loses nothing
/// written before it). The folder is created on the first write. I/O errors are swallowed: logging never fails the app.
/// </summary>
public sealed class RollingFileLogSink : ILogSink
{
    public const string FileName = "subfloat.log";
    public const long DefaultMaxFileBytes = 1024 * 1024;
    public const int DefaultMaxFiles = 5;

    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly string _directory;
    private readonly long _maxFileBytes;
    private readonly int _maxFiles;
    private readonly Lock _gate = new();
    private StreamWriter? _writer;
    private long _length;
    private bool _disposed;

    public RollingFileLogSink(string directory, long maxFileBytes = DefaultMaxFileBytes, int maxFiles = DefaultMaxFiles)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxFileBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxFiles, 1);
        _directory = directory;
        _maxFileBytes = maxFileBytes;
        _maxFiles = maxFiles;
    }

    public void Write(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        string text = line + Environment.NewLine;
        int bytes = Utf8.GetByteCount(text);

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                StreamWriter writer = _writer ?? Open();
                if (_length > 0 && _length + bytes > _maxFileBytes)
                {
                    Roll();
                    writer = Open();
                }

                writer.Write(text);
                writer.Flush();
                _length += bytes;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Close();
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            Close();
        }
    }

    private string PathOf(int index) =>
        Path.Combine(_directory, index == 0 ? FileName : $"subfloat.{index}.log");

    private StreamWriter Open()
    {
        Directory.CreateDirectory(_directory);
        var stream = new FileStream(PathOf(0), FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096);
        _length = stream.Length;
        _writer = new StreamWriter(stream, Utf8);
        return _writer;
    }

    private void Roll()
    {
        Close();
        File.Delete(PathOf(_maxFiles - 1));
        for (int i = _maxFiles - 2; i >= 1; i--)
        {
            if (File.Exists(PathOf(i)))
            {
                File.Move(PathOf(i), PathOf(i + 1), overwrite: true);
            }
        }

        if (!File.Exists(PathOf(0)))
        {
            // Removed from under the open file (FileShare.Delete): nothing to keep.
            return;
        }

        if (_maxFiles > 1)
        {
            File.Move(PathOf(0), PathOf(1), overwrite: true);
        }
        else
        {
            File.Delete(PathOf(0));
        }
    }

    private void Close()
    {
        try
        {
            _writer?.Dispose();
        }
        catch (IOException)
        {
        }
        finally
        {
            _writer = null;
            _length = 0;
        }
    }
}
