using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace SubFloat.App.Tests.Design;

/// <summary>
/// Automated XAML linter enforcing SPEC §5.4 ship gate items 2, 3, 4 and 10:
/// no raw colours, font sizes, radii, durations, thicknesses or raw resource literals outside <c>Design/</c>;
/// radii strictly in {6, 8, 10, 16}; spacing on the 4 px scale; zero emoji (including character references);
/// zero animations over 300 ms, zero <c>From</c> values, and zero animated layout properties.
/// </summary>
public static partial class XamlTokenLinter
{
    public static readonly double[] AllowedRadii = [6.0, 8.0, 10.0, 16.0];
    public static readonly TimeSpan MaxAnimationDuration = TimeSpan.FromMilliseconds(300);

    private static readonly HashSet<string> RawResourceElements = new(StringComparer.Ordinal)
    {
        "Color",
        "SolidColorBrush",
        "Thickness",
        "CornerRadius",
        "Duration",
        "KeySpline",
        "Double",
        "TimeSpan",
    };

    private static readonly HashSet<string> ColorAttributes = new(StringComparer.Ordinal)
    {
        "Background",
        "Foreground",
        "BorderBrush",
        "Fill",
        "Stroke",
        "Color",
        "CaretBrush",
        "SelectionBrush",
        "MouseOverBackground",
        "MouseOverBorderBrush",
        "PressedForeground",
        "PressedBackground",
        "PressedBorderBrush",
    };

    private static readonly HashSet<string> ThicknessAttributes = new(StringComparer.Ordinal)
    {
        "Margin",
        "Padding",
        "BorderThickness",
        "StrokeThickness",
    };

    private static readonly HashSet<string> SpacingOnlyAttributes = new(StringComparer.Ordinal)
    {
        "Margin",
        "Padding",
    };

    private static readonly HashSet<string> LayoutProperties = new(StringComparer.Ordinal)
    {
        "Width",
        "Height",
        "MinWidth",
        "MinHeight",
        "MaxWidth",
        "MaxHeight",
        "Margin",
        "Padding",
        "Left",
        "Top",
        "Canvas.Left",
        "Canvas.Top",
    };

    private static readonly HashSet<string> NonLayoutThicknessAllowlistKeys = new(StringComparer.Ordinal)
    {
        "Border.Thickness.None",
        "Border.Thickness.Hairline",
        "Border.Thickness.Focus",
        "Overlay.UnlockedBorderThickness",
    };

    private static readonly HashSet<string> Non4PxDoubleAllowlistKeyPrefixes = new(StringComparer.Ordinal)
    {
        "Type.",
        "Overlay.",
        "Motion.",
        "Border.Thickness.",
        "Layout.FocusRingThickness",
    };

