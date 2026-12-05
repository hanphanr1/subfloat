namespace SubFloat.Core.Translation.Primitives;

/// <summary>
/// Token and section bounds for <see cref="PromptBuilder"/>.
/// Defaults target a 1,024-token local model context window while reserving room for generation.
/// </summary>
public sealed record PromptBudgetOptions
{
    public const int MinPromptTokens = 128;
    public const int MaxAllowedPromptTokens = 4_096;
    public const int DefaultMaxPromptTokens = 512;
    public const int DefaultMaxContextFinals = 2;
    public const int MaxAllowedContextFinals = 4;
    public const int DefaultMaxGlossaryTokens = 160;
    public const int DefaultMaxContextTokens = 96;

    public PromptBudgetOptions(
        int maxPromptTokens = DefaultMaxPromptTokens,
        int maxContextFinals = DefaultMaxContextFinals,
        int maxGlossaryTokens = DefaultMaxGlossaryTokens,
        int maxContextTokens = DefaultMaxContextTokens)
    {
        if (maxPromptTokens < MinPromptTokens || maxPromptTokens > MaxAllowedPromptTokens)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPromptTokens), maxPromptTokens, $"Must be between {MinPromptTokens} and {MaxAllowedPromptTokens}.");
        }

        if (maxContextFinals < 0 || maxContextFinals > MaxAllowedContextFinals)
        {
            throw new ArgumentOutOfRangeException(nameof(maxContextFinals), maxContextFinals, $"Must be between 0 and {MaxAllowedContextFinals}.");
        }

        if (maxGlossaryTokens < 0 || maxGlossaryTokens > maxPromptTokens)
        {
            throw new ArgumentOutOfRangeException(nameof(maxGlossaryTokens), maxGlossaryTokens, "Must be between 0 and MaxPromptTokens.");
        }

        if (maxContextTokens < 0 || maxContextTokens > maxPromptTokens)
        {
            throw new ArgumentOutOfRangeException(nameof(maxContextTokens), maxContextTokens, "Must be between 0 and MaxPromptTokens.");
        }

        MaxPromptTokens = maxPromptTokens;
        MaxContextFinals = maxContextFinals;
        MaxGlossaryTokens = maxGlossaryTokens;
        MaxContextTokens = maxContextTokens;
    }

    public int MaxPromptTokens { get; }

    public int MaxContextFinals { get; }

    public int MaxGlossaryTokens { get; }

    public int MaxContextTokens { get; }
}

/// <summary>
/// Built system and user prompt pair ready for a chat-style translator.
/// <see cref="ToString"/> omits message bodies so logs never leak spoken content.
/// </summary>
public sealed record TranslationPrompt(
    string SystemMessage,
    string UserMessage,
    int EstimatedTokens,
    int IncludedContextCount,
    int IncludedGlossaryCount,
    bool WasTruncated)
{
    public override string ToString() =>
        $"TranslationPrompt(EstimatedTokens={EstimatedTokens}, Context={IncludedContextCount}, Glossary={IncludedGlossaryCount}, Truncated={WasTruncated})";
}

/// <summary>
/// Builds English translation prompts using <see cref="SubFloat.Core.Languages.LanguageCatalog"/> names,
/// delimits untrusted transcript and context data, and enforces a strict approximate token budget.
/// </summary>
public sealed class PromptBuilder
{
    public static PromptBuilder Default { get; } = new();

    public PromptBuilder(PromptBudgetOptions? options = null)
    {
        Options = options ?? new PromptBudgetOptions();
    }

    public PromptBudgetOptions Options { get; }

    public TranslationPrompt Build(TranslationRequest request) => throw new NotImplementedException();

    public static int EstimateTokens(string? text) => throw new NotImplementedException();

    public static int EstimateTokens(ReadOnlySpan<char> text) => throw new NotImplementedException();
}
