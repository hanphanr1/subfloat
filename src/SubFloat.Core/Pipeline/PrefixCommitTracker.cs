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
    /// <paramref name="committed"/> followed by whitespace (every word in it is final).
    /// </summary>
    public string? Evaluate(ReadOnlySpan<char> stable, string committed, string? language, bool intervalElapsed)
    {
        if (committed.Length == 0)
        {
            return null;
        }

        int dwellMinUnits = lastUnits == 0 ? MinNewWords : subsequentDwellMinUnits;
        PrefixCommitDecision decision = SimultaneousPrefixPolicy.Evaluate(
            stable, lastPrefix, lastUnits, language, intervalElapsed, dwellMinUnits, wordCadenceUnits);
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
