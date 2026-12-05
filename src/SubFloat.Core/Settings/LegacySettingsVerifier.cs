using System.Text;

namespace SubFloat.Core.Settings;

/// <summary>
/// Verifies a versionless oversized object without retaining its values. This is the fallback for schema 0,
/// where there is no explicit root member to scan and the entire document must be valid.
/// </summary>
internal sealed class LegacySettingsVerifier(TextReader reader)
{
    // Match the binding depth limit. Also bound the names kept in the open objects for duplicate checks.
    private const int MaxDepth = 64;
    private const int KeyBudget = SettingsStore.MaxFileBytes;
    private const int KeyOverhead = 32;

    private readonly StringBuilder _key = new();
    private int _remainingKeyBudget = KeyBudget;

    public bool IsVersionlessObject()
    {
        ReadObject(1, Scope.Root);
        return NextToken() == -1;
    }

    private enum Scope
    {
        Other,
        Root,
        Overlay,
        Placements,
    }

    private void ReadObject(int depth, Scope scope)
    {
        Require(depth <= MaxDepth && NextToken() == '{');
        reader.Read();
        int parentBudget = _remainingKeyBudget;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (NextToken() != '}')
        {
            Require(reader.Peek() == '"');
            ReadString(isKey: true);
            string name = _key.ToString();
            Require(scope != Scope.Root || !name.Equals("schemaVersion", StringComparison.OrdinalIgnoreCase));
            if (names.Add(name))
            {
                _remainingKeyBudget -= name.Length + KeyOverhead;
            }
            else
            {
                Require(scope == Scope.Placements);
            }

            Require(NextToken() == ':');
            reader.Read();
            Scope childScope = scope switch
            {
                Scope.Root when name.Equals("overlay", StringComparison.OrdinalIgnoreCase) => Scope.Overlay,
                Scope.Overlay when name.Equals("placements", StringComparison.OrdinalIgnoreCase) => Scope.Placements,
                _ => Scope.Other,
            };
            ReadValue(depth, childScope);
            if (NextToken() != ',')
            {
                break;
            }

            reader.Read();
        }

        Require(reader.Read() == '}');
        _remainingKeyBudget = parentBudget;
    }

    private void ReadArray(int depth)
    {
        Require(depth <= MaxDepth);
        reader.Read();
        while (NextToken() != ']')
        {
            ReadValue(depth, Scope.Other);
            if (NextToken() != ',')
            {
                break;
            }

            reader.Read();
        }

        Require(reader.Read() == ']');
    }

    private void ReadValue(int depth, Scope scope)
    {
        switch (NextToken())
        {
            case '{':
                ReadObject(depth + 1, scope);
                break;
            case '[':
                ReadArray(depth + 1);
                break;
            case '"':
                ReadString(isKey: false);
                break;
            case 't':
                ReadLiteral("true");
                break;
            case 'f':
                ReadLiteral("false");
                break;
            case 'n':
                ReadLiteral("null");
                break;
            default:
                ReadNumber();
                break;
        }
    }

    private void ReadLiteral(string literal)
    {
        foreach (char ch in literal)
        {
            Require(reader.Read() == ch);
        }
    }

    private void ReadNumber()
    {
        ReadIf('-');
        if (!ReadIf('0'))
        {
            ReadDigits();
        }

        if (ReadIf('.'))
        {
            ReadDigits();
        }

        if (ReadIf('e') || ReadIf('E'))
        {
            if (!ReadIf('+'))
            {
                ReadIf('-');
            }

            ReadDigits();
        }
    }

    private void ReadDigits()
    {
        Require(reader.Peek() is >= '0' and <= '9');
        do
        {
            reader.Read();
        }
        while (reader.Peek() is >= '0' and <= '9');
    }

    private void ReadString(bool isKey)
    {
        reader.Read(); // opening quote
        if (isKey)
        {
            _key.Clear();
        }

        bool needsLowSurrogate = false;
        int ch;
        while ((ch = reader.Read()) != '"')
        {
            Require(ch >= 0x20);
            if (ch == '\\')
            {
                ch = ReadEscape();
            }

            Require(needsLowSurrogate == (ch is >= 0xDC00 and <= 0xDFFF));
            needsLowSurrogate = ch is >= 0xD800 and <= 0xDBFF;
            if (isKey)
            {
                Require(_key.Length + KeyOverhead < _remainingKeyBudget);
                _key.Append((char)ch);
            }
        }

        Require(!needsLowSurrogate && (!isKey || _remainingKeyBudget >= KeyOverhead));
    }

    private int ReadEscape() => reader.Read() switch
    {
        '"' => '"',
        '\\' => '\\',
        '/' => '/',
        'b' => '\b',
        'f' => '\f',
        'n' => '\n',
        'r' => '\r',
        't' => '\t',
        'u' => ReadHexUnit(),
        _ => throw InvalidLegacy(),
    };

    private int ReadHexUnit()
    {
        int value = 0;
        for (int unit = 0; unit < 4; unit++)
        {
            int ch = reader.Read();
            int digit = ch switch
            {
                >= '0' and <= '9' => ch - '0',
                >= 'a' and <= 'f' => ch - 'a' + 10,
                >= 'A' and <= 'F' => ch - 'A' + 10,
                _ => throw InvalidLegacy(),
            };
            value = (value << 4) | digit;
        }

        return value;
    }

    private int NextToken()
    {
        while (true)
        {
            int token = reader.Peek();
            switch (token)
            {
                case ' ' or '\t' or '\n' or '\r':
                    reader.Read();
                    break;
                case '/':
                    ReadComment();
                    break;
                default:
                    return token;
            }
        }
    }

    private void ReadComment()
    {
        reader.Read();
        if (ReadIf('/'))
        {
            while (reader.Peek() is not (-1 or '\r' or '\n'))
            {
                reader.Read();
            }

            return;
        }

        Require(ReadIf('*'));
        int ch;
        while ((ch = reader.Read()) != -1)
        {
            if (ch == '*' && ReadIf('/'))
            {
                return;
            }
        }

        throw InvalidLegacy();
    }

    private bool ReadIf(char expected)
    {
        if (reader.Peek() != expected)
        {
            return false;
        }

        reader.Read();
        return true;
    }

    private static void Require(bool condition)
    {
        if (!condition)
        {
            throw InvalidLegacy();
        }
    }

    private static SettingsFormatException InvalidLegacy() => new("Oversized settings file has no verified legacy schema.");
}
