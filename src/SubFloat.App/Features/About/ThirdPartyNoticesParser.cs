using System.IO;
using System.Text;

namespace SubFloat.App.Features.About;

/// <summary>
/// Bounded, zero-regex-backtracking Markdown parser for <c>THIRD_PARTY_NOTICES.md</c>.
/// Reads at most <see cref="MaxNoticesBytes"/> so idle and active RAM stay tightly bounded (RULES-LIGHT).
/// </summary>
public static class ThirdPartyNoticesParser
{
    /// <summary>Maximum allowed size of <c>THIRD_PARTY_NOTICES.md</c> (512 KiB).</summary>
    public const int MaxNoticesBytes = 512 * 1024;

    public static ThirdPartyNoticesDocument ParseStream(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        using var buffer = new MemoryStream();
        byte[] chunk = new byte[4096];
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            if (buffer.Length + read > MaxNoticesBytes)
            {
                throw new InvalidDataException($"Notices file exceeds the {MaxNoticesBytes} byte limit.");
            }

            buffer.Write(chunk, 0, read);
        }

        string text = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        return Parse(text);
    }

    public static ThirdPartyNoticesDocument Parse(string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        if (Encoding.UTF8.GetByteCount(markdown) > MaxNoticesBytes)
        {
            throw new InvalidDataException($"Notices text exceeds the {MaxNoticesBytes} byte limit.");
        }

        var packages = new List<ThirdPartyNoticeEntry>();
        var toolingPackages = new List<ThirdPartyNoticeEntry>();
        var nativeLibs = new List<ThirdPartyNoticeEntry>();
        var fonts = new List<ThirdPartyNoticeEntry>();
        var datasets = new List<ThirdPartyNoticeEntry>();

        NoticeCategory? currentCategory = null;
        int fullLicenceStartIndex = -1;
        int position = 0;

        while (position < markdown.Length)
        {
            int lineEnd = markdown.IndexOf('\n', position);
            int nextPosition = lineEnd < 0 ? markdown.Length : lineEnd + 1;
            int trimmedEnd = lineEnd < 0 ? markdown.Length : lineEnd;
            if (trimmedEnd > position && markdown[trimmedEnd - 1] == '\r')
            {
                trimmedEnd--;
            }

            ReadOnlySpan<char> line = markdown.AsSpan(position, trimmedEnd - position).Trim();

            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                ReadOnlySpan<char> heading = line[3..].Trim();
                if (heading.Contains("Full licence", StringComparison.OrdinalIgnoreCase)
                    || heading.Contains("Full license", StringComparison.OrdinalIgnoreCase))
                {
                    fullLicenceStartIndex = position;
                    break;
                }

                currentCategory = ClassifySection(heading);
            }
            else if (currentCategory is NoticeCategory category && line.StartsWith('|'))
            {
                if (TryParseTableRow(line, category, out ThirdPartyNoticeEntry? entry) && entry is not null)
                {
                    switch (category)
                    {
                        case NoticeCategory.Package:
                            packages.Add(entry);
                            break;
                        case NoticeCategory.ToolingPackage:
                            toolingPackages.Add(entry);
                            break;
                        case NoticeCategory.NativeLibrary:
                            nativeLibs.Add(entry);
                            break;
                        case NoticeCategory.Font:
                            fonts.Add(entry);
                            break;
                        case NoticeCategory.Dataset:
                            datasets.Add(entry);
                            break;
                    }
                }
            }

            position = nextPosition;
        }

        string fullLicences = fullLicenceStartIndex >= 0
            ? markdown[fullLicenceStartIndex..].Trim()
            : string.Empty;

        return new ThirdPartyNoticesDocument(
            Packages: packages,
            ToolingPackages: toolingPackages,
            NativeLibraries: nativeLibs,
            Fonts: fonts,
            Datasets: datasets,
            FullLicenceTexts: fullLicences,
            RawText: markdown);
    }

    private static NoticeCategory? ClassifySection(ReadOnlySpan<char> heading)
    {
        if (heading.Contains("Test and tooling", StringComparison.OrdinalIgnoreCase))
        {
            return NoticeCategory.ToolingPackage;
        }

        if (heading.Contains("NuGet", StringComparison.OrdinalIgnoreCase)
            || heading.Contains("Package", StringComparison.OrdinalIgnoreCase))
        {
            return NoticeCategory.Package;
        }

        if (heading.Contains("Native library", StringComparison.OrdinalIgnoreCase))
        {
            return NoticeCategory.NativeLibrary;
        }

        if (heading.Contains("Bundled font", StringComparison.OrdinalIgnoreCase)
            || heading.Contains("Font", StringComparison.OrdinalIgnoreCase))
        {
            return NoticeCategory.Font;
        }

        if (heading.Contains("Voice dataset", StringComparison.OrdinalIgnoreCase)
            || heading.Contains("Dataset", StringComparison.OrdinalIgnoreCase))
        {
            return NoticeCategory.Dataset;
        }

        if (heading.Contains("Model", StringComparison.OrdinalIgnoreCase))
        {
            return NoticeCategory.Model;
        }

        return null;
    }

    private static bool TryParseTableRow(ReadOnlySpan<char> line, NoticeCategory category, out ThirdPartyNoticeEntry? entry)
    {
        entry = null;

        // Parse at most 5 pipe-delimited columns (Name, Version, Licence, Attribution, Source)
        // so pathological lines with thousands of pipes stay O(1) in allocations.
        const int MaxColumns = 5;
        var cells = new List<string>(MaxColumns);
        int start = 0;
        if (line.Length > 0 && line[0] == '|')
        {
            start = 1;
        }

        int end = line.Length;
        if (end > start && line[end - 1] == '|')
        {
            end--;
        }

        int index = start;
        while (index <= end && cells.Count < MaxColumns)
        {
            int pipe = line[index..end].IndexOf('|');
            ReadOnlySpan<char> cell = pipe < 0
                ? line[index..end]
                : line.Slice(index, pipe);
            cells.Add(cell.Trim().ToString());
            if (pipe < 0)
            {
                break;
            }

            index += pipe + 1;
        }

        if (cells.Count < 4)
        {
            return false;
        }

        string rawName = cells[0];
        string version = CleanCell(cells[1]);
        string licence = CleanCell(cells[2]);
        string attribution = CleanCell(cells[3]);
        string? url = cells.Count >= 5 ? CleanUrl(cells[4]) : null;

        if (IsHeaderOrSeparator(rawName, licence))
        {
            return false;
        }

        (string name, string? inlineUrl) = UnwrapLinkOrCode(rawName);
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(licence))
        {
            return false;
        }

        entry = new ThirdPartyNoticeEntry(
            Name: name,
            Version: version,
            Licence: licence,
            Attribution: attribution,
            Url: url ?? inlineUrl,
            Category: category);
        return true;
    }

    private static bool IsHeaderOrSeparator(string col1, string col3)
    {
        if (string.IsNullOrWhiteSpace(col1) || string.IsNullOrWhiteSpace(col3))
        {
            return true;
        }

        if (col1.StartsWith("---", StringComparison.Ordinal) || col1.StartsWith(":---", StringComparison.Ordinal))
        {
            return true;
        }

        return col1.Equals("Package", StringComparison.OrdinalIgnoreCase)
            || col1.Equals("Project", StringComparison.OrdinalIgnoreCase)
            || col1.Equals("Font", StringComparison.OrdinalIgnoreCase)
            || col1.Equals("Model", StringComparison.OrdinalIgnoreCase)
            || col1.Equals("Pack", StringComparison.OrdinalIgnoreCase)
            || col1.Equals("Dataset", StringComparison.OrdinalIgnoreCase)
            || col3.Equals("Licence", StringComparison.OrdinalIgnoreCase)
            || col3.Equals("License", StringComparison.OrdinalIgnoreCase);
    }

    private static (string Name, string? Url) UnwrapLinkOrCode(string raw)
    {
        string trimmed = raw.Trim();
        if (trimmed.StartsWith('['))
        {
            int closeBracket = trimmed.IndexOf("](", StringComparison.Ordinal);
            if (closeBracket > 1)
            {
                int closeParen = trimmed.IndexOf(')', closeBracket + 2);
                if (closeParen > closeBracket + 2)
                {
                    string label = trimmed[1..closeBracket].Trim('`', ' ');
                    string link = trimmed[(closeBracket + 2)..closeParen].Trim();
                    string suffix = closeParen + 1 < trimmed.Length ? trimmed[(closeParen + 1)..].Trim() : string.Empty;
                    string fullName = string.IsNullOrEmpty(suffix) ? label : $"{label} {suffix}";
                    return (fullName, CleanUrl(link));
                }
            }
        }

        return (trimmed.Trim('`', ' '), null);
    }

    private static string CleanCell(string raw) => raw.Trim().Trim('`').Trim();

    private static string? CleanUrl(string raw)
    {
        string trimmed = raw.Trim().Trim('<', '>', '`');
        return Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri)
            && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            ? uri.AbsoluteUri
            : null;
    }
}
