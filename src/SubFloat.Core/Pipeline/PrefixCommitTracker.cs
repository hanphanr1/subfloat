using SubFloat.Core.Translation.Scheduling;

namespace SubFloat.Core.Pipeline;

/// <summary>
/// Decides when an engine commits the stable words of the current utterance for translation, so translation follows
/// continuous speech instead of waiting for a final: at punctuation, every <see cref="SimultaneousPrefixPolicy.WordCadenceUnits"/>
/// new words, or once the commit interval has passed with at least <see cref="MinNewWords"/> new words.
/// </summary>
/// <remarks>
/// One instance per engine, reset at every utterance boundary. Evaluation allocates only the committed prefix it
/// returns (none when the whole stable text is committed). Not thread-safe: owned by the engine's feeding thread.
/// </remarks>
internal sealed class PrefixCommitTracker(
    int wordCadenceUnits = SimultaneousPrefixPolicy.WordCadenceUnits,
    int subsequentDwellMinUnits = PrefixCommitTracker.MinNewWords)
{
    /// <summary>New stable words a time-based commit needs (never commits 1-2 word fragments).</summary>
    public const int MinNewWords = SimultaneousPrefixPolicy.DwellMinUnits;

    private readonly int wordCadenceUnits = Math.Max(SimultaneousPrefixPolicy.WordCadenceUnits, wordCadenceUnits);
    private readonly int subsequentDwellMinUnits = Math.Max(MinNewWords, subsequentDwellMinUnits);
    private string lastPrefix = string.Empty;
    private int lastUnits;

    /// <summary>The last committed prefix of this utterance (empty after a reset).</summary>
    public string LastPrefix => lastPrefix;

    /// <summary>
    /// Returns the prefix to translate now, or <see langword="null"/>. <paramref name="stable"/> is
    /// <paramref name="committed"/> (optionally followed by whitespace when every word is complete).
    /// </summary>
    public string? Evaluate(ReadOnlySpan<char> stable, string committed, string? language, bool intervalElapsed) =>
        EvaluateCore(stable, committed, language, intervalElapsed, trailingWordComplete: false);

    /// <summary>
    /// Returns the prefix to translate now, or <see langword="null"/>. When <paramref name="trailingWordComplete"/> is
    /// <see langword="true"/>, every word in <paramref name="committed"/> is complete; when <see langword="false"/>,
    /// the rightmost word is a glued stem (e.g. <c>"pronoun"</c> + <c>"ciation"</c>) and is held back without allocating.
    /// </summary>
    public string? Evaluate(string committed, string? language, bool intervalElapsed, bool trailingWordComplete = true) =>
        EvaluateCore(committed.AsSpan(), committed, language, intervalElapsed, trailingWordComplete);

    private string? EvaluateCore(
        ReadOnlySpan<char> stable,
        string committed,
        string? language,
        bool intervalElapsed,
        bool trailingWordComplete)
    {
        if (committed.Length == 0)
        {
            return null;
        }

        int dwellMinUnits = lastUnits == 0 ? MinNewWords : subsequentDwellMinUnits;
        PrefixCommitDecision decision = SimultaneousPrefixPolicy.Evaluate(
            stable, lastPrefix, lastUnits, language, intervalElapsed, dwellMinUnits, wordCadenceUnits, trailingWordComplete);
        if (!decision.ShouldCommit || decision.PrefixLength <= 0 ||
            decision.PrefixStart + decision.PrefixLength > committed.Length)
        {
            return null;
        }

        string prefix = SimultaneousPrefixPolicy.SlicePrefix(committed, decision);
        lastPrefix = prefix;
        lastUnits = decision.PrefixUnits;
        return prefix;
    }

    public void Reset()
    {
        lastPrefix = string.Empty;
        lastUnits = 0;
    }
}
