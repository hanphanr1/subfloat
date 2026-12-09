using System.IO;
using System.Runtime.Versioning;
using System.Text;
using System.Windows.Media.Imaging;

namespace SubFloat.App.Tests.UiSmoke;

/// <summary>
/// Encodes an animated looping GIF89a using pure WPF <see cref="GifBitmapEncoder"/> (zero external packages),
/// injecting the standard <c>NETSCAPE2.0</c> infinite-loop application extension and per-frame Graphic Control
/// Extension (GCE) centisecond delays.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class GifAnimationWriter
{
    private static readonly byte[] NetscapeLoopExtension =
    [
        0x21, 0xFF, 0x0B,
        (byte)'N', (byte)'E', (byte)'T', (byte)'S', (byte)'C', (byte)'A', (byte)'P', (byte)'E', (byte)'2', (byte)'.', (byte)'0',
        0x03, 0x01, 0x00, 0x00, 0x00,
    ];

    public static void WriteAnimatedGif(
        string outputPath,
        IReadOnlyList<(BitmapSource Frame, ushort DelayCentiseconds)> frames)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(frames);
        if (frames.Count == 0)
        {
            throw new ArgumentException("At least one frame is required to write an animated GIF.", nameof(frames));
        }

        var encoder = new GifBitmapEncoder();
        foreach ((BitmapSource frame, _) in frames)
        {
            encoder.Frames.Add(BitmapFrame.Create(frame));
        }

        byte[] rawGif;
        using (var ms = new MemoryStream())
        {
            encoder.Save(ms);
            rawGif = ms.ToArray();
        }

        byte[] animatedGif = InjectLoopAndDelays(rawGif, frames);
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        File.WriteAllBytes(outputPath, animatedGif);
    }

    public static bool TryValidateAnimatedGif(string path, out int frameCount, out bool hasLoopExtension)
    {
        frameCount = 0;
        hasLoopExtension = false;
        if (!File.Exists(path))
        {
            return false;
        }

        byte[] bytes = File.ReadAllBytes(path);
        if (bytes.Length < 32)
        {
            return false;
        }

        string header = Encoding.ASCII.GetString(bytes, 0, 6);
        if (header is not ("GIF89a" or "GIF87a"))
        {
            return false;
        }

        hasLoopExtension = bytes.AsSpan().IndexOf("NETSCAPE2.0"u8) >= 0;

        using var ms = new MemoryStream(bytes, writable: false);
        var decoder = new GifBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        frameCount = decoder.Frames.Count;
        return frameCount > 0;
    }

    private static byte[] InjectLoopAndDelays(
        byte[] raw,
        IReadOnlyList<(BitmapSource Frame, ushort DelayCentiseconds)> frames)
    {
        if (raw.Length < 14)
        {
            return raw;
        }

        using var output = new MemoryStream(raw.Length + (frames.Count * 12) + 32);

        // Header (6 bytes: "GIF89a") + Logical Screen Descriptor (7 bytes).
        output.Write("GIF89a"u8);
        output.Write(raw, 6, 7);

        int pos = 13;
        byte lsdPacked = raw[10];
        if ((lsdPacked & 0x80) != 0)
        {
            int gctSize = 3 * (1 << ((lsdPacked & 0x07) + 1));
            if (pos + gctSize <= raw.Length)
            {
                output.Write(raw, pos, gctSize);
                pos += gctSize;
            }
        }

        // Insert NETSCAPE2.0 infinite-loop application extension immediately after header/GCT.
        output.Write(NetscapeLoopExtension);

        int frameIndex = 0;
        bool sawGceForNextImage = false;

        while (pos < raw.Length)
        {
            byte introducer = raw[pos];
            if (introducer == 0x3B)
            {
                output.WriteByte(0x3B);
                break;
            }

            if (introducer == 0x21 && pos + 2 < raw.Length)
            {
                byte label = raw[pos + 1];
                if (label == 0xF9 && pos + 8 <= raw.Length && raw[pos + 2] == 0x04)
                {
                    ushort delay = frames[Math.Min(frameIndex, frames.Count - 1)].DelayCentiseconds;
                    output.WriteByte(0x21);
                    output.WriteByte(0xF9);
                    output.WriteByte(0x04);
                    // Preserve disposal/transparency bits, defaulting to "do not dispose" (0x04) if zero.
                    byte packed = raw[pos + 3];
                    output.WriteByte(packed == 0 ? (byte)0x04 : packed);
                    output.WriteByte((byte)(delay & 0xFF));
                    output.WriteByte((byte)((delay >> 8) & 0xFF));
                    output.WriteByte(raw[pos + 6]);
                    output.WriteByte(0x00);
                    pos += 8;
                    sawGceForNextImage = true;
                    continue;
                }

                // Copy any other extension block verbatim.
                output.WriteByte(0x21);
                output.WriteByte(label);
                pos += 2;
                CopySubBlocks(raw, ref pos, output);
                continue;
            }

            if (introducer == 0x2C && pos + 10 <= raw.Length)
            {
                ushort delay = frames[Math.Min(frameIndex, frames.Count - 1)].DelayCentiseconds;
                if (!sawGceForNextImage)
                {
                    output.WriteByte(0x21);
                    output.WriteByte(0xF9);
                    output.WriteByte(0x04);
                    output.WriteByte(0x04); // Do not dispose (smooth replacement)
                    output.WriteByte((byte)(delay & 0xFF));
                    output.WriteByte((byte)((delay >> 8) & 0xFF));
                    output.WriteByte(0x00);
                    output.WriteByte(0x00);
                }

                sawGceForNextImage = false;
                frameIndex++;

                output.Write(raw, pos, 10);
                byte imgPacked = raw[pos + 9];
                pos += 10;

                if ((imgPacked & 0x80) != 0)
                {
                    int lctSize = 3 * (1 << ((imgPacked & 0x07) + 1));
                    if (pos + lctSize <= raw.Length)
                    {
                        output.Write(raw, pos, lctSize);
                        pos += lctSize;
                    }
                }

                if (pos < raw.Length)
                {
                    // LZW minimum code size byte followed by data sub-blocks.
                    output.WriteByte(raw[pos++]);
                    CopySubBlocks(raw, ref pos, output);
                }

                continue;
            }

            // Fallback: copy remaining bytes safely so malformed input never loops infinitely.
            output.Write(raw, pos, raw.Length - pos);
            break;
        }

        return output.ToArray();
    }

    private static void CopySubBlocks(byte[] raw, ref int pos, MemoryStream output)
    {
        while (pos < raw.Length)
        {
            byte blockLen = raw[pos++];
            output.WriteByte(blockLen);
            if (blockLen == 0)
            {
                break;
            }

            int copyLen = Math.Min(blockLen, raw.Length - pos);
            output.Write(raw, pos, copyLen);
            pos += copyLen;
        }
    }
}
