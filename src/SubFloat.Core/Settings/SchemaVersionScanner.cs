using System.Globalization;

namespace SubFloat.Core.Settings;

/// <summary>
/// Finds the highest root-level <c>schemaVersion</c> in decoded text, even when JSON parsing fails.
/// The case-insensitive scan tracks string boundaries, comments and nesting with constant additional memory.
/// Malformed escapes or unpaired surrogate escapes outside the version member do not stop the scan.
/// </summary>
internal sealed class SchemaVersionScanner
{
    private const string VersionProperty = "schemaVersion";

    private const int MaxNumberChars = 11; // "-2147483648"
    private const int MaxTrackedDepth = 1024;

    private readonly char[] _key = new char[VersionProperty.Length];
    private readonly char[] _number = new char[MaxNumberChars];

    private readonly Stack<char> _containers = new();

    private Mode _mode;
    private int _depth;
    private bool _unverifiedNesting;
    private bool _expectKey;
    private Member _member;
    private bool _ambiguous;
    private int _candidateVersion = -1;
    private int _version = -1;

    // Current string.
    private bool _compareKey;
    private bool _keyExpected;
    private bool _quotedNumber;
    private int _keyLength;
    private bool _keyUnusable;
    private int _escape; // 0 none, 1 after '\', 2-5 reading the four hex digits of \u
    private int _escapedUnit;

    // Current version value (a bare integer or a digit-only string).
    private bool _numberWanted;
    private int _numberLength;
    private bool _numberUnusable;

    private enum Mode
    {
        BeforeRoot,
        WhitespaceOnly,
        Normal,
        String,
        Literal,
        CommentStart,
        LineComment,
        BlockComment,
        BlockCommentStar,
        Done,
    }

    private enum Member
    {
        None,
        PossibleColon,
        Colon,
        Value,
        Delimiter,
    }

    public int HighestVersion => _version;

    // Once nesting is unverified, a later root member may have been read as nested, so no version found can certify editability.
    public bool IsAmbiguous => _ambiguous || _unverifiedNesting || _member is Member.Colon or Member.Value or Member.Delimiter;

    public bool IsWhitespaceOnly { get; private set; } = true;

    public void Append(ReadOnlySpan<char> text)
    {
        foreach (char ch in text)
        {
            if (_mode == Mode.Done)
            {
                break;
            }

            IsWhitespaceOnly = IsWhitespaceOnly && char.IsWhiteSpace(ch);
            Step(ch);
        }
    }

    private void Step(char ch)
    {
        switch (_mode)
        {
            case Mode.BeforeRoot:
                StepBeforeRoot(ch);
                break;
            case Mode.WhitespaceOnly:
                if (!IsWhitespaceOnly)
                {
                    _mode = Mode.Done;
                }

                break;
            case Mode.Normal:
                StepNormal(ch);
                break;
            case Mode.String:
                StepString(ch);
                break;
            case Mode.Literal:
                if (IsLiteralEnd(ch))
                {
                    EndNumber();
                    _mode = Mode.Normal;
                    StepNormal(ch);
                }
                else
                {
                    AppendNumber(ch);
                }

                break;
            case Mode.CommentStart:
                _mode = ch switch
                {
                    '/' => Mode.LineComment,
                    '*' => Mode.BlockComment,
                    _ => Mode.Normal,
                };
                if (_mode == Mode.Normal)
                {
                    if (_depth == 0)
                    {
                        _mode = Mode.Done;
                    }
                    else
                    {
                        RejectMember();
                        StepNormal(ch);
                    }
                }

                break;
            case Mode.LineComment:
                if (ch is '\n' or '\r')
                {
                    _mode = Mode.Normal;
                }

                break;
            case Mode.BlockComment:
                if (ch == '*')
                {
                    _mode = Mode.BlockCommentStar;
                }

                break;
            case Mode.BlockCommentStar:
                _mode = ch switch
                {
                    '/' => Mode.Normal,
                    '*' => Mode.BlockCommentStar,
                    _ => Mode.BlockComment,
                };
                break;
        }
    }

