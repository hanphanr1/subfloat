using System.Text;

namespace SubFloat.Core.Text;

/// <summary>Represents a single tokenised text unit (word or character) with comparison keys and display width.</summary>
public readonly record struct TextUnit(
    string Text,
    string NormalizedKey,
    string DiacriticFoldedKey,
    int StartIndex,
    int Length,
    int CellWidth);

/// <summary>Unicode NFC normalisation, language-aware tokenisation, East Asian cell widths, and diacritic-insensitive comparison.</summary>
public static class TextUnits
{
    public static string NormalizeNfc(string? text) => text ?? string.Empty;

    public static bool IsCharacterLanguage(string? language) => false;

    public static IReadOnlyList<TextUnit> Tokenize(string? text, string? language = null)
        => Array.Empty<TextUnit>();

    public static int GetCellWidth(Rune rune) => 1;

    public static int GetCellWidth(string? text) => 0;

    public static string FoldDiacritics(string? text) => text ?? string.Empty;

    public static bool EqualsDiacriticInsensitive(string? left, string? right) => false;

    public static bool AreEquivalent(TextUnit left, TextUnit right, bool ignoreDiacritics = false) => false;

    public static string JoinUnits(IReadOnlyList<TextUnit> units, string? language = null) => string.Empty;
}
