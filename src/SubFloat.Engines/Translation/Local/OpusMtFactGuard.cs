namespace SubFloat.Engines.Translation.Local;

/// <summary>
/// Zero-allocation check that the numbers and measurement units of an English source survive into a Vietnamese
/// translation and that the translation adds none: "fifty megabytes" must not become "một trăm ngàn đô-la", and
/// "40 ms" must not become "40 giây". Bounded: at most <see cref="MaxNumbers"/> numbers per side are tracked.
/// </summary>
/// <remarks>
/// Vietnamese numerals double as everyday words (năm = year, ba = dad, không = not, một = a), so a lone numeral word
/// only counts as evidence that a source number is present; a number counts as added only when it is written in
/// digits or as an unambiguous numeral phrase (with mười/mươi/trăm/nghìn/triệu/tỷ, or a numeral before a unit).
/// Digits inside identifiers (24H2, p95, HTTP/2, int8) are never required, but may appear in the output.
/// </remarks>
internal static class OpusMtFactGuard
{
    internal const int MaxNumbers = 32;

    [Flags]
    internal enum Units
    {
        None = 0,
        Milliseconds = 1 << 0,
        Seconds = 1 << 1,
        Minutes = 1 << 2,
        Kilobytes = 1 << 3,
        Megabytes = 1 << 4,
        Gigabytes = 1 << 5,
        Terabytes = 1 << 6,
        Hertz = 1 << 7,
        Kilohertz = 1 << 8,
        Megahertz = 1 << 9,
        Gigahertz = 1 << 10,
        Percent = 1 << 11,
        Currency = 1 << 12,
    }

    private const char NoSeparator = '\0';

    private static readonly string[] EnglishSmall =
    [
        "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve",
        "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen",
    ];

    private static readonly string[] EnglishTens = ["twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety"];

    private static readonly string[] VietnameseDigits = ["không", "một", "hai", "ba", "bốn", "năm", "sáu", "bảy", "tám", "chín"];

    /// <summary>
    /// Returns <see cref="OpusMtDegenerationReason.NumericMismatch"/> or <see cref="OpusMtDegenerationReason.UnitMismatch"/>
    /// when <paramref name="vietnamese"/> does not carry the numbers and units of <paramref name="english"/>; otherwise
    /// <see cref="OpusMtDegenerationReason.None"/>.
    /// </summary>
    public static OpusMtDegenerationReason Check(ReadOnlySpan<char> english, ReadOnlySpan<char> vietnamese)
    {
        Span<double> required = stackalloc double[MaxNumbers];
        Span<double> allowed = stackalloc double[MaxNumbers];
        Span<double> strong = stackalloc double[MaxNumbers];
        Span<double> evidence = stackalloc double[MaxNumbers];
        var source = new NumberSet(required, allowed);
        var output = new NumberSet(strong, evidence);

        var sourceUnits = default(UnitScan);
        var outputUnits = default(UnitScan);
        ScanEnglish(english, ref source, ref sourceUnits);
        ScanVietnamese(vietnamese, ref output, ref outputUnits);
        if (!UnitsAgree(sourceUnits, outputUnits))
        {
            return OpusMtDegenerationReason.UnitMismatch;
        }

        for (int i = 0; i < source.RequiredCount; i++)
        {
            double value = required[i];
            if (!Contains(strong[..output.RequiredCount], value) && !Contains(evidence[..output.AllowedCount], value))
            {
                return OpusMtDegenerationReason.NumericMismatch;
            }
        }

        for (int i = 0; i < output.RequiredCount; i++)
        {
            double value = strong[i];
            if (!Contains(required[..source.RequiredCount], value) && !Contains(allowed[..source.AllowedCount], value))
            {
                return OpusMtDegenerationReason.NumericMismatch;
            }
        }

        return OpusMtDegenerationReason.None;
    }

    /// <summary>
    /// Units one side names. <see cref="Strict"/> units must be named by the other side too. A single second or
    /// minute is <see cref="Loose"/>: "wait a second" / "một phút nghỉ" mean a moment, so it is never required, only
    /// accepted as cover for the other side. One after an explicit digit ("1 second", "1s", "1 phút") is also kept in
    /// <see cref="Digit"/>: it may still be dropped, but not swapped for a different time unit.
    /// </summary>
    private struct UnitScan
    {
        public Units Strict;
        public Units Loose;
        public Units Digit;

        public readonly Units Named => Strict | Loose;

        public void AddSingle(Units unit, bool digit)
        {
            Loose |= unit;
            if (digit)
            {
                Digit |= unit;
            }
        }
    }

    private const Units TimeUnits = Units.Seconds | Units.Minutes;

    private static bool UnitsAgree(in UnitScan source, in UnitScan output) =>
        (source.Strict & ~output.Named) == 0 && (output.Strict & ~source.Named) == 0 &&
        !IsDigitSwap(source.Digit, output.Named) && !IsDigitSwap(output.Digit, source.Named);

    // "1 second" -> "1 phút": both sides name a time unit, but never the one the explicit digit named.
    private static bool IsDigitSwap(Units digit, Units otherNamed) =>
        digit != Units.None && (otherNamed & TimeUnits) != Units.None && (digit & otherNamed) == Units.None;

    private static bool IsSingleTime(Units unit) => unit is Units.Seconds or Units.Minutes;