    private void StepBeforeRoot(char ch)
    {
        switch (ch)
        {
            case ' ' or '\t' or '\n' or '\r':
                return;
            case '/':
                // Comments end back in Normal, which at depth 0 waits for the root object the same way.
                _mode = Mode.CommentStart;
                return;
            case '{':
                OpenContainer('}');
                _expectKey = true;
                _mode = Mode.Normal;
                return;
            default:
                if (!char.IsWhiteSpace(ch))
                {
                    _mode = Mode.Done;
                }
                else
                {
                    _mode = Mode.WhitespaceOnly;
                }

                return;
        }
    }

    private void StepNormal(char ch)
    {
        if (_depth == 0)
        {
            // Before the root object (after a leading comment); once it has closed the scan is already done.
            StepBeforeRoot(ch);
            return;
        }

        if (ch is ' ' or '\t' or '\n' or '\r')
        {
            return;
        }

        if (ch == '/')
        {
            _mode = Mode.CommentStart;
            return;
        }

        switch (_member)
        {
            case Member.Colon or Member.PossibleColon when ch == ':':
                // A matching root string out of member position could be a newer schema after a missing comma.
                _ambiguous |= _member == Member.PossibleColon || _unverifiedNesting;
                _member = Member.Value;
                return;
            case Member.Value when ch == '"':
                BeginString(quotedNumber: true);
                return;
            case Member.Value when !IsLiteralEnd(ch):
                BeginLiteral(ch, numberWanted: true);
                return;
            case Member.Delimiter when ch is ',' or '}':
                _version = Math.Max(_version, _candidateVersion);
                _member = Member.None;
                break;
            default:
                RejectMember();
                break;
        }

        switch (ch)
        {
            case '"':
                BeginString(quotedNumber: false);
                return;
            case '{' or '[':
                _expectKey = false;
                OpenContainer(ch == '{' ? '}' : ']');
                return;
            case '}' or ']':
                CloseContainer(ch);
                return;
            case ',' when _depth == 1:
                _expectKey = true;
                return;
            case ':' or ',':
                _expectKey = false;
                return;
            default:
                BeginLiteral(ch, numberWanted: false);
                return;
        }
    }

    private void RejectMember()
    {
        _ambiguous |= _member is Member.Colon or Member.Value or Member.Delimiter;
        _member = Member.None;
    }

    private void OpenContainer(char closer)
    {
        if (++_depth <= MaxTrackedDepth)
        {
            _containers.Push(closer);
        }
        else
        {
            _unverifiedNesting = true;
        }
    }

    private void CloseContainer(char closer)
    {
        if (_depth == 1 && closer == ']')
        {
            // A stray array closer cannot end the root object or hide a newer member after it.
            _unverifiedNesting = true;
            return;
        }

        if (_depth <= MaxTrackedDepth && _containers.Pop() != closer)
        {
            // Continue looking for a credible newer version, but a later version cannot certify editability.
            _unverifiedNesting = true;
        }

        if (--_depth == 0)
        {
            _mode = Mode.Done;
        }
    }

    private void BeginString(bool quotedNumber)
    {
        _compareKey = _depth == 1 && !quotedNumber;
        _keyExpected = _expectKey;
        _expectKey = false;
        _keyLength = 0;
        _keyUnusable = false;
        _quotedNumber = quotedNumber;
        _numberWanted = quotedNumber;
        _numberLength = 0;
        _numberUnusable = false;
        _escape = 0;
        _mode = Mode.String;
    }

