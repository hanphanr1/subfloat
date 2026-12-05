using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace SubFloat.App.Design;

/// <summary>
/// Lightweight, zero-dependency OpenType/TrueType <c>cmap</c> (Format 4 + Format 12) and <c>name</c> table reader.
/// Verifies glyph coverage deterministically on both Linux and Windows without GDI or WPF dispatcher dependencies.
/// </summary>
public static class OpenTypeFontInspector
{
    /// <summary>
    /// All 134 precomposed Vietnamese letters with tone marks and diacritics (67 lowercase + 67 uppercase):
    /// a/ă/â, đ, e/ê, i, o/ô/ơ, u/ư, y with all 5 tones (sắc, huyền, hỏi, ngã, nặng).
    /// </summary>
    public const string VietnamesePrecomposedLetters =
        "áàảãạăắằẳẵặâấầẩẫậđéèẻẽẹêếềểễệíìỉĩịóòỏõọôốồổỗộơớờởỡợúùủũụưứừửữựýỳỷỹỵ" +
        "ÁÀẢÃẠĂẮẰẲẴẶÂẤẦẨẪẬĐÉÈẺẼẸÊẾỀỂỄỆÍÌỈĨỊÓÒỎÕỌÔỐỒỔỖỘƠỚỜỞỠỢÚÙỦŨỤƯỨỪỬỮỰÝỲỶỸỴ";

    public const string AsciiLetters = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";

    public const string JapaneseSample = "字幕を表示しています";
    public const string KoreanSample = "실시간 자막을 표시합니다";
    public const string ChineseSample = "正在显示实时字幕";