    /// <summary>
    /// Rewrites spelled English cardinals of two or more (and "and a half") as digits, for the retry after a numeric
    /// mismatch: Opus-MT copies digits far more reliably than it translates number words. Returns
    /// <see langword="null"/> when the text has no such number.
    /// </summary>
    public static string? DigitizeEnglishNumbers(string text)
    {
        System.Text.StringBuilder? builder = null;
        int copied = 0;
        int position = 0;
        while (TryNextWord(text, ref position, out int start, out int end))
        {
            var parser = new EnglishNumber();
            if (!parser.TryAdd(text.AsSpan(start, end - start)))
            {
                continue;
            }

            // "A two-second scan" keeps its article; in "a hundred" the article is part of the number.
            int replaceStart = parser.WordCount > 0 ? start : -1;
            int sequenceEnd = end;
            int cursor = end;
            while (true)
            {
                int lookahead = cursor;
                if (!TryNextWord(text, ref lookahead, out int nextStart, out int nextEnd) || !IsNumberJoin(text, sequenceEnd, nextStart))
                {
                    break;
                }

                ReadOnlySpan<char> word = text.AsSpan(nextStart, nextEnd - nextStart);
                bool article = parser.WordCount == 0;
                if (parser.TryAdd(word))
                {
                    if (replaceStart < 0)
                    {
                        replaceStart = article && IsScale(word) ? start : nextStart;
                    }

                    sequenceEnd = nextEnd;
                    cursor = lookahead;
                    continue;
                }

                if (parser.WordCount == 0 || !word.Equals("and", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                if (TryHalf(text, lookahead, out int halfEnd, out int afterHalf))
                {
                    parser.AddHalf();
                    sequenceEnd = halfEnd;
                    cursor = afterHalf;
                    break;
                }

                // "one hundred and five"
                int afterAnd = lookahead;
                if (TryNextWord(text, ref afterAnd, out int fiveStart, out int fiveEnd)
                    && IsNumberJoin(text, nextEnd, fiveStart) && parser.TryAdd(text.AsSpan(fiveStart, fiveEnd - fiveStart)))
                {
                    sequenceEnd = fiveEnd;
                    cursor = afterAnd;
                    continue;
                }

                break;
            }

            position = cursor;
            // "one" stays a word ("one connection"); "one and a half" becomes 1.5.
            if (replaceStart < 0 || !parser.TryGetValue(out double value) || (value < 2 && value == Math.Floor(value)))
            {
                continue;
            }

            builder ??= new System.Text.StringBuilder(text.Length);
            builder.Append(text, copied, replaceStart - copied);
            builder.Append(value.ToString(System.Globalization.CultureInfo.InvariantCulture));
            copied = sequenceEnd;
        }

        return builder?.Append(text, copied, text.Length - copied).ToString();
    }

    private static bool IsScale(ReadOnlySpan<char> word) =>
        word.Equals("hundred", StringComparison.OrdinalIgnoreCase) || word.Equals("thousand", StringComparison.OrdinalIgnoreCase)
        || word.Equals("million", StringComparison.OrdinalIgnoreCase) || word.Equals("billion", StringComparison.OrdinalIgnoreCase);

    private static bool TryHalf(string text, int position, out int halfEnd, out int after)
    {
        halfEnd = after = position;
        int p = position;
        if (!TryNextWord(text, ref p, out int aStart, out int aEnd) || !text.AsSpan(aStart, aEnd - aStart).Equals("a", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!TryNextWord(text, ref p, out int hStart, out int hEnd) || !text.AsSpan(hStart, hEnd - hStart).Equals("half", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        halfEnd = hEnd;
        after = p;
        return true;
    }

    // Words of a spelled number are joined by single spaces or hyphens only (never across punctuation).
    private static bool IsNumberJoin(string text, int previousEnd, int nextStart)
    {
        for (int i = previousEnd; i < nextStart; i++)
        {
            if (text[i] is not (' ' or '-'))
            {
                return false;
            }
        }

        return nextStart - previousEnd == 1;
    }

    private static bool TryNextWord(string text, ref int position, out int start, out int end)
    {
        while (position < text.Length && !char.IsLetter(text[position]))
        {
            position++;
        }

        start = position;
        while (position < text.Length && char.IsLetter(text[position]))
        {
            position++;
        }

        end = position;
        return end > start;
    }

    private static void ScanEnglish(ReadOnlySpan<char> text, ref NumberSet numbers, ref UnitScan units)
    {
        var number = new EnglishNumber();
        bool previousWasNumber = false;
        bool previousWasQuantifier = false;
        bool previousWasOne = false;
        bool previousWasArticle = false;
        bool pendingAnd = false;
        int position = 0;
        while (TryNextToken(text, ref position, out ReadOnlySpan<char> token, out char leading, out char trailing))
        {
            if (leading == '$')
            {
                units.Strict |= Units.Currency;
            }

            if (TrySplitNumber(token, out double value, out ReadOnlySpan<char> suffix, out bool identifier))
            {
                FlushEnglish(ref number, ref numbers, ref previousWasNumber);
                pendingAnd = false;
                if (identifier)
                {
                    AddDigitRuns(token, ref numbers);
                    previousWasNumber = false;
                    continue;
                }

                numbers.AddRequired(value);
                previousWasNumber = true;
                previousWasOne = value == 1;
                if (!suffix.IsEmpty)
                {
                    if (IsAttachedDecadeS(suffix, value))
                    {
                        // "80s" is a decade while "30s" may be seconds: accept seconds in Vietnamese without requiring it.
                        units.Loose |= Units.Seconds;
                    }
                    else
                    {
                        units.Strict |= EnglishUnit(suffix, afterNumber: true, idiom: false, digitOne: previousWasOne, ref units);
                    }

                    previousWasNumber = false;
                }

                units.Strict |= trailing == '%' ? Units.Percent : Units.None;
                continue;
            }

            if (ContainsDigit(token))
            {
                FlushEnglish(ref number, ref numbers, ref previousWasNumber);
                AddDigitRuns(token, ref numbers);
                pendingAnd = false;
                previousWasNumber = false;
                continue;
            }

            // Hyphenated words are read part by part ("forty-two", "two-second", "zero-allocation").
            int partStart = 0;
            for (int i = 0; i <= token.Length; i++)
            {
                if (i < token.Length && token[i] != '-')
                {
                    continue;
                }

                ReadOnlySpan<char> word = token[partStart..i];
                partStart = i + 1;
                if (word.IsEmpty)
                {
                    continue;
                }

                bool quantifier = IsQuantifier(word);
                if (quantifier)
                {
                    previousWasArticle = word.Equals("a", StringComparison.OrdinalIgnoreCase) || word.Equals("an", StringComparison.OrdinalIgnoreCase);
                }
                if (pendingAnd)
                {
                    pendingAnd = false;
                    if (word.Equals("a", StringComparison.OrdinalIgnoreCase) && PeekWord(text, position, "half"))
                    {
                        number.AddHalf();
                        SkipWord(text, ref position);
                        continue;
                    }
                }

                if (number.TryAdd(word))
                {
                    previousWasQuantifier = quantifier;
                    continue;
                }

                if (number.WordCount > 0 && word.Equals("and", StringComparison.OrdinalIgnoreCase))
                {
                    pendingAnd = true;
                    continue;
                }

                bool hadNumber = number.WordCount > 0;
                double flushed = hadNumber && number.TryGetValue(out double spelled) ? spelled : double.NaN;
                bool spelledOne = flushed == 1;
                bool digitOne = !hadNumber && previousWasOne;
                // Only a spelled tens word followed by "s" ("the eighty s", "in ninety s") is an ASR decade;
                // a digit followed by space + "s" ("Wait 30 s.") is seconds.
                bool decade = hadNumber && IsSpelledDecadeS(word, flushed);
                FlushEnglish(ref number, ref numbers, ref previousWasNumber);
                if (hadNumber && number.TryAdd(word))
                {
                    previousWasQuantifier = quantifier;
                    continue;
                }

                bool idiom = spelledOne || (previousWasQuantifier && previousWasArticle);
                units.Strict |= decade ? Units.None : EnglishUnit(word, previousWasNumber || previousWasQuantifier, idiom, digitOne, ref units);
                previousWasNumber = false;
                previousWasOne = false;
                previousWasQuantifier = quantifier;
                previousWasArticle = word.Equals("a", StringComparison.OrdinalIgnoreCase) || word.Equals("an", StringComparison.OrdinalIgnoreCase);
                AddOrdinal(word, ref numbers);
            }

            if (trailing == '%')
            {
                FlushEnglish(ref number, ref numbers, ref previousWasNumber);
                units.Strict |= Units.Percent;
            }

            if (trailing is not (NoSeparator or '%'))
            {
                FlushEnglish(ref number, ref numbers, ref previousWasNumber);
                previousWasNumber = false;
                previousWasQuantifier = false;
                pendingAnd = false;
            }
        }

        FlushEnglish(ref number, ref numbers, ref previousWasNumber);
    }

    // Attached "20s".."90s" may be either a decade ("the 80s") or seconds ("30s"); "10s" is treated strictly as seconds.
    private static bool IsAttachedDecadeS(ReadOnlySpan<char> suffix, double value) =>
        suffix.Equals("s", StringComparison.Ordinal) && value is >= 20 and <= 90 && value % 10 == 0;

    // ASR spells a decade as its tens word plus "s" ("the eighty s", "in ninety s"): the "s" is not seconds there.
    private static bool IsSpelledDecadeS(ReadOnlySpan<char> word, double value) =>
        word.Equals("s", StringComparison.Ordinal) && value is >= 20 and <= 90 && value % 10 == 0;

    // "a second", "per minute", "every second": a duration without a number.
    private static bool IsQuantifier(ReadOnlySpan<char> word) =>
        word.Equals("a", StringComparison.OrdinalIgnoreCase) || word.Equals("an", StringComparison.OrdinalIgnoreCase)
        || word.Equals("per", StringComparison.OrdinalIgnoreCase) || word.Equals("every", StringComparison.OrdinalIgnoreCase)
        || word.Equals("each", StringComparison.OrdinalIgnoreCase);

    private static void FlushEnglish(ref EnglishNumber number, ref NumberSet numbers, ref bool previousWasNumber)
    {
        if (number.WordCount == 0)
        {
            return;
        }

        if (number.TryGetValue(out double value))
        {
            // "one" is mostly an article or pronoun ("one connection" → "một kết nối"); never required.
            if (value == 1)
            {
                numbers.AddAllowed(value);
            }
            else
            {
                numbers.AddRequired(value);
            }

            previousWasNumber = true;
        }

        number = default;
    }

    // A single second or minute ("wait a second", "take a minute", "một phút nghỉ") is an idiom for a moment in both
    // languages, so it is only a loose mention (see UnitScan); any other count or unit is strict.
    private static Units EnglishUnit(ReadOnlySpan<char> word, bool afterNumber, bool idiom, bool digitOne, ref UnitScan units)
    {
        Units unit = EnglishUnitCore(word, afterNumber);
        if ((idiom || digitOne) && IsSingleTime(unit))
        {
            units.AddSingle(unit, digit: digitOne && !idiom);
            return Units.None;
        }

        return unit;
    }

    private static Units EnglishUnitCore(ReadOnlySpan<char> word, bool afterNumber)
    {
        if (word.Equals("milliseconds", StringComparison.OrdinalIgnoreCase) || word.Equals("millisecond", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Milliseconds;
        }

        if (word.Equals("seconds", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Seconds;
        }

        if (word.Equals("minutes", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Minutes;
        }

        if (word.Equals("megabytes", StringComparison.OrdinalIgnoreCase) || word.Equals("megabyte", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Megabytes;
        }

        if (word.Equals("gigabytes", StringComparison.OrdinalIgnoreCase) || word.Equals("gigabyte", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Gigabytes;
        }

        if (word.Equals("kilobytes", StringComparison.OrdinalIgnoreCase) || word.Equals("kilobyte", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Kilobytes;
        }

        if (word.Equals("terabytes", StringComparison.OrdinalIgnoreCase) || word.Equals("terabyte", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Terabytes;
        }

        if (word.Equals("hertz", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Hertz;
        }

        if (word.Equals("kilohertz", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Kilohertz;
        }

        if (word.Equals("megahertz", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Megahertz;
        }

        if (word.Equals("gigahertz", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Gigahertz;
        }

        if (word.Equals("percent", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Percent;
        }

        if (word.Equals("dollars", StringComparison.OrdinalIgnoreCase) || word.Equals("dollar", StringComparison.OrdinalIgnoreCase)
            || word.Equals("USD", StringComparison.Ordinal) || word.Equals("euros", StringComparison.OrdinalIgnoreCase)
            || word.Equals("euro", StringComparison.OrdinalIgnoreCase) || word.Equals("cents", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Currency;
        }

        // Singular or abbreviated units are only units right after a number ("a second chance" is not a duration);
        // a bare unit symbol in its canonical spelling ("measured in MB") is one anywhere, as in Vietnamese.
        if (!afterNumber)
        {
            return BareSymbolUnit(word);
        }

        if (word.Equals("second", StringComparison.OrdinalIgnoreCase) || word.Equals("sec", StringComparison.OrdinalIgnoreCase)
            || word.Equals("secs", StringComparison.OrdinalIgnoreCase) || word.Equals("s", StringComparison.Ordinal))
        {
            return Units.Seconds;
        }

        if (word.Equals("minute", StringComparison.OrdinalIgnoreCase) || word.Equals("min", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Minutes;
        }

        return SymbolUnit(word);
    }

    // Without a number only the canonical case counts, so "MS", "Ms." or "mb" in prose are not units.
    private static Units BareSymbolUnit(ReadOnlySpan<char> word) =>
        word.Equals("KB", StringComparison.Ordinal) || word.Equals("MB", StringComparison.Ordinal)
        || word.Equals("GB", StringComparison.Ordinal) || word.Equals("TB", StringComparison.Ordinal)
        || word.Equals("Hz", StringComparison.Ordinal) || word.Equals("kHz", StringComparison.Ordinal)
        || word.Equals("MHz", StringComparison.Ordinal) || word.Equals("GHz", StringComparison.Ordinal)
            ? SymbolUnit(word)
            : Units.None;

    private static Units SymbolUnit(ReadOnlySpan<char> word)
    {
        if (word.Equals("ms", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Milliseconds;
        }

        if (word.Equals("MB", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Megabytes;
        }

        if (word.Equals("GB", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Gigabytes;
        }

        if (word.Equals("KB", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Kilobytes;
        }

        if (word.Equals("TB", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Terabytes;
        }

        if (word.Equals("Hz", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Hertz;
        }

        if (word.Equals("kHz", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Kilohertz;
        }

        if (word.Equals("MHz", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Megahertz;
        }

        return word.Equals("GHz", StringComparison.OrdinalIgnoreCase) ? Units.Gigahertz : Units.None;
    }

    // Ordinals may surface as Vietnamese numerals ("second" → "thứ hai"); they may appear but are never required.
    private static void AddOrdinal(scoped ReadOnlySpan<char> word, ref NumberSet numbers)
    {
        double value = word switch
        {
            _ when word.Equals("first", StringComparison.OrdinalIgnoreCase) => 1,
            _ when word.Equals("second", StringComparison.OrdinalIgnoreCase) => 2,
            _ when word.Equals("third", StringComparison.OrdinalIgnoreCase) => 3,
            _ when word.Equals("both", StringComparison.OrdinalIgnoreCase) || word.Equals("double", StringComparison.OrdinalIgnoreCase) => 2,
            _ => -1,
        };
        if (value >= 0)
        {
            numbers.AddAllowed(value);
        }
    }

    private static void ScanVietnamese(ReadOnlySpan<char> text, ref NumberSet numbers, ref UnitScan units)
    {
        var number = new VietnameseNumber();
        bool previousWasMili = false;
        bool previousWasOrdinal = false;
        bool previousNumberStrong = false;
        double previousNumber = double.NaN;
        int position = 0;
        while (TryNextToken(text, ref position, out ReadOnlySpan<char> token, out char leading, out char trailing))
        {
            if (leading == '$')
            {
                units.Strict |= Units.Currency;
            }

            if (TrySplitNumber(token, out double value, out ReadOnlySpan<char> suffix, out bool identifier, vietnamese: true))
            {
                FlushVietnamese(ref number, ref numbers, unitFollows: false, previousWasOrdinal, ref previousNumber, ref previousNumberStrong);
                previousWasOrdinal = false;
                if (identifier)
                {
                    previousNumber = double.NaN;
                    continue;
                }

                numbers.AddRequired(value);
                previousNumber = value;
                previousNumberStrong = true;
                if (!suffix.IsEmpty)
                {
                    // "3s" / "2,5s" are seconds, as on the English side; "1s" is a single second.
                    Units suffixUnit = suffix.Equals("s", StringComparison.Ordinal) ? Units.Seconds : SymbolUnit(suffix);
                    if (value == 1 && IsSingleTime(suffixUnit))
                    {
                        units.AddSingle(suffixUnit, digit: true);
                    }
                    else
                    {
                        units.Strict |= suffixUnit;
                    }
                }

                units.Strict |= trailing == '%' ? Units.Percent : Units.None;
                continue;
            }

            if (ContainsDigit(token))
            {
                FlushVietnamese(ref number, ref numbers, unitFollows: false, previousWasOrdinal, ref previousNumber, ref previousNumberStrong);
                previousWasOrdinal = false;
                previousNumber = double.NaN;
                continue;
            }

            int partStart = 0;
            for (int i = 0; i <= token.Length; i++)
            {
                if (i < token.Length && token[i] != '-')
                {
                    continue;
                }

                ReadOnlySpan<char> word = token[partStart..i];
                partStart = i + 1;
                if (word.IsEmpty)
                {
                    continue;
                }

                if (word.Equals("rưỡi", StringComparison.OrdinalIgnoreCase))
                {
                    FlushVietnamese(ref number, ref numbers, unitFollows: false, previousWasOrdinal, ref previousNumber, ref previousNumberStrong);
                    if (!double.IsNaN(previousNumber))
                    {
                        numbers.ReplaceLast(previousNumber, previousNumber + 0.5, previousNumberStrong);
                        previousNumber = double.NaN;
                    }

                    continue;
                }

                ReadOnlySpan<char> next = NextWord(text, position, token, i);
                if (number.TryAdd(word, next))
                {
                    continue;
                }

                // "một giây" is a moment unless "rưỡi" follows (một giây rưỡi = 1.5 s); "1 giây" is an explicit single.
                bool spelledOne = number.WordCount > 0 && number.TryGetValue(out double pending) && pending == 1;
                bool earlierOne = number.WordCount == 0 && previousNumber == 1;
                bool digitOne = earlierOne && previousNumberStrong;
                Units unit = VietnameseUnit(word, text, position, token, i, previousWasMili, number.WordCount > 0 || !double.IsNaN(previousNumber));
                if ((spelledOne || earlierOne) && IsSingleTime(unit) && !next.Equals("rưỡi", StringComparison.OrdinalIgnoreCase))
                {
                    units.AddSingle(unit, digit: digitOne);
                    unit = Units.None;
                }

                bool hadNumber = number.WordCount > 0;
                FlushVietnamese(ref number, ref numbers, unitFollows: unit != Units.None, previousWasOrdinal, ref previousNumber, ref previousNumberStrong);
                if (hadNumber && unit == Units.None && number.TryAdd(word, next))
                {
                    previousWasOrdinal = false;
                    continue;
                }

                units.Strict |= unit;
                previousWasMili = word.Equals("mili", StringComparison.OrdinalIgnoreCase);
                previousWasOrdinal = word.Equals("thứ", StringComparison.OrdinalIgnoreCase);
                if (unit == Units.None && !previousWasMili)
                {
                    previousNumber = double.NaN;
                }
            }

            if (trailing == '%')
            {
                FlushVietnamese(ref number, ref numbers, unitFollows: true, previousWasOrdinal, ref previousNumber, ref previousNumberStrong);
                units.Strict |= Units.Percent;
            }

            if (trailing is not (NoSeparator or '%'))
            {
                FlushVietnamese(ref number, ref numbers, unitFollows: false, previousWasOrdinal, ref previousNumber, ref previousNumberStrong);
                previousWasOrdinal = false;
            }
        }

        FlushVietnamese(ref number, ref numbers, unitFollows: false, previousWasOrdinal, ref previousNumber, ref previousNumberStrong);
    }

    private static void FlushVietnamese(
        ref VietnameseNumber number,
        ref NumberSet numbers,
        bool unitFollows,
        bool ordinal,
        ref double previousNumber,
        ref bool previousNumberStrong)
    {
        if (number.WordCount == 0)
        {
            return;
        }

        if (number.TryGetValue(out double value) && !ordinal)
        {
            // A lone numeral is weak evidence (năm = year, ba = dad, một = a) unless a unit follows; 0 and 1 never count as added.
            bool strong = (number.IsCompound || unitFollows) && value > 1;
            if (strong)
            {
                numbers.AddRequired(value);
            }
            else
            {
                numbers.AddAllowed(value);
            }

            previousNumber = value;
            previousNumberStrong = strong;
        }

        number = default;
    }

    private static ReadOnlySpan<char> NextWord(ReadOnlySpan<char> text, int position, ReadOnlySpan<char> token, int partEnd)
    {
        if (partEnd < token.Length)
        {
            int next = partEnd + 1;
            int end = next;
            while (end < token.Length && token[end] != '-')
            {
                end++;
            }

            return token[next..end];
        }

        int start = position;
        while (start < text.Length && char.IsWhiteSpace(text[start]))
        {
            start++;
        }

        int stop = start;
        while (stop < text.Length && (char.IsLetter(text[stop]) || char.IsDigit(text[stop])))
        {
            stop++;
        }

        return text[start..stop];
    }

    private static Units VietnameseUnit(
        ReadOnlySpan<char> word,
        ReadOnlySpan<char> text,
        int position,
        ReadOnlySpan<char> token,
        int partEnd,
        bool previousWasMili,
        bool afterNumber)
    {
        ReadOnlySpan<char> next = NextWord(text, position, token, partEnd);
        if (word.Equals("giây", StringComparison.OrdinalIgnoreCase))
        {
            // "giây lát", "giây phút" are idioms for "moment".
            if (next.Equals("lát", StringComparison.OrdinalIgnoreCase) || next.Equals("phút", StringComparison.OrdinalIgnoreCase))
            {
                return Units.None;
            }

            return previousWasMili ? Units.Milliseconds : Units.Seconds;
        }

        if (word.Equals("miligiây", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Milliseconds;
        }

        if (word.Equals("phút", StringComparison.OrdinalIgnoreCase))
        {
            return next.Equals("chốc", StringComparison.OrdinalIgnoreCase) || next.Equals("giây", StringComparison.OrdinalIgnoreCase)
                ? Units.None
                : Units.Minutes;
        }

        if (word.Equals("phần", StringComparison.OrdinalIgnoreCase) && next.Equals("trăm", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Percent;
        }

        if (word.Equals("đôla", StringComparison.OrdinalIgnoreCase) || word.Equals("USD", StringComparison.Ordinal)
            || word.Equals("euro", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Currency;
        }

        // "đô" alone is also "capital"/"city" (thủ đô, đô thị): only "đô la"/"đô-la" or a number followed by "đô".
        if (word.Equals("đô", StringComparison.OrdinalIgnoreCase))
        {
            return next.Equals("la", StringComparison.OrdinalIgnoreCase) || afterNumber ? Units.Currency : Units.None;
        }

        if (word.Equals("megabyte", StringComparison.OrdinalIgnoreCase) || word.Equals("megabytes", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Megabytes;
        }

        if (word.Equals("gigabyte", StringComparison.OrdinalIgnoreCase) || word.Equals("gigabytes", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Gigabytes;
        }

        if (word.Equals("kilobyte", StringComparison.OrdinalIgnoreCase) || word.Equals("kilobytes", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Kilobytes;
        }

        if (word.Equals("terabyte", StringComparison.OrdinalIgnoreCase) || word.Equals("terabytes", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Terabytes;
        }

        if (word.Equals("hertz", StringComparison.OrdinalIgnoreCase) || word.Equals("héc", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Hertz;
        }

        if (word.Equals("kilohertz", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Kilohertz;
        }

        if (word.Equals("megahertz", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Megahertz;
        }

        if (word.Equals("gigahertz", StringComparison.OrdinalIgnoreCase))
        {
            return Units.Gigahertz;
        }

        return afterNumber ? SymbolUnit(word) : BareSymbolUnit(word);
    }

    // Splits "50", "2.5", "100,000", "40ms", "16kHz", "50MB" into a value and a unit suffix. Letter/digit mixes that are
    // not a number plus a known unit ("24H2", "1080p", "p95", "int8") are identifiers.
    private static bool TrySplitNumber(
        ReadOnlySpan<char> token,
        out double value,
        out ReadOnlySpan<char> suffix,
        out bool identifier,
        bool vietnamese = false)
    {
        value = 0;
        suffix = default;
        identifier = false;
        if (token.IsEmpty || !char.IsAsciiDigit(token[0]))
        {
            return false;
        }

        int end = 0;
        while (end < token.Length && (char.IsAsciiDigit(token[end])
            || (token[end] is '.' or ',' && end + 1 < token.Length && char.IsAsciiDigit(token[end + 1]))))
        {
            end++;
        }

        suffix = token[end..];
        if (!suffix.IsEmpty && (SymbolUnit(suffix) == Units.None || ContainsDigit(suffix)) && !suffix.Equals("s", StringComparison.Ordinal))
        {
            identifier = true;
            return true;
        }

        if (!TryParseNumber(token[..end], vietnamese, out value))
        {
            identifier = true;
        }

        if (suffix.Equals("s", StringComparison.Ordinal))
        {
            // "3s" is three seconds; "1990s" is a decade.
            suffix = end >= 4 ? default : suffix;
            identifier = end >= 4;
        }

        return true;
    }

    // Thousands separators are groups of exactly three digits; anything else is a decimal separator (2.5, 2,5).
    private static bool TryParseNumber(ReadOnlySpan<char> digits, bool vietnamese, out double value)
    {
        value = 0;
        double fraction = 0;
        double scale = 1;
        bool inFraction = false;
        int i = 0;
        while (i < digits.Length)
        {
            char c = digits[i];
            if (char.IsAsciiDigit(c))
            {
                if (inFraction)
                {
                    scale /= 10;
                    fraction += (c - '0') * scale;
                }
                else
                {
                    value = (value * 10) + (c - '0');
                }

                i++;
                continue;
            }

            if (inFraction)
            {
                return false;
            }

            int groupLength = 0;
            while (i + 1 + groupLength < digits.Length && char.IsAsciiDigit(digits[i + 1 + groupLength]))
            {
                groupLength++;
            }

            // English "2.500" is a decimal; Vietnamese output uses either separator for thousands ("100.000", "100,000").
            bool thousands = groupLength == 3 && (vietnamese || c == ',');
            if (!thousands)
            {
                inFraction = true;
            }

            i++;
        }

        value += fraction;
        return true;
    }

    private static void AddDigitRuns(scoped ReadOnlySpan<char> token, ref NumberSet numbers)
    {
        int i = 0;
        while (i < token.Length)
        {
            if (!char.IsAsciiDigit(token[i]))
            {
                i++;
                continue;
            }

            double run = 0;
            while (i < token.Length && char.IsAsciiDigit(token[i]))
            {
                run = (run * 10) + (token[i] - '0');
                i++;
            }

            numbers.AddAllowed(run);
        }
    }

    private static bool ContainsDigit(ReadOnlySpan<char> token)
    {
        foreach (char c in token)
        {
            if (char.IsAsciiDigit(c))
            {
                return true;
            }
        }

        return false;
    }

    private static bool PeekWord(ReadOnlySpan<char> text, int position, string expected)
    {
        int start = position;
        while (start < text.Length && char.IsWhiteSpace(text[start]))
        {
            start++;
        }

        int end = start;
        while (end < text.Length && char.IsLetter(text[end]))
        {
            end++;
        }

        return text[start..end].Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    private static void SkipWord(ReadOnlySpan<char> text, ref int position)
    {
        while (position < text.Length && char.IsWhiteSpace(text[position]))
        {
            position++;
        }

        while (position < text.Length && !char.IsWhiteSpace(text[position]))
        {
            position++;
        }
    }

    // Next whitespace-delimited token with surrounding punctuation trimmed. `leading` reports a '$' prefix, `trailing`
    // a '%' suffix, other trailing punctuation (which ends a spelled number), or NoSeparator.
    private static bool TryNextToken(ReadOnlySpan<char> text, ref int position, out ReadOnlySpan<char> token, out char leading, out char trailing)
    {
        while (position < text.Length && char.IsWhiteSpace(text[position]))
        {
            position++;
        }

        int start = position;
        while (position < text.Length && !char.IsWhiteSpace(text[position]))
        {
            position++;
        }

        int end = position;
        leading = NoSeparator;
        trailing = NoSeparator;
        while (start < end && !char.IsLetterOrDigit(text[start]))
        {
            if (text[start] == '$')
            {
                leading = '$';
            }

            start++;
        }

        while (end > start && !char.IsLetterOrDigit(text[end - 1]))
        {
            trailing = text[end - 1] == '%' || trailing == '%' ? '%' : text[end - 1];
            end--;
        }

        token = text[start..end];
        return start < text.Length || end > start;
    }

    private static bool Contains(ReadOnlySpan<double> values, double value)
    {
        foreach (double candidate in values)
        {
            if (Math.Abs(candidate - value) < 1e-6)
            {
                return true;
            }
        }

        return false;
    }

    // Two bounded lists over caller-provided stack buffers: Required (source: must appear; output: counts as added)
    // and Allowed (source: may appear; output: weak evidence only).
    private ref struct NumberSet(Span<double> required, Span<double> allowed)
    {
        private readonly Span<double> _required = required;
        private readonly Span<double> _allowed = allowed;

        public int RequiredCount { get; private set; }

        public int AllowedCount { get; private set; }

        public void AddRequired(double value)
        {
            if (RequiredCount < _required.Length)
            {
                _required[RequiredCount++] = value;
            }
        }

        public void AddAllowed(double value)
        {
            if (AllowedCount < _allowed.Length)
            {
                _allowed[AllowedCount++] = value;
            }
        }

        public void ReplaceLast(double previous, double value, bool strong)
        {
            Span<double> list = strong ? _required[..RequiredCount] : _allowed[..AllowedCount];
            for (int i = list.Length - 1; i >= 0; i--)
            {
                if (Math.Abs(list[i] - previous) < 1e-6)
                {
                    list[i] = value;
                    return;
                }
            }
        }
    }

    // English cardinal words: "two", "forty-two", "a hundred", "two thousand five hundred", "two and a half".
    private struct EnglishNumber
    {
        private double _total;
        private double _group;
        private double _half;
        private bool _hasDigit;
        private bool _pendingA;

        public int WordCount { get; private set; }

        public bool TryAdd(ReadOnlySpan<char> word)
        {
            if (word.Equals("a", StringComparison.OrdinalIgnoreCase) || word.Equals("an", StringComparison.OrdinalIgnoreCase))
            {
                // Only "a hundred/thousand/million" starts a number; a lone "a" is the caller's to flush.
                if (WordCount == 0 && !_pendingA)
                {
                    _pendingA = true;
                    return true;
                }

                return false;
            }

            int small = SmallValue(word);
            if (small >= 0)
            {
                // "a two-second scan": the article belongs to the phrase, not the number.
                _pendingA = false;

                // "twenty five" adds; "five five" is two numbers.
                if (_hasDigit && !(_group % 100 >= 20 && _group % 10 == 0 && small < 10))
                {
                    return false;
                }

                _group += small;
                _hasDigit = true;
                WordCount++;
                return true;
            }

            double scale = ScaleValue(word);
            if (scale > 0)
            {
                if (_pendingA)
                {
                    _group = 1;
                    _pendingA = false;
                }
                else if (!_hasDigit && _group == 0)
                {
                    return false;
                }

                if (scale == 100)
                {
                    _group *= 100;
                }
                else
                {
                    _total += _group * scale;
                    _group = 0;
                }

                _hasDigit = false;
                WordCount++;
                return true;
            }

            return _pendingA ? Reject() : false;
        }

        public void AddHalf() => _half = 0.5;

        public readonly bool TryGetValue(out double value)
        {
            value = _total + _group + _half;
            return WordCount > 0;
        }

        private bool Reject()
        {
            _pendingA = false;
            return false;
        }

        private static int SmallValue(ReadOnlySpan<char> word)
        {
            for (int i = 0; i < EnglishSmall.Length; i++)
            {
                if (word.Equals(EnglishSmall[i], StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }

            for (int i = 0; i < EnglishTens.Length; i++)
            {
                if (word.Equals(EnglishTens[i], StringComparison.OrdinalIgnoreCase))
                {
                    return (i + 2) * 10;
                }
            }

            return -1;
        }

        private static double ScaleValue(ReadOnlySpan<char> word) =>
            word.Equals("hundred", StringComparison.OrdinalIgnoreCase) ? 100
            : word.Equals("thousand", StringComparison.OrdinalIgnoreCase) ? 1_000
            : word.Equals("million", StringComparison.OrdinalIgnoreCase) ? 1_000_000
            : word.Equals("billion", StringComparison.OrdinalIgnoreCase) ? 1_000_000_000
            : 0;
    }

    // Vietnamese numerals: "bốn mươi" 40, "mười lăm" 15, "hai mươi mốt" 21, "một trăm linh năm" 105,
    // "một trăm ngàn" 100000, "hai phẩy năm" 2.5.
    private struct VietnameseNumber
    {
        private double _total;
        private double _group;
        private double _pending;
        private double _fraction;
        private double _fractionScale;
        private bool _afterTens;
        private bool _afterFiller;
        private bool _inFraction;
        private bool _hasPending;

        public int WordCount { get; private set; }

        public bool IsCompound { get; private set; }

        public bool TryAdd(ReadOnlySpan<char> word, ReadOnlySpan<char> next)
        {
            int digit = Digit(word, _afterTens && !_afterFiller);
            if (digit >= 0)
            {
                if (_inFraction)
                {
                    _fractionScale /= 10;
                    _fraction += digit * _fractionScale;
                }
                else if (_afterTens)
                {
                    _group += digit;
                    _afterTens = false;
                    _afterFiller = false;
                    IsCompound = true;
                }
                else if (_hasPending)
                {
                    return false;
                }
                else
                {
                    _pending = digit;
                    _hasPending = true;
                }

                WordCount++;
                return true;
            }

            if (_inFraction)
            {
                return false;
            }

            if (word.Equals("mười", StringComparison.OrdinalIgnoreCase))
            {
                if (_hasPending)
                {
                    return false;
                }

                _group += 10;
                _afterTens = true;
                return Compound();
            }

            if (word.Equals("mươi", StringComparison.OrdinalIgnoreCase))
            {
                if (!_hasPending)
                {
                    return false;
                }

                _group += _pending * 10;
                _pending = 0;
                _hasPending = false;
                _afterTens = true;
                return Compound();
            }

            if (word.Equals("trăm", StringComparison.OrdinalIgnoreCase))
            {
                if (!_hasPending)
                {
                    return false;
                }

                _group += _pending * 100;
                _pending = 0;
                _hasPending = false;
                return Compound();
            }

            if ((word.Equals("linh", StringComparison.OrdinalIgnoreCase) || word.Equals("lẻ", StringComparison.OrdinalIgnoreCase)) && WordCount > 0)
            {
                _afterTens = true;
                _afterFiller = true;
                WordCount++;
                return true;
            }

            double scale = word.Equals("nghìn", StringComparison.OrdinalIgnoreCase) || word.Equals("ngàn", StringComparison.OrdinalIgnoreCase) ? 1_000
                : word.Equals("triệu", StringComparison.OrdinalIgnoreCase) ? 1_000_000
                : word.Equals("tỷ", StringComparison.OrdinalIgnoreCase) || word.Equals("tỉ", StringComparison.OrdinalIgnoreCase) ? 1_000_000_000
                : 0;
            if (scale > 0)
            {
                // "hàng triệu" (millions of) carries no number.
                if (!_hasPending && _group == 0)
                {
                    return false;
                }

                _total += (_group + _pending) * scale;
                _group = 0;
                _pending = 0;
                _hasPending = false;
                _afterTens = false;
                return Compound();
            }

            if ((word.Equals("phẩy", StringComparison.OrdinalIgnoreCase) || word.Equals("chấm", StringComparison.OrdinalIgnoreCase))
                && WordCount > 0 && Digit(next, afterTens: false) >= 0)
            {
                _inFraction = true;
                _fractionScale = 1;
                return Compound();
            }

            return false;
        }

        public readonly bool TryGetValue(out double value)
        {
            value = _total + _group + _pending + _fraction;
            return WordCount > 0;
        }

        private bool Compound()
        {
            IsCompound = true;
            WordCount++;
            return true;
        }

        // After mười/mươi five is "lăm" ("mười năm" is "ten years"), one may be "mốt" and four "tư".
        private static int Digit(ReadOnlySpan<char> word, bool afterTens)
        {
            if (word.Equals("năm", StringComparison.OrdinalIgnoreCase))
            {
                return afterTens ? -1 : 5;
            }

            if (afterTens && (word.Equals("lăm", StringComparison.OrdinalIgnoreCase) || word.Equals("nhăm", StringComparison.OrdinalIgnoreCase)))
            {
                return 5;
            }

            if (afterTens && word.Equals("mốt", StringComparison.OrdinalIgnoreCase))
            {
                return 1;
            }

            if (afterTens && word.Equals("tư", StringComparison.OrdinalIgnoreCase))
            {
                return 4;
            }

            for (int i = 0; i < VietnameseDigits.Length; i++)
            {
                if (word.Equals(VietnameseDigits[i], StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }

            return word.Equals("bẩy", StringComparison.OrdinalIgnoreCase) ? 7 : -1;
        }
    }
}