    private void StepString(char ch)
    {
        switch (_escape)
        {
            case 0:
                if (ch == '"')
                {
                    EndString();
                }
                else if (ch == '\\')
                {
                    _escape = 1;
                }
                else
                {
                    AppendStringCharacter(ch);
                }

                return;

            case 1:
                _escape = 0;
                switch (ch)
                {
                    case 'u':
                        _escape = 2;
                        _escapedUnit = 0;
                        return;
                    case '"' or '\\' or '/':
                        AppendStringCharacter(ch);
                        return;
                    default:
                        // \b \f \n \r \t, or an invalid escape: no such character is in the version key.
                        InvalidateString();
                        return;
                }

            default:
                int digit = HexValue(ch);
                if (digit < 0)
                {
                    // Malformed \u escape: this string cannot be the key; carry on with the character as ordinary text.
                    InvalidateString();
                    _escape = 0;
                    StepString(ch);
                    return;
                }

                _escapedUnit = (_escapedUnit << 4) | digit;
                if (++_escape < 6)
                {
                    return;
                }

                _escape = 0;
                if (char.IsSurrogate((char)_escapedUnit))
                {
                    // Paired or not, a surrogate is never part of the ASCII version key; nothing is decoded.
                    InvalidateString();
                    return;
                }

                AppendStringCharacter((char)_escapedUnit);
                return;
        }
    }

    private void AppendStringCharacter(char ch)
    {
        if (_quotedNumber)
        {
            AppendNumber(ch);
            return;
        }

        if (!_compareKey || _keyUnusable)
        {
            return;
        }

        if (_keyLength == _key.Length)
        {
            _keyUnusable = true;
            return;
        }

        _key[_keyLength++] = ch;
    }

    private void InvalidateString()
    {
        _keyUnusable = true;
        _numberUnusable = true;
    }

    private void EndString()
    {
        _mode = Mode.Normal;
        if (_quotedNumber)
        {
            EndNumber();
        }
        else if (_compareKey && !_keyUnusable
            && _key.AsSpan(0, _keyLength).Equals(VersionProperty, StringComparison.OrdinalIgnoreCase))
        {
            _member = _keyExpected ? Member.Colon : Member.PossibleColon;
        }
    }

    private void BeginLiteral(char ch, bool numberWanted)
    {
        _quotedNumber = false;
        _numberWanted = numberWanted;
        _expectKey = false;
        _numberLength = 0;
        _numberUnusable = false;
        _mode = Mode.Literal;
        AppendNumber(ch);
    }

    private void AppendNumber(char ch)
    {
        if (!_numberWanted || _numberUnusable)
        {
            return;
        }

        if (_quotedNumber && _numberLength == 1 && _number[0] == '0' && char.IsAsciiDigit(ch))
        {
            // A digit-only string may have leading zeroes, unlike a JSON number.
            _number[0] = ch;
            return;
        }

        if (_numberLength == _number.Length)
        {
            _numberUnusable = true;
            return;
        }

        _number[_numberLength++] = ch;
    }

    private void EndNumber()
    {
        if (!_numberWanted)
        {
            return;
        }

        ReadOnlySpan<char> number = _number.AsSpan(0, _numberLength);
        bool integer = _quotedNumber
            ? !number.IsEmpty && number.IndexOfAnyExceptInRange('0', '9') < 0
            : IsJsonInteger(number);
        if (!_numberUnusable && integer
            && int.TryParse(number, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int found) && found >= 0)
        {
            _candidateVersion = found;
            _member = Member.Delimiter;
        }
        else
        {
            RejectMember();
        }
    }

    // -?(0|[1-9][0-9]*): what Utf8JsonReader.TryGetInt32 accepts, without fraction or exponent.
    private static bool IsJsonInteger(ReadOnlySpan<char> text)
    {
        if (!text.IsEmpty && text[0] == '-')
        {
            text = text[1..];
        }

        return !text.IsEmpty
            && !(text[0] == '0' && text.Length > 1)
            && text.IndexOfAnyExceptInRange('0', '9') < 0;
    }

    private static bool IsLiteralEnd(char ch) =>
        ch is ' ' or '\t' or '\n' or '\r'
            or ',' or ':' or '"' or '/'
            or '{' or '}' or '[' or ']';

    private static int HexValue(char ch) => ch switch
    {
        >= '0' and <= '9' => ch - '0',
        >= 'a' and <= 'f' => ch - 'a' + 10,
        >= 'A' and <= 'F' => ch - 'A' + 10,
        _ => -1,
    };
}