    public static IReadOnlyList<string> LintDirectory(string appRoot)
    {
        List<string> violations = [];
        foreach (string file in Directory.EnumerateFiles(appRoot, "*.xaml", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(appRoot, file).Replace('\\', '/');
            if (relative.StartsWith("obj/", StringComparison.OrdinalIgnoreCase)
                || relative.StartsWith("bin/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            bool isDesignFile = relative.StartsWith("Design/", StringComparison.OrdinalIgnoreCase);
            string content = File.ReadAllText(file);
            violations.AddRange(LintXaml(content, relative, isDesignFile));
        }

        return violations;
    }

    public static IReadOnlyList<string> LintXaml(string xaml, string relativePath, bool isDesignFile)
    {
        List<string> violations = [];
        XDocument doc = XDocument.Parse(xaml, LoadOptions.SetLineInfo);

        CheckDocumentForEmoji(doc, relativePath, violations);

        foreach (XElement element in doc.Descendants())
        {
            string localName = element.Name.LocalName;
            string? resourceKey = element.Attributes()
                .FirstOrDefault(a => a.Name.LocalName == "Key")?.Value;

            // Gate item 2: forbid raw token/primitive resource elements outside Design/.
            if (!isDesignFile && RawResourceElements.Contains(localName))
            {
                violations.Add($"{relativePath}: raw <{localName}> resource literal outside Design/.");
            }

            // Gate item 10: animations everywhere (both inside and outside Design/).
            if (IsAnimationElement(localName))
            {
                CheckAnimationElement(element, relativePath, isDesignFile, violations);
            }

            if (localName == "Duration" && TryParseDuration(element.Value.Trim(), out TimeSpan durVal))
            {
                if (durVal > MaxAnimationDuration)
                {
                    violations.Add($"{relativePath}: Duration resource '{resourceKey}' is {durVal.TotalMilliseconds:0} ms (> 300 ms).");
                }
            }

            // Gate item 3: CornerRadius element anywhere.
            if (localName == "CornerRadius")
            {
                CheckCornerRadiusValue(element.Value.Trim(), relativePath, resourceKey ?? localName, violations);
            }

            // Gate item 3: Thickness element range check everywhere (exempting hairline/focus keys inside Design/).
            if (localName == "Thickness")
            {
                if (!isDesignFile || resourceKey is null || !NonLayoutThicknessAllowlistKeys.Contains(resourceKey))
                {
                    CheckThicknessOn4PxScale(element.Value.Trim(), relativePath, resourceKey ?? localName, allowBorderSizes: false, violations);
                }
            }

            if (localName == "Double" && isDesignFile && resourceKey is not null)
            {
                bool isSpacingOrLayout = (resourceKey.StartsWith("Space.", StringComparison.Ordinal)
                    || resourceKey.StartsWith("Layout.", StringComparison.Ordinal))
                    && !Non4PxDoubleAllowlistKeyPrefixes.Any(p => resourceKey.StartsWith(p, StringComparison.Ordinal));
                if (isSpacingOrLayout && double.TryParse(element.Value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double dVal))
                {
                    if (!IsOn4PxScale(dVal))
                    {
                        violations.Add($"{relativePath}: spacing/layout token '{resourceKey}'={dVal} is not on the 4 px scale.");
                    }
                }
            }

            // Check property-element text values, e.g. <Border.Background>#FF0000</Border.Background>
            // and <Setter Property="Background"><Setter.Value>#FF0000</Setter.Value></Setter>.
            if (localName.Contains('.', StringComparison.Ordinal) && !element.HasElements)
            {
                string directText = element.Value.Trim();
                if (!string.IsNullOrEmpty(directText))
                {
                    if (string.Equals(localName, "Setter.Value", StringComparison.Ordinal))
                    {
                        string? setterProp = element.Parent?.Attribute("Property")?.Value;
                        if (setterProp is not null)
                        {
                            CheckAttributeOrSetter(setterProp, directText, element.Parent!.Name.LocalName, relativePath, isDesignFile, violations);
                        }
                    }
                    else
                    {
                        CheckAttributeOrSetter(localName, directText, localName, relativePath, isDesignFile, violations);
                    }
                }
            }

            // Check Setter elements inside styles (including owner-qualified Property="Border.CornerRadius").
            if (localName == "Setter")
            {
                string? prop = element.Attribute("Property")?.Value;
                string? val = element.Attribute("Value")?.Value;
                if (prop is not null && val is not null)
                {
                    CheckAttributeOrSetter(prop, val, localName, relativePath, isDesignFile, violations);
                }
            }

            foreach (XAttribute attr in element.Attributes())
            {
                if (attr.IsNamespaceDeclaration)
                {
                    continue;
                }

                string attrName = attr.Name.LocalName;
                string attrValue = attr.Value;

                // Gate item 10: Storyboard.TargetProperty may appear on <Storyboard> itself or any child timeline.
                if (string.Equals(TrailingPropertyName(attrName), "TargetProperty", StringComparison.Ordinal))
                {
                    CheckAnimatedTargetProperty(attrValue, relativePath, violations);
                }

                CheckAttributeOrSetter(attrName, attrValue, localName, relativePath, isDesignFile, violations);
            }
        }

        return violations;
    }

    private static void CheckAttributeOrSetter(
        string rawName,
        string value,
        string ownerElementLocalName,
        string relativePath,
        bool isDesignFile,
        List<string> violations)
    {
        string name = TrailingPropertyName(rawName);
        string trimmed = value.Trim();

        if (name == "CornerRadius")
        {
            if (IsMarkupExtension(trimmed))
            {
                return;
            }

            if (!isDesignFile)
            {
                violations.Add($"{relativePath}: raw CornerRadius='{trimmed}' on '{rawName}' outside Design/.");
            }

            CheckCornerRadiusValue(trimmed, relativePath, rawName, violations);
            return;
        }

        if (name is "Duration" or "KeyTime")
        {
            if (IsMarkupExtension(trimmed))
            {
                return;
            }

            if (!isDesignFile)
            {
                violations.Add($"{relativePath}: raw {name}='{trimmed}' outside Design/.");
            }

            if (TryParseDuration(trimmed, out TimeSpan dur) && dur > MaxAnimationDuration)
            {
                violations.Add($"{relativePath}: {name}='{trimmed}' exceeds 300 ms.");
            }

            return;
        }

        if (name == "FontSize")
        {
            if (IsMarkupExtension(trimmed))
            {
                return;
            }

            if (!isDesignFile)
            {
                violations.Add($"{relativePath}: raw FontSize='{trimmed}' on '{rawName}' outside Design/.");
            }

            return;
        }

        bool isPenThickness = name == "Thickness"
            && (string.Equals(ownerElementLocalName, "Pen", StringComparison.Ordinal)
                || rawName.EndsWith(".Thickness", StringComparison.Ordinal));

        if (ThicknessAttributes.Contains(name) || isPenThickness)
        {
            if (IsMarkupExtension(trimmed))
            {
                return;
            }

            if (!isDesignFile)
            {
                violations.Add($"{relativePath}: raw {rawName}='{trimmed}' outside Design/.");
            }
            else if (SpacingOnlyAttributes.Contains(name))
            {
                CheckThicknessOn4PxScale(trimmed, relativePath, rawName, allowBorderSizes: false, violations);
            }

            return;
        }

        if (ColorAttributes.Contains(name))
        {
            if (IsMarkupExtension(trimmed))
            {
                return;
            }

            if (!isDesignFile && LooksLikeRawColor(trimmed))
            {
                violations.Add($"{relativePath}: raw colour {rawName}='{trimmed}' outside Design/.");
            }
        }
    }

    private static void CheckAnimationElement(
        XElement element,
        string relativePath,
        bool isDesignFile,
        List<string> violations)
    {
        string localName = element.Name.LocalName;
        if (element.Attribute("From") is not null)
        {
            violations.Add($"{relativePath}: {localName} specifies 'From' (breaks interruptibility; SPEC §5.1).");
        }

        XAttribute? durationAttr = element.Attribute("Duration");
        if (durationAttr is not null && !IsMarkupExtension(durationAttr.Value.Trim()))
        {
            if (TryParseDuration(durationAttr.Value.Trim(), out TimeSpan duration) && duration > MaxAnimationDuration)
            {
                violations.Add($"{relativePath}: {localName} has Duration='{durationAttr.Value}' (> 300 ms).");
            }
        }

        foreach (XElement keyFrame in element.Descendants())
        {
            XAttribute? keyTime = keyFrame.Attribute("KeyTime");
            if (keyTime is null)
            {
                continue;
            }

            string trimmed = keyTime.Value.Trim();
            if (IsMarkupExtension(trimmed))
            {
                continue;
            }

            if (!isDesignFile)
            {
                violations.Add($"{relativePath}: {keyFrame.Name.LocalName} has raw KeyTime='{trimmed}' outside Design/.");
            }

            if (TryParseDuration(trimmed, out TimeSpan kt) && kt > MaxAnimationDuration)
            {
                violations.Add($"{relativePath}: {keyFrame.Name.LocalName} has KeyTime='{trimmed}' (> 300 ms).");
            }
        }
    }

    private static void CheckAnimatedTargetProperty(string targetProperty, string relativePath, List<string> violations)
    {
        string cleaned = targetProperty.Trim().Trim('(', ')');
        foreach (string layoutProp in LayoutProperties)
        {
            if (string.Equals(cleaned, layoutProp, StringComparison.Ordinal)
                || cleaned.EndsWith("." + layoutProp, StringComparison.Ordinal))
            {
                violations.Add($"{relativePath}: animation targets layout property '{targetProperty}' (SPEC §5.4 gate item 10).");
            }
        }
    }

    private static void CheckCornerRadiusValue(string raw, string relativePath, string context, List<string> violations)
    {
        string[] parts = raw.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            violations.Add($"{relativePath}: empty CornerRadius on '{context}'.");
            return;
        }

        foreach (string part in parts)
        {
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
            {
                violations.Add($"{relativePath}: unparseable CornerRadius '{raw}' on '{context}'.");
                return;
            }

            if (!AllowedRadii.Contains(value))
            {
                violations.Add($"{relativePath}: CornerRadius component {value} on '{context}' is not in {{6, 8, 10, 16}}.");
            }
        }
    }

    private static void CheckThicknessOn4PxScale(
        string raw,
        string relativePath,
        string context,
        bool allowBorderSizes,
        List<string> violations)
    {
        string[] parts = raw.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries);
        foreach (string part in parts)
        {
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
            {
                continue;
            }

            double abs = Math.Abs(value);
            if (allowBorderSizes && (abs == 1.0 || abs == 2.0))
            {
                continue;
            }

            if (!IsOn4PxScale(abs))
            {
                violations.Add($"{relativePath}: thickness component {value} on '{context}' is not on the 4 px scale.");
            }
        }
    }

    /// <summary>
    /// Scans parsed attribute values and text nodes so XML character references (e.g. <c>&amp;#x1F534;</c>)
    /// are decoded before checking for forbidden emoji code points.
    /// </summary>
    private static void CheckDocumentForEmoji(XDocument doc, string relativePath, List<string> violations)
    {
        foreach (XElement element in doc.Descendants())
        {
            foreach (XAttribute attr in element.Attributes())
            {
                if (attr.IsNamespaceDeclaration)
                {
                    continue;
                }

                if (TryFindEmoji(attr.Value, out int cp))
                {
                    violations.Add($"{relativePath}: forbidden emoji code point U+{cp:X4} in attribute '{attr.Name.LocalName}' (SPEC §5.4 gate item 4).");
                    return;
                }
            }

            foreach (XText textNode in element.Nodes().OfType<XText>())
            {
                if (TryFindEmoji(textNode.Value, out int cp))
                {
                    violations.Add($"{relativePath}: forbidden emoji code point U+{cp:X4} in element '{element.Name.LocalName}' (SPEC §5.4 gate item 4).");
                    return;
                }
            }
        }
    }

    private static bool TryFindEmoji(string text, out int codePoint)
    {
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (IsEmojiCodePoint(rune.Value))
            {
                codePoint = rune.Value;
                return true;
            }
        }

        codePoint = 0;
        return false;
    }

