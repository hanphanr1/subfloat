using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace SubFloat.App.Tests.Design;

/// <summary>
/// Automated XAML linter enforcing SPEC §5.4 ship gate items 2, 3, 4 and 10:
/// no raw colours, font sizes, radii, durations, thicknesses or raw resource literals outside <c>Design/</c>;
/// no raw animation/keyframe colour/thickness/point values or unbounded timeline timing (<c>RepeatBehavior</c>,
/// <c>SpeedRatio</c>, <c>AutoReverse</c>, <c>BeginTime</c>); radii strictly in {6, 8, 10, 16}; spacing on the
/// 4 px scale; zero emoji (including character references); zero animations over 300 ms, zero <c>From</c>
/// values, and zero animated layout properties.
/// </summary>
public static partial class XamlTokenLinter
{
    public static readonly double[] AllowedRadii = [6.0, 8.0, 10.0, 16.0];
    public static readonly TimeSpan MaxAnimationDuration = TimeSpan.FromMilliseconds(300);

    private static readonly HashSet<string> ForeverRepeatAllowlistKeys = new(StringComparer.Ordinal)
    {
        // Reserved for an explicitly documented spinner storyboard stopped when hidden.
    };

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
        "FontSize",
        "BorderThickness",
        "LayoutTransform",
        "StrokeThickness",
    };

    private static readonly HashSet<string> NonLayoutThicknessAllowlistKeys = new(StringComparer.Ordinal)
    {
        "Border.Thickness.None",
        "Border.Thickness.Hairline",
        "Border.Thickness.Focus",
        "Overlay.UnlockedBorderThickness",
    };

    private static readonly HashSet<string> OverlayCornerRadiusAllowlistKeys = new(StringComparer.Ordinal)
    {
        // P0-F premium overlay plate uses a 12 px rounded corner token inside Design/Layout.xaml.
        "Radius.OverlayPlate",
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

            // Gate items 2 & 10: animations and keyframes everywhere.
            if (IsAnimationElement(localName))
            {
                CheckAnimationElement(element, relativePath, isDesignFile, violations);
            }
            else if (IsKeyFrameElement(localName))
            {
                CheckAnimationValueAttributes(element, relativePath, isDesignFile, violations);
            }

            if (localName == "Duration" && TryParseDuration(element.Value.Trim(), out TimeSpan durVal))
            {
                if (durVal > MaxAnimationDuration)
                {
                    violations.Add($"{relativePath}: Duration resource '{resourceKey}' is {durVal.TotalMilliseconds:0} ms (> 300 ms).");
                }
            }

            // Gate item 3: CornerRadius element anywhere (allowlisting the Design/ overlay plate token).
            if (localName == "CornerRadius")
            {
                if (!isDesignFile || resourceKey is null || !OverlayCornerRadiusAllowlistKeys.Contains(resourceKey))
                {
                    CheckCornerRadiusValue(element.Value.Trim(), relativePath, resourceKey ?? localName, violations);
                }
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

            // Check property-element text values, e.g. <Border.Background>#FF0000</Border.Background>,
            // <Storyboard.TargetProperty>Width</Storyboard.TargetProperty>,
            // and <Setter Property="Background"><Setter.Value>#FF0000</Setter.Value></Setter>.
            if (localName.Contains('.', StringComparison.Ordinal) && !element.HasElements)
            {
                string directText = element.Value.Trim();
                if (!string.IsNullOrEmpty(directText))
                {
                    string trailing = TrailingPropertyName(localName);
                    if (string.Equals(trailing, "TargetProperty", StringComparison.Ordinal))
                    {
                        CheckAnimatedTargetProperty(directText, relativePath, violations);
                    }
                    else if (string.Equals(localName, "Setter.Value", StringComparison.Ordinal))
                    {
                        string? setterProp = element.Parent?.Attribute("Property")?.Value;
                        if (setterProp is not null)
                        {
                            CheckAttributeOrSetter(setterProp, directText, element.Parent!.Name.LocalName, relativePath, isDesignFile, violations);
                        }
                    }
                    else if (trailing is "To" or "By" or "Value"
                             && element.Parent is not null
                             && (IsAnimationElement(element.Parent.Name.LocalName) || IsKeyFrameElement(element.Parent.Name.LocalName)))
                    {
                        CheckAnimationValue(element.Parent.Name.LocalName, trailing, directText, relativePath, isDesignFile, violations);
                    }
                    else
                    {
                        CheckTimelineTimingProperty(element, localName, directText, relativePath, isDesignFile, violations);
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

                CheckTimelineTimingProperty(element, attrName, attrValue, relativePath, isDesignFile, violations);
                CheckAttributeOrSetter(attrName, attrValue, localName, relativePath, isDesignFile, violations);
            }
        }

        return violations;
    }

    private static void CheckTimelineTimingProperty(
        XElement element,
        string rawName,
        string value,
        string relativePath,
        bool isDesignFile,
        List<string> violations)
    {
        string name = TrailingPropertyName(rawName);
        string trimmed = value.Trim();

        if (name == "RepeatBehavior")
        {
            if (!isDesignFile)
            {
                if (!string.Equals(trimmed, "1x", StringComparison.OrdinalIgnoreCase))
                {
                    violations.Add($"{relativePath}: RepeatBehavior='{trimmed}' is forbidden outside Design/ (SPEC §5.4 gate item 10 / idle CPU).");
                }
            }
            else if (string.Equals(trimmed, "Forever", StringComparison.OrdinalIgnoreCase))
            {
                string? enclosingKey = FindEnclosingResourceKey(element);
                if (enclosingKey is null || !ForeverRepeatAllowlistKeys.Contains(enclosingKey))
                {
                    violations.Add($"{relativePath}: RepeatBehavior='Forever' on '{enclosingKey ?? element.Name.LocalName}' is not allowlisted.");
                }
            }

            return;
        }

        if (name == "SpeedRatio")
        {
            if (!isDesignFile)
            {
                violations.Add($"{relativePath}: SpeedRatio='{trimmed}' is forbidden outside Design/ (can defeat the 300 ms duration cap).");
            }

            return;
        }

        if (name == "AutoReverse")
        {
            if (!isDesignFile && string.Equals(trimmed, "True", StringComparison.OrdinalIgnoreCase))
            {
                violations.Add($"{relativePath}: AutoReverse='True' is forbidden outside Design/ (doubles effective duration).");
            }

            return;
        }

        if (name == "BeginTime")
        {
            if (IsMarkupExtension(trimmed))
            {
                return;
            }

            if (!isDesignFile)
            {
                violations.Add($"{relativePath}: raw BeginTime='{trimmed}' outside Design/.");
            }

            if (TryParseDuration(trimmed, out TimeSpan begin) && begin > MaxAnimationDuration)
            {
                violations.Add($"{relativePath}: BeginTime='{trimmed}' exceeds 300 ms.");
            }
        }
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

        if (name is "RadiusX" or "RadiusY")
        {
            // Circle/ellipse geometry radii are shape dimensions; icon artwork under Design/Icons.xaml is exempt.
            if (string.Equals(ownerElementLocalName, "EllipseGeometry", StringComparison.Ordinal)
                || (isDesignFile && !string.Equals(ownerElementLocalName, "Rectangle", StringComparison.Ordinal)))
            {
                return;
            }

            if (IsMarkupExtension(trimmed))
            {
                return;
            }

            if (!isDesignFile)
            {
                violations.Add($"{relativePath}: raw {rawName}='{trimmed}' outside Design/.");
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
            if (!isDesignFile && IsRawStaticColorExtension(trimmed))
            {
                violations.Add($"{relativePath}: raw static colour {rawName}='{trimmed}' outside Design/.");
                return;
            }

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

        CheckAnimationValueAttributes(element, relativePath, isDesignFile, violations);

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

    private static void CheckAnimationValueAttributes(
        XElement element,
        string relativePath,
        bool isDesignFile,
        List<string> violations)
    {
        string localName = element.Name.LocalName;
        foreach (string attrName in new[] { "To", "By", "Value" })
        {
            XAttribute? attr = element.Attribute(attrName);
            if (attr is not null)
            {
                CheckAnimationValue(localName, attrName, attr.Value, relativePath, isDesignFile, violations);
            }
        }
    }

    private static void CheckAnimationValue(
        string elementLocalName,
        string propertyName,
        string rawValue,
        string relativePath,
        bool isDesignFile,
        List<string> violations)
    {
        if (isDesignFile)
        {
            return;
        }

        string trimmed = rawValue.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return;
        }

        if (IsRawStaticColorExtension(trimmed))
        {
            violations.Add($"{relativePath}: {elementLocalName}.{propertyName} uses raw static colour '{trimmed}' outside Design/.");
            return;
        }

        if (IsMarkupExtension(trimmed))
        {
            return;
        }

        if (LooksLikeHexOrScRgbColor(trimmed))
        {
            violations.Add($"{relativePath}: {elementLocalName}.{propertyName} uses raw colour literal '{trimmed}' outside Design/.");
            return;
        }

        if (IsColorOrBrushTimeline(elementLocalName) && LooksLikeRawColor(trimmed))
        {
            violations.Add($"{relativePath}: {elementLocalName}.{propertyName} uses raw colour literal '{trimmed}' outside Design/.");
            return;
        }

        if (elementLocalName.Contains("Object", StringComparison.Ordinal))
        {
            violations.Add($"{relativePath}: {elementLocalName}.{propertyName} uses raw literal '{trimmed}' outside Design/ (use {{x:Static ...}} for typed values).");
            return;
        }

        if (IsNonNumericAnimationOrKeyFrame(elementLocalName))
        {
            violations.Add($"{relativePath}: {elementLocalName}.{propertyName} uses raw literal '{trimmed}' outside Design/.");
        }
    }

    private static void CheckAnimatedTargetProperty(string targetProperty, string relativePath, List<string> violations)
    {
        string[] segments = targetProperty.Split(['.', '(', ')', '[', ']', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (string segment in segments)
        {
            if (LayoutProperties.Contains(segment))
            {
                violations.Add($"{relativePath}: animation targets layout property '{targetProperty}' (SPEC §5.4 gate item 10).");
                return;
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

    public static bool IsEmojiCodePoint(int cp)
    {
        // Allow plain text checkmarks (U+2713, U+2714) without false positives.
        if (cp is 0x2713 or 0x2714)
        {
            return false;
        }

        return cp is (>= 0x1F000 and <= 0x1FAFF)
            or (>= 0x2300 and <= 0x23FF)
            or 0x25FD
            or 0x25FE
            or (>= 0x2600 and <= 0x27BF)
            or (>= 0x2B00 and <= 0x2BFF)
            or 0x20E3
            or 0xFE0F
            or 0x200D;
    }

    private static string? FindEnclosingResourceKey(XElement element)
    {
        for (XElement? cur = element; cur is not null; cur = cur.Parent)
        {
            string? key = cur.Attributes().FirstOrDefault(a => a.Name.LocalName == "Key")?.Value;
            if (!string.IsNullOrWhiteSpace(key))
            {
                return key;
            }
        }

        return null;
    }

    private static string TrailingPropertyName(string name)
    {
        int dot = name.LastIndexOf('.');
        return dot >= 0 && dot + 1 < name.Length ? name[(dot + 1)..] : name;
    }

    private static bool IsOn4PxScale(double value) => Math.Abs(value % 4.0) < 1e-6;

    private static bool IsMarkupExtension(string value) =>
        value.StartsWith('{') && value.EndsWith('}');

    private static bool IsRawStaticColorExtension(string value) =>
        IsMarkupExtension(value) && RawStaticColorRegex().IsMatch(value);

    private static bool IsAnimationElement(string localName) =>
        localName.EndsWith("Animation", StringComparison.Ordinal)
        || localName.EndsWith("AnimationUsingKeyFrames", StringComparison.Ordinal);

    private static bool IsKeyFrameElement(string localName) =>
        localName.EndsWith("KeyFrame", StringComparison.Ordinal);

    private static bool IsNonNumericAnimationOrKeyFrame(string localName) =>
        localName.Contains("Color", StringComparison.Ordinal)
        || localName.Contains("Thickness", StringComparison.Ordinal)
        || localName.Contains("Point", StringComparison.Ordinal);

    private static bool IsColorOrBrushTimeline(string localName) =>
        localName.Contains("Color", StringComparison.Ordinal)
        || localName.Contains("Brush", StringComparison.Ordinal);

    private static bool LooksLikeHexOrScRgbColor(string value) =>
        value.StartsWith('#') || value.StartsWith("sc#", StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeRawColor(string value) =>
        LooksLikeHexOrScRgbColor(value) || NamedColorRegex().IsMatch(value);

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

    [GeneratedRegex(@"x:Static\s+(Brushes|Colors)\.", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex RawStaticColorRegex();
}