    /// <summary>Reads the set of Unicode code points mapped to non-zero glyph indices in a TTF/OTF file.</summary>
    public static HashSet<int> ReadSupportedCodePoints(string fontPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fontPath);
        byte[] data = File.ReadAllBytes(fontPath);
        return ReadSupportedCodePoints(data);
    }

    public static HashSet<int> ReadSupportedCodePoints(ReadOnlySpan<byte> data)
    {
        if (!TryFindTable(data, "cmap"u8, out int tableOffset, out int tableLength))
        {
            throw new InvalidDataException("Font does not contain a cmap table.");
        }

        ReadOnlySpan<byte> cmap = data.Slice(tableOffset, tableLength);
        if (cmap.Length < 4)
        {
            throw new InvalidDataException("Truncated cmap header.");
        }

        ushort numTables = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(2, 2));
        if (cmap.Length < 4 + (numTables * 8))
        {
            throw new InvalidDataException("Truncated cmap encoding records.");
        }

        int bestOffset = -1;
        int bestPriority = -1;

        for (int i = 0; i < numTables; i++)
        {
            int recordOffset = 4 + (i * 8);
            ushort platformId = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(recordOffset, 2));
            ushort encodingId = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(recordOffset + 2, 2));
            uint subtableOffset = BinaryPrimitives.ReadUInt32BigEndian(cmap.Slice(recordOffset + 4, 4));
            if (subtableOffset >= (uint)cmap.Length - 2)
            {
                continue;
            }

            int priority = (platformId, encodingId) switch
            {
                (3, 10) => 4, // Windows UCS-4 (Format 12)
                (0, 4) => 3,  // Unicode full repertoire
                (3, 1) => 2,  // Windows Unicode BMP (Format 4)
                (0, 3) => 1,  // Unicode BMP
                _ => -1,
            };

            if (priority > bestPriority)
            {
                bestPriority = priority;
                bestOffset = (int)subtableOffset;
            }
        }

        if (bestOffset < 0)
        {
            throw new InvalidDataException("Font does not contain a Unicode cmap subtable.");
        }

        ReadOnlySpan<byte> subtable = cmap.Slice(bestOffset);
        ushort format = BinaryPrimitives.ReadUInt16BigEndian(subtable.Slice(0, 2));
        var codePoints = new HashSet<int>();

        if (format == 12)
        {
            ReadFormat12(subtable, codePoints);
        }
        else if (format == 4)
        {
            ReadFormat4(subtable, codePoints);
        }
        else
        {
            throw new InvalidDataException($"Unsupported Unicode cmap format {format}.");
        }

        return codePoints;
    }

    /// <summary>Reads the font family name (prefers typographic family ID 16, falling back to ID 1).</summary>
    public static string? ReadFontFamilyName(string fontPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fontPath);
        return ReadFontFamilyName(File.ReadAllBytes(fontPath));
    }

    public static string? ReadFontFamilyName(ReadOnlySpan<byte> data)
    {
        if (!TryFindTable(data, "name"u8, out int tableOffset, out int tableLength))
        {
            return null;
        }

        ReadOnlySpan<byte> nameTable = data.Slice(tableOffset, tableLength);
        if (nameTable.Length < 6)
        {
            return null;
        }

        ushort count = BinaryPrimitives.ReadUInt16BigEndian(nameTable.Slice(2, 2));
        ushort stringOffset = BinaryPrimitives.ReadUInt16BigEndian(nameTable.Slice(4, 2));
        if (stringOffset >= nameTable.Length || nameTable.Length < 6 + (count * 12))
        {
            return null;
        }

        string? preferredFamily = null;
        string? legacyFamily = null;

        for (int i = 0; i < count; i++)
        {
            int rec = 6 + (i * 12);
            ushort platformId = BinaryPrimitives.ReadUInt16BigEndian(nameTable.Slice(rec, 2));
            ushort encodingId = BinaryPrimitives.ReadUInt16BigEndian(nameTable.Slice(rec + 2, 2));
            ushort nameId = BinaryPrimitives.ReadUInt16BigEndian(nameTable.Slice(rec + 6, 2));
            ushort length = BinaryPrimitives.ReadUInt16BigEndian(nameTable.Slice(rec + 8, 2));
            ushort offset = BinaryPrimitives.ReadUInt16BigEndian(nameTable.Slice(rec + 10, 2));

            if (nameId is not (1 or 16))
            {
                continue;
            }

            if (stringOffset + offset + length > nameTable.Length)
            {
                continue;
            }

            ReadOnlySpan<byte> strBytes = nameTable.Slice(stringOffset + offset, length);
            string? decoded = (platformId, encodingId) switch
            {
                (3, 1) or (0, _) => Encoding.BigEndianUnicode.GetString(strBytes),
                (1, 0) => Encoding.Latin1.GetString(strBytes),
                _ => null,
            };

            if (string.IsNullOrWhiteSpace(decoded))
            {
                continue;
            }

            if (nameId == 16 && preferredFamily is null)
            {
                preferredFamily = decoded;
            }
            else if (nameId == 1 && legacyFamily is null)
            {
                legacyFamily = decoded;
            }
        }

        return preferredFamily ?? legacyFamily;
    }

    public static IReadOnlyList<char> FindMissingCharacters(HashSet<int> supportedCodePoints, string requiredCharacters)
    {
        ArgumentNullException.ThrowIfNull(supportedCodePoints);
        ArgumentNullException.ThrowIfNull(requiredCharacters);

        List<char> missing = [];
        foreach (char ch in requiredCharacters)
        {
            if (!supportedCodePoints.Contains(ch))
            {
                missing.Add(ch);
            }
        }

        return missing;
    }

    private static bool TryFindTable(ReadOnlySpan<byte> data, ReadOnlySpan<byte> tag, out int offset, out int length)
    {
        offset = 0;
        length = 0;
        if (data.Length < 12)
        {
            return false;
        }

        ushort numTables = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(4, 2));
        if (data.Length < 12 + (numTables * 16))
        {
            return false;
        }

        for (int i = 0; i < numTables; i++)
        {
            int entry = 12 + (i * 16);
            if (data.Slice(entry, 4).SequenceEqual(tag))
            {
                uint tableOffset = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(entry + 8, 4));
                uint tableLength = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(entry + 12, 4));
                if (tableOffset + tableLength > (uint)data.Length)
                {
                    return false;
                }

                offset = (int)tableOffset;
                length = (int)tableLength;
                return true;
            }
        }

        return false;
    }

    private static void ReadFormat12(ReadOnlySpan<byte> subtable, HashSet<int> codePoints)
    {
        if (subtable.Length < 16)
        {
            throw new InvalidDataException("Truncated cmap format 12 subtable.");
        }

        uint numGroups = BinaryPrimitives.ReadUInt32BigEndian(subtable.Slice(12, 4));
        if ((ulong)subtable.Length < 16UL + (numGroups * 12UL))
        {
            throw new InvalidDataException("Truncated cmap format 12 groups.");
        }

        for (uint i = 0; i < numGroups; i++)
        {
            int pos = 16 + ((int)i * 12);
            uint start = BinaryPrimitives.ReadUInt32BigEndian(subtable.Slice(pos, 4));
            uint end = BinaryPrimitives.ReadUInt32BigEndian(subtable.Slice(pos + 4, 4));
            uint startGlyph = BinaryPrimitives.ReadUInt32BigEndian(subtable.Slice(pos + 8, 4));

            for (uint cp = start; cp <= end && cp <= 0x10FFFF; cp++)
            {
                uint glyph = startGlyph + (cp - start);
                if (glyph != 0)
                {
                    codePoints.Add((int)cp);
                }
            }
        }
    }

    private static void ReadFormat4(ReadOnlySpan<byte> subtable, HashSet<int> codePoints)
    {
        if (subtable.Length < 14)
        {
            throw new InvalidDataException("Truncated cmap format 4 subtable.");
        }

        ushort segCountX2 = BinaryPrimitives.ReadUInt16BigEndian(subtable.Slice(6, 2));
        int segCount = segCountX2 / 2;
        int endCodeBase = 14;
        int startCodeBase = endCodeBase + segCountX2 + 2;
        int idDeltaBase = startCodeBase + segCountX2;
        int idRangeOffsetBase = idDeltaBase + segCountX2;

        if (subtable.Length < idRangeOffsetBase + segCountX2)
        {
            throw new InvalidDataException("Truncated cmap format 4 segment arrays.");
        }

        for (int s = 0; s < segCount; s++)
        {
            int idx = s * 2;
            ushort endCode = BinaryPrimitives.ReadUInt16BigEndian(subtable.Slice(endCodeBase + idx, 2));
            ushort startCode = BinaryPrimitives.ReadUInt16BigEndian(subtable.Slice(startCodeBase + idx, 2));
            short idDelta = BinaryPrimitives.ReadInt16BigEndian(subtable.Slice(idDeltaBase + idx, 2));
            ushort idRangeOffset = BinaryPrimitives.ReadUInt16BigEndian(subtable.Slice(idRangeOffsetBase + idx, 2));

            if (startCode == 0xFFFF && endCode == 0xFFFF)
            {
                break;
            }

            for (int cp = startCode; cp <= endCode; cp++)
            {
                int glyphId;
                if (idRangeOffset == 0)
                {
                    glyphId = (cp + idDelta) & 0xFFFF;
                }
                else
                {
                    int glyphOffset = idRangeOffsetBase + idx + idRangeOffset + ((cp - startCode) * 2);
                    if (glyphOffset + 2 > subtable.Length)
                    {
                        continue;
                    }

                    ushort rawGlyph = BinaryPrimitives.ReadUInt16BigEndian(subtable.Slice(glyphOffset, 2));
                    glyphId = rawGlyph == 0 ? 0 : (rawGlyph + idDelta) & 0xFFFF;
                }

                if (glyphId != 0)
                {
                    codePoints.Add(cp);
                }
            }
        }
    }
}