    public static bool IsEmojiCodePoint(int cp) =>
        cp is (>= 0x1F000 and <= 0x1FAFF)
        or (>= 0x2300 and <= 0x23FF)
        or (>= 0x2600 and <= 0x27BF)
        or (>= 0x2B00 and <= 0x2BFF)
        or 0x20E3
        or 0xFE0F
        or 0x200D;

    private static string TrailingPropertyName(string name)
    {
        int dot = name.LastIndexOf('.');
        return dot >= 0 && dot + 1 < name.Length ? name[(dot + 1)..] : name;
    }

    private static bool IsOn4PxScale(double value) => Math.Abs(value % 4.0) < 1e-6;

    private static bool IsMarkupExtension(string value) =>
        value.StartsWith('{') && value.EndsWith('}');

    private static bool IsAnimationElement(string localName) =>
        localName.EndsWith("Animation", StringComparison.Ordinal)
        || localName.EndsWith("AnimationUsingKeyFrames", StringComparison.Ordinal);

    private static bool LooksLikeRawColor(string value)
    {
        if (value.StartsWith('#'))
        {
            return true;
        }

        return NamedColorRegex().IsMatch(value);
    }

    public static bool TryParseDuration(string raw, out TimeSpan duration)
    {
        duration = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(raw)
            || string.Equals(raw, "Automatic", StringComparison.OrdinalIgnoreCase)
            || string.Equals(raw, "Forever", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return TimeSpan.TryParse(raw, CultureInfo.InvariantCulture, out duration);
    }

    [GeneratedRegex("^[A-Za-z]{3,25}$", RegexOptions.CultureInvariant)]
    private static partial Regex NamedColorRegex();
}
