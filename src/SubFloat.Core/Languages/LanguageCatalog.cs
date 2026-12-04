using System;
using System.Collections.Generic;
using System.Linq;

namespace SubFloat.Core.Languages;

/// <summary>
/// Catalog of supported source and target languages.
/// </summary>
public static class LanguageCatalog
{
    public const string DefaultTargetCode = "vi";

    private static readonly LanguageInfo[] AllLanguages =
    {
        new("auto", "Tự động", "Tự động", "Auto-detect", null, IsSourceOnly: true),
        new("vi", "Tiếng Việt", "Tiếng Việt", "Vietnamese", "vi"),
        new("en", "English", "Tiếng Anh", "English", "en"),
        new("ja", "日本語", "Tiếng Nhật", "Japanese", "ja"),
        new("ko", "한국어", "Tiếng Hàn", "Korean", "ko"),
        new("zh", "中文", "Tiếng Trung", "Chinese", "zh"),
    };

    public static IReadOnlyList<LanguageInfo> SourceLanguages { get; } = AllLanguages;

    public static IReadOnlyList<LanguageInfo> TargetLanguages { get; } =
        AllLanguages.Where(l => !l.IsSourceOnly).ToArray();

    public static LanguageInfo? FindByCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        return AllLanguages.FirstOrDefault(
            l => string.Equals(l.Code, code, StringComparison.OrdinalIgnoreCase));
    }
}
