using System.IO;

namespace SubFloat.App.Features.About;

public interface IThirdPartyNoticesProvider
{
    NoticesLoadResult Load();
}

/// <summary>
/// Loads <c>THIRD_PARTY_NOTICES.md</c> lazily on demand from the application base directory
/// (optionally checking ancestor directories during local development runs).
/// </summary>
public sealed class FileThirdPartyNoticesProvider(string baseDirectory, bool searchParentDirectories = true)
    : IThirdPartyNoticesProvider
{
    public const string NoticesFileName = "THIRD_PARTY_NOTICES.md";

    private readonly string _baseDirectory = string.IsNullOrWhiteSpace(baseDirectory)
        ? AppContext.BaseDirectory
        : baseDirectory;

    private readonly bool _searchParentDirectories = searchParentDirectories;

    public NoticesLoadResult Load()
    {
        string? resolvedPath = ResolveNoticesPath();
        if (resolvedPath is null)
        {
            return NoticesLoadResult.Missing();
        }

        try
        {
            using FileStream stream = new(resolvedPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > ThirdPartyNoticesParser.MaxNoticesBytes)
            {
                return NoticesLoadResult.Error($"File exceeds the {ThirdPartyNoticesParser.MaxNoticesBytes} byte limit.");
            }

            ThirdPartyNoticesDocument document = ThirdPartyNoticesParser.ParseStream(stream);
            return NoticesLoadResult.Loaded(document, resolvedPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return NoticesLoadResult.Error(ex.Message);
        }
    }

    private string? ResolveNoticesPath()
    {
        string direct = Path.Combine(_baseDirectory, NoticesFileName);
        if (File.Exists(direct))
        {
            return direct;
        }

        if (!_searchParentDirectories)
        {
            return null;
        }

        string? current = _baseDirectory;
        for (int depth = 0; depth < 6 && !string.IsNullOrEmpty(current); depth++)
        {
            string? parent = Directory.GetParent(current)?.FullName;
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
            {
                break;
            }

            string candidate = Path.Combine(parent, NoticesFileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = parent;
        }

        return null;
    }
}
