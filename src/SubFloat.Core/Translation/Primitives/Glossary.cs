using SubFloat.Core.Settings;

namespace SubFloat.Core.Translation.Primitives;

/// <summary>A single normalised source-to-target glossary pair.</summary>
public sealed record GlossaryTerm(string Source, string Target);

/// <summary>Reports a glossary term that matched input text along with its match count.</summary>
public sealed record GlossaryMatch(GlossaryTerm Term, int Count);

/// <summary>Result of applying a <see cref="Glossary"/> to text.</summary>
public sealed record GlossaryApplyResult(string Text, IReadOnlyList<GlossaryMatch> Matches)
{
    public bool HasMatches => Matches.Count > 0;
}

/// <summary>
/// Immutable, case-insensitive glossary with deterministic SHA-256 hashing and fast bounded matching.
/// Bounded to at most <see cref="MaxEntries"/> distinct entries and <see cref="MaxTermLength"/> UTF-16 code units per term.
/// </summary>
public sealed class Glossary
{
    /// <summary>Hard upper bound on retained distinct glossary entries to bound memory and matching work.</summary>
    public const int MaxEntries = 1_024;

    /// <summary>Hard upper bound on the character length of any single glossary source or target term.</summary>
    public const int MaxTermLength = 256;

    public static Glossary Empty { get; } = new();

    private Glossary()
    {
    }

    public IReadOnlyList<GlossaryTerm> Entries => throw new NotImplementedException();

    public int Count => throw new NotImplementedException();

    public bool IsEmpty => throw new NotImplementedException();

    /// <summary>Deterministic 64-character lowercase SHA-256 hex digest over canonical entries.</summary>
    public string Hash => throw new NotImplementedException();

    public static Glossary Create(IEnumerable<GlossaryTerm>? terms) => throw new NotImplementedException();

    public static Glossary Create(IEnumerable<GlossaryEntry>? entries) => throw new NotImplementedException();

    public GlossaryApplyResult Apply(string? text) => throw new NotImplementedException();

    public IReadOnlyList<GlossaryMatch> FindMatches(string? text) => throw new NotImplementedException();
}
