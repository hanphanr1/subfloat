using System.Runtime.CompilerServices;
using SubFloat.Core.Translation.Primitives;

namespace SubFloat.Engines.Translation.Local;

/// <summary>
/// Placeholder policy for enhanced (multilingual tc-bible-big) packs. Measured on the 30-segment eval: the model keeps
/// most product names and identifiers by itself, and masking those perturbs its syntax (a masked "TypeScript" dropped
/// "captions"), so it masks only names it breaks, user substitutions, and developer words it translates with the
/// wrong sense, the latter only in sentences that are already technical.
/// </summary>
internal static class OpusMtEnhancedTerms
{
    // Names and developer terms with no everyday sense that it breaks ("Mã T3", "C #", "các sự kiện được gửi bởi máy
    // chủ", "yêu cầu kéo", "cây làm việc").
    private static readonly string[] AlwaysKept =
    [
        "T3 Code", "C#", "Server-Sent Events", "pull request", "pull requests", "worktree", "worktrees", "rebase",
    ];

    // Vietnamese developers say these in English, and the model picks their everyday sense (polling → "bỏ phiếu",
    // worker → "nhân viên", staging → "dàn dựng", producer → "nhà sản xuất", branch → "chi nhánh", commit → "cam kết").
    private static readonly string[] DeveloperWords =
    [
        "commit", "commits", "branch", "branches", "polling", "worker", "workers", "token", "tokens", "staging",
        "producer", "producers", "checkpoint", "checkpoints", "spans",
    ];

    // Idioms it renders literally in any sentence ("under the hood" → "dưới mui xe", a car bonnet). Each entry was kept
    // only because the 30-segment eval got strictly better with no other output changed (LC-P0F-3); "locally" → "ngay
    // trên máy" was rejected because masking it turned "main" into "chính".
    private static readonly GlossaryTerm[] AlwaysSubstituted = [new("under the hood", "bên trong")];

    // Developer verbs it renders literally, substituted in technical sentences only ("spin up" → "quay lên").
    private static readonly GlossaryTerm[] DeveloperSubstituted = [new("spin up", "khởi chạy")];

    // Everyday words in the default tech glossary that must not make a sentence technical on their own.
    private static readonly string[] AmbiguousAnchors = ["commit", "branch", "merge", "build", "deploy", "pull request"];

    private static readonly Glossary AlwaysNames = Create(AlwaysKept);
    private static readonly Glossary Always = Create(AlwaysKept, AlwaysSubstituted);
    private static readonly Glossary Developer = Create([.. AlwaysKept, .. DeveloperWords], [.. AlwaysSubstituted, .. DeveloperSubstituted]);
    private static readonly Glossary DeveloperOnly = Create(DeveloperWords);
    private static readonly Glossary Anchors = Glossary.Create(DefaultTechGlossary.Terms.Entries
        .Where(static t => !AmbiguousAnchors.Contains(t.Source, StringComparer.OrdinalIgnoreCase)));

    // Default tech names the model keeps by itself; masking them perturbs its syntax.
    private static readonly HashSet<string> DefaultIdentities = new(
        DefaultTechGlossary.Terms.Entries
            .Where(static t => string.Equals(t.Source, t.Target, StringComparison.OrdinalIgnoreCase))
            .Select(static t => t.Source),
        StringComparer.OrdinalIgnoreCase);

    private static readonly ConditionalWeakTable<Glossary, Glossary> WithUserAlways = new();
    private static readonly ConditionalWeakTable<Glossary, Glossary> WithUserDeveloper = new();

    /// <summary>The glossary to mask in <paramref name="sentence"/>. Cached per user glossary; no per-call allocation.</summary>
    public static Glossary Select(ReadOnlySpan<char> sentence, Glossary? user)
    {
        bool technical = IsTechnical(sentence, user);
        Glossary basis = technical ? Developer : Always;
        if (user is null || user.IsEmpty)
        {
            return basis;
        }

        // Default tech identity entries ("TypeScript" → "TypeScript") are left to the model; a user's own keep-in-English
        // terms and real substitutions are always enforced.
        return technical
            ? WithUserDeveloper.GetValue(user, static u => Merge(u, Developer))
            : WithUserAlways.GetValue(user, static u => Merge(u, Always));
    }

    /// <summary>
    /// True when the sentence names a technology (default tech glossary, a user term, an always-kept name or a protected
    /// identifier such as int8 or HTTP/2) or uses two different developer words.
    /// </summary>
    internal static bool IsTechnical(ReadOnlySpan<char> sentence, Glossary? user)
    {
        int developerWords = 0;
        int firstDeveloperWord = -1;
        int index = 0;
        while (index < sentence.Length)
        {
            if (index > 0 && char.IsLetterOrDigit(sentence[index - 1]))
            {
                index++;
                continue;
            }

            if (Anchors.TryMatchAt(sentence, index, out _) || AlwaysNames.TryMatchAt(sentence, index, out _)
                || (user is not null && user.TryMatchAt(sentence, index, out _)))
            {
                return true;
            }

            if (DeveloperOnly.TryMatchAt(sentence, index, out GlossaryTerm? word))
            {
                int id = Array.IndexOf(DeveloperWords, word!.Source);
                if (developerWords > 0 && id != firstDeveloperWord)
                {
                    return true;
                }

                firstDeveloperWord = id;
                developerWords++;
                index += word.Source.Length;
                continue;
            }

            int end = index;
            while (end < sentence.Length && (char.IsAsciiLetterOrDigit(sentence[end]) || sentence[end] is '/' or '-' or '.'))
            {
                end++;
            }

            ReadOnlySpan<char> token = sentence[index..end].TrimEnd('.');
            if (token.Length >= 2 && ContainsAsciiDigit(token) && ContainsAsciiLetter(token))
            {
                return true;
            }

            index = Math.Max(end, index + 1);
        }

        return false;
    }

    private static bool ContainsAsciiDigit(ReadOnlySpan<char> token) => token.IndexOfAnyInRange('0', '9') >= 0;

    private static bool ContainsAsciiLetter(ReadOnlySpan<char> token)
    {
        foreach (char c in token)
        {
            if (char.IsAsciiLetter(c))
            {
                return true;
            }
        }

        return false;
    }

    private static Glossary Create(IEnumerable<string> kept, IEnumerable<GlossaryTerm>? substituted = null) =>
        Glossary.Create(kept.Select(static term => new GlossaryTerm(term, term)).Concat(substituted ?? []));

    // Runs once per user glossary (cached by Select), never per sentence.
    private static Glossary Merge(Glossary user, Glossary basis) =>
        Glossary.Create(user.Entries
            .Where(static t => !(string.Equals(t.Source, t.Target, StringComparison.OrdinalIgnoreCase) && DefaultIdentities.Contains(t.Source)))
            .Concat(basis.Entries));
}
