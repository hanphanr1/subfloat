using System.Text;

namespace SubFloat.Core.Settings;

/// <summary>Decodes exactly the inspected file length, with fixed-size buffers for bytes and characters.</summary>
internal sealed class SettingsTextReader(FileStream stream, Encoding encoding, long length) : TextReader
{
    private const int BufferSize = 8192;

    private readonly Decoder _decoder = encoding.GetDecoder();
    private readonly byte[] _bytes = new byte[BufferSize];
    private readonly char[] _chars = new char[encoding.GetMaxCharCount(BufferSize)];
    private long _remaining = length;
    private int _position;
    private int _count;

    public ReadOnlySpan<char> ReadChunk()
    {
        if (!EnsureChars())
        {
            return [];
        }

        ReadOnlySpan<char> chunk = _chars.AsSpan(_position, _count - _position);
        _position = _count;
        return chunk;
    }

    public override int Peek() => EnsureChars() ? _chars[_position] : -1;

    public override int Read() => EnsureChars() ? _chars[_position++] : -1;

    private bool EnsureChars()
    {
        while (_position == _count && _remaining > 0)
        {
            Span<byte> block = _bytes.AsSpan(0, (int)Math.Min(_remaining, _bytes.Length));
            stream.ReadExactly(block);
            _remaining -= block.Length;
            if (_remaining == 0)
            {
                RequireEndOfFile(stream);
            }

            _count = _decoder.GetChars(block, _chars, flush: _remaining == 0);
            _position = 0;
        }

        return _position < _count;
    }

    public static void RequireEndOfFile(FileStream stream)
    {
        if (stream.ReadByte() != -1)
        {
            throw new IOException("Settings file changed while it was being read.");
        }
    }
}
