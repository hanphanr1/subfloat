using System.Globalization;

namespace SubFloat.App.Design;

/// <summary>An sRGB colour with 8-bit alpha, red, green and blue channels.</summary>
public readonly record struct SrgbColor(byte A, byte R, byte G, byte B)
{
    public bool IsOpaque => A == byte.MaxValue;

    public string ToHex() => A == byte.MaxValue
        ? $"#{R:X2}{G:X2}{B:X2}"
        : $"#{A:X2}{R:X2}{G:X2}{B:X2}";
}

/// <summary>
/// WCAG 2.1 sRGB luminance, alpha compositing, contrast ratio and HSL hue helpers.
/// Kept independent of WPF types so token-contract tests run deterministically on both Linux and Windows.
/// </summary>
public static class ColorContrast
{
    /// <summary>Minimum WCAG AA contrast ratio for normal body text.</summary>
    public const double MinimumTextContrast = 4.5;

    /// <summary>Minimum WCAG AA contrast ratio for large text and non-text UI components.</summary>
    public const double MinimumUiContrast = 3.0;

    /// <summary>Parses a XAML hex colour (<c>#RGB</c>, <c>#ARGB</c>, <c>#RRGGBB</c> or <c>#AARRGGBB</c>).</summary>
    public static SrgbColor ParseHex(string hex)
    {
        if (!TryParseHex(hex, out SrgbColor color))
        {
            throw new FormatException($"Invalid hex colour '{hex}'.");
        }

        return color;
    }

    public static bool TryParseHex(string? hex, out SrgbColor color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(hex))
        {
            return false;
        }

        ReadOnlySpan<char> span = hex.AsSpan().Trim();
        if (span.Length == 0 || span[0] != '#')
        {
            return false;
        }

        ReadOnlySpan<char> digits = span[1..];
        switch (digits.Length)
        {
            case 3:
                if (TryParseNibble(digits[0], out byte r3) &&
                    TryParseNibble(digits[1], out byte g3) &&
                    TryParseNibble(digits[2], out byte b3))
                {
                    color = new SrgbColor(255, (byte)(r3 * 17), (byte)(g3 * 17), (byte)(b3 * 17));
                    return true;
                }

                return false;

            case 4:
                if (TryParseNibble(digits[0], out byte a4) &&
                    TryParseNibble(digits[1], out byte r4) &&
                    TryParseNibble(digits[2], out byte g4) &&
                    TryParseNibble(digits[3], out byte b4))
                {
                    color = new SrgbColor((byte)(a4 * 17), (byte)(r4 * 17), (byte)(g4 * 17), (byte)(b4 * 17));
                    return true;
                }

                return false;

            case 6:
                if (byte.TryParse(digits[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r6) &&
                    byte.TryParse(digits[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g6) &&
                    byte.TryParse(digits[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b6))
                {
                    color = new SrgbColor(255, r6, g6, b6);
                    return true;
                }

                return false;

            case 8:
                if (byte.TryParse(digits[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte a8) &&
                    byte.TryParse(digits[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r8) &&
                    byte.TryParse(digits[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g8) &&
                    byte.TryParse(digits[6..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b8))
                {
                    color = new SrgbColor(a8, r8, g8, b8);
                    return true;
                }

                return false;

            default:
                return false;
        }
    }

    /// <summary>Alpha-composites <paramref name="foreground"/> over an opaque <paramref name="background"/>.</summary>
    public static SrgbColor CompositeOver(SrgbColor foreground, SrgbColor background, double? opacityOverride = null)
    {
        double alpha = opacityOverride ?? (foreground.A / 255.0);
        alpha = Math.Clamp(alpha, 0.0, 1.0);
        double inv = 1.0 - alpha;

        byte r = (byte)Math.Round((foreground.R * alpha) + (background.R * inv), MidpointRounding.AwayFromZero);
        byte g = (byte)Math.Round((foreground.G * alpha) + (background.G * inv), MidpointRounding.AwayFromZero);
        byte b = (byte)Math.Round((foreground.B * alpha) + (background.B * inv), MidpointRounding.AwayFromZero);
        return new SrgbColor(255, r, g, b);
    }

    /// <summary>WCAG 2.1 relative luminance in [0, 1].</summary>
    public static double RelativeLuminance(SrgbColor color)
    {
        double r = Linearize(color.R / 255.0);
        double g = Linearize(color.G / 255.0);
        double b = Linearize(color.B / 255.0);
        return (0.2126 * r) + (0.7152 * g) + (0.0722 * b);
    }

    /// <summary>WCAG 2.1 contrast ratio in [1, 21]. Semi-transparent foregrounds are composited over the background.</summary>
    public static double ContrastRatio(SrgbColor foreground, SrgbColor background)
    {
        SrgbColor effectiveForeground = foreground.IsOpaque ? foreground : CompositeOver(foreground, background);
        double l1 = RelativeLuminance(effectiveForeground);
        double l2 = RelativeLuminance(background);
        double lighter = Math.Max(l1, l2);
        double darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    /// <summary>Returns HSL hue in [0, 360) and saturation in [0, 1] for accent-hue enforcement.</summary>
    public static (double HueDegrees, double Saturation) ToHslHueAndSaturation(SrgbColor color)
    {
        double r = color.R / 255.0;
        double g = color.G / 255.0;
        double b = color.B / 255.0;

        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double delta = max - min;
        if (delta <= 1e-6)
        {
            return (0.0, 0.0);
        }

        double lightness = (max + min) / 2.0;
        double saturation = delta / (1.0 - Math.Abs((2.0 * lightness) - 1.0));

        double hue;
        if (Math.Abs(max - r) <= 1e-6)
        {
            hue = 60.0 * (((g - b) / delta) % 6.0);
        }
        else if (Math.Abs(max - g) <= 1e-6)
        {
            hue = 60.0 * (((b - r) / delta) + 2.0);
        }
        else
        {
            hue = 60.0 * (((r - g) / delta) + 4.0);
        }

        if (hue < 0.0)
        {
            hue += 360.0;
        }

        return (hue, saturation);
    }

    private static double Linearize(double channel) =>
        channel <= 0.04045
            ? channel / 12.92
            : Math.Pow((channel + 0.055) / 1.055, 2.4);

    private static bool TryParseNibble(char c, out byte value)
    {
        if (c is >= '0' and <= '9')
        {
            value = (byte)(c - '0');
            return true;
        }

        if (c is >= 'a' and <= 'f')
        {
            value = (byte)(c - 'a' + 10);
            return true;
        }

        if (c is >= 'A' and <= 'F')
        {
            value = (byte)(c - 'A' + 10);
            return true;
        }

        value = 0;
        return false;
    }
}
