using System.Text;
using SubFloat.Core.Translation.Primitives;

namespace SubFloat.Engines.Translation.Local;

/// <summary>Preserves at most eight technical terms per independently translated sentence.</summary>
internal readonly struct OpusMtPlaceholderMasker(string input, OpusMtPlaceholderMasker.Term[]? terms, int reserved, int leadingQuestion)
{
    private const int MaxSlots = 8;

    internal readonly record struct Term(string Source, string Target);

    public string Input { get; } = input;
    private int StandaloneSlot => terms is not null && Input.Length is 2 or 3 &&
        Input[0] == 'K' && Input[1] is >= '1' and <= '8' &&
        (Input.Length == 2 || Input[2] is '.' or '?' or '!')
        ? Input[1] - '1' : -1;

    public bool IsStandaloneTerm => StandaloneSlot >= 0;

    /// <summary>
    /// Masks glossary terms and, when <paramref name="maskIdentifiers"/> is set, protected alphanumeric identifiers
    /// (versions, model names such as int8 or HTTP/2) as K1..K8 placeholders.
    /// </summary>
    public static OpusMtPlaceholderMasker Mask(string source, Glossary glossary, bool maskIdentifiers = true)
    {
        ReadOnlySpan<char> text = source.AsSpan();
        int reserved = 0;
        for (int index = 0; index < text.Length - 1; index++)
        {
            if (TryReadPlaceholder(text, index, allowSpace: false, out int slot, out _))
            {
                reserved |= 1 << slot;
            }
        }

        Term[]? terms = null;
        int leadingQuestion = -1;
        StringBuilder? masked = null;
        int last = 0;
        int nextSlot = 0;
        for (int index = 0; index < text.Length;)
        {
            while (nextSlot < MaxSlots && (reserved & (1 << nextSlot)) != 0)
            {
                nextSlot++;
            }

            if (nextSlot == MaxSlots)
            {
                break;
            }

            int identifierLength = maskIdentifiers ? GetIdentifierLength(text, index) : 0;
            GlossaryTerm? glossaryTerm = glossary.TryMatchAt(text, index, out GlossaryTerm? match) ? match : null;
            int termLength = glossaryTerm?.Source.Length ?? 0;
            int length = Math.Max(identifierLength, termLength);
            if (length == 0)
            {
                index++;
                continue;
            }

            string original = text.Slice(index, length).ToString();
            string target = termLength == length && glossaryTerm is not null ? glossaryTerm.Target : original;
            (terms ??= new Term[MaxSlots])[nextSlot] = new Term(original, target);
            (masked ??= new StringBuilder(source.Length)).Append(text[last..index]).Append(Placeholder(nextSlot));
            int end = index + length;
            if (index == 0 && end < text.Length && text[end] == '?' &&
                (end + 1 == text.Length || char.IsWhiteSpace(text[end + 1])))
            {
                leadingQuestion = nextSlot;
            }

            nextSlot++;
            last = index = end;
        }

        return new OpusMtPlaceholderMasker(masked?.Append(text[last..]).ToString() ?? source, terms, reserved, leadingQuestion);
    }

    public string Restore(string output)
    {
        if (terms is null)
        {
            return output;
        }

        int standalone = StandaloneSlot;
        if (standalone >= 0 && terms[standalone].Target is { } standaloneTarget)
        {
            return string.Concat(standaloneTarget, Input.AsSpan(2));
        }

        ReadOnlySpan<char> text = output.AsSpan();
        StringBuilder? restored = null;
        int seen = 0;
        int last = 0;
        for (int index = 0; index < text.Length - 1; index++)
        {
            if (!TryReadPlaceholder(text, index, allowSpace: true, out int slot, out int end) ||
                (reserved & (1 << slot)) != 0)
            {
                continue;
            }

            (restored ??= new StringBuilder(output.Length)).Append(text[last..index]);
            if ((seen & (1 << slot)) == 0 && terms[slot].Target is { } target)
            {
                restored.Append(target);
                seen |= 1 << slot;
            }
            else if (restored.Length > 0 && char.IsWhiteSpace(restored[^1]) &&
                (end == text.Length || char.IsWhiteSpace(text[end]) || char.IsPunctuation(text[end])))
            {
                restored.Length--;
            }

            last = end;
            index = end - 1;
        }

        string result = restored?.Append(text[last..]).ToString() ?? output;
        if (leadingQuestion >= 0 && (seen & (1 << leadingQuestion)) == 0)
        {
            ReadOnlySpan<char> rest = result.AsSpan().TrimStart().TrimStart('?').TrimStart();
            string question = terms[leadingQuestion].Target + "?";
            return rest.IsEmpty ? question : string.Concat(question, " ", rest);
        }

        return result;
    }

    public bool HasReplacement(ReadOnlySpan<char> source, ReadOnlySpan<char> output)
    {
        if (terms is null)
        {
            return false;
        }

        foreach (Term term in terms)
        {
            if (source.Equals(term.Source, StringComparison.OrdinalIgnoreCase) &&
                term.Target is { Length: > 0 } && OpusMtDegenerationGuard.ContainsWholeTokenIgnoreCase(output, term.Target))
            {
                return true;
            }
        }

        return false;
    }

    private static int GetIdentifierLength(ReadOnlySpan<char> text, int index)
    {
        if (!char.IsAsciiLetterOrDigit(text[index]) || (index > 0 && IsWordChar(text[index - 1])))
        {
            return 0;
        }

        int end = index;
        while (end < text.Length && char.IsAsciiLetterOrDigit(text[end]))
        {
            end++;
        }

        int bareLength = end - index;
        bool protectedToken = OpusMtDegenerationGuard.IsProtectedAlphanumericToken(text.Slice(index, bareLength));
        // Keep version components together, including v1.2, GPT-4 and HTTP/2.
        int versionEnd = end;
        while (versionEnd + 1 < text.Length && text[versionEnd] is '.' or '-' or '/' &&
            char.IsAsciiDigit(text[versionEnd + 1]))
        {
            versionEnd += 2;
            while (versionEnd < text.Length && char.IsAsciiDigit(text[versionEnd]))
            {
                versionEnd++;
            }
        }

        if (versionEnd < text.Length && IsWordChar(text[versionEnd]))
        {
            return 0;
        }

        if (versionEnd > end && char.IsAsciiLetter(text[index]))
        {
            return versionEnd - index;
        }

        return protectedToken ? bareLength : 0;
    }

    private static bool TryReadPlaceholder(ReadOnlySpan<char> text, int index, bool allowSpace, out int slot, out int end)
    {
        slot = -1;
        end = index + 2;
        if (text[index] is not ('K' or 'k') || (index > 0 && IsWordChar(text[index - 1])))
        {
            return false;
        }

        if (allowSpace && text[index + 1] == ' ')
        {
            end++;
        }

        if (end > text.Length || text[end - 1] is < '1' or > '8')
        {
            return false;
        }

        int candidate = text[end - 1] - '1';
        // Marian can copy a placeholder with an English plural suffix (for example, "K1S" for UTF-8 strings).
        if (allowSpace && end < text.Length && text[end] is 'S' or 's')
        {
            end++;
        }

        if (end < text.Length && IsWordChar(text[end]))
        {
            return false;
        }

        slot = candidate;
        return true;
    }

    private static bool IsWordChar(char character) => char.IsLetterOrDigit(character) || character == '_';

    private static string Placeholder(int slot) => slot switch
    {
        0 => "K1",
        1 => "K2",
        2 => "K3",
        3 => "K4",
        4 => "K5",
        5 => "K6",
        6 => "K7",
        _ => "K8",
    };
}
