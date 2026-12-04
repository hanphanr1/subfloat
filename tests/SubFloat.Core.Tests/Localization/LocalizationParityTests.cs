using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Resources;
using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace SubFloat.Core.Tests.Localization;

public sealed class LocalizationParityTests
{
    private const string ResourcePrefix = "SubFloat.Core.Localization.Resources.";
    private const string ResourceSuffix = ".resources";
    private const string ViResourceSuffix = ".vi.resources";

    private static readonly HashSet<string> IdenticalAllowlist = new(StringComparer.Ordinal)
    {
        "AppName",
    };

    private static readonly Regex StrictPlaceholderRegex =
        new(@"(?<!\{)(?:\{\{)*\{(\d+) *(?:, *-?\d+ *)?(?::[^{}]*)?\}", RegexOptions.Compiled);

    [Fact]
    public void AllAreas_HaveCompleteValidParityBetweenEnglishAndVietnamese()
    {
        var assembly = typeof(CoreAssembly).Assembly;
        var enCulture = CultureInfo.InvariantCulture;
        var viCulture = CultureInfo.GetCultureInfo("vi");

        var enAreas = DiscoverAreas(assembly.GetManifestResourceNames(), ResourceSuffix);
        var viSatellite = assembly.GetSatelliteAssembly(viCulture);
        var viAreas = DiscoverAreas(viSatellite.GetManifestResourceNames(), ViResourceSuffix);

        Assert.NotEmpty(enAreas);
        Assert.Equal(enAreas, viAreas);

        foreach (var area in enAreas)
        {
            var manager = new ResourceManager($"{ResourcePrefix}{area}", assembly);
            using var enSet = manager.GetResourceSet(enCulture, createIfNotExists: true, tryParents: false);
            using var viSet = manager.GetResourceSet(viCulture, createIfNotExists: true, tryParents: false);

            Assert.NotNull(enSet);
            Assert.NotNull(viSet);

            var enDict = ToDictionary(enSet!);
            var viDict = ToDictionary(viSet!);

            Assert.NotEmpty(enDict);

            // Every key in en must exist and be non-empty in vi, and vice-versa
            foreach (var (key, enVal) in enDict)
            {
                Assert.False(string.IsNullOrWhiteSpace(enVal), $"[{area}.{key}] en value is empty.");
                Assert.True(viDict.TryGetValue(key, out var viVal), $"[{area}.{key}] missing in vi.");
                Assert.False(string.IsNullOrWhiteSpace(viVal), $"[{area}.{key}] vi value is empty.");

                AssertNoEmoji(enVal, area, key, "en");
                AssertNoEmoji(viVal!, area, key, "vi");

                var (enMinArgs, enPlaceholders) = ParseAndExtractPlaceholders(enVal, area, key, "en");
                var (viMinArgs, viPlaceholders) = ParseAndExtractPlaceholders(viVal!, area, key, "vi");
                Assert.Equal(enMinArgs, viMinArgs);
                Assert.Equal(enPlaceholders, viPlaceholders);

                if (!IdenticalAllowlist.Contains(key))
                {
                    Assert.NotEqual(enVal, viVal);
                }
            }

            foreach (var key in viDict.Keys)
            {
                Assert.True(enDict.ContainsKey(key), $"[{area}.{key}] exists in vi but missing in en.");
            }
        }
    }

    [Theory]
    [InlineData("Downloading {0oops}")]
    [InlineData("Unclosed {0")]
    [InlineData("Stray } brace")]
    public void TemplateValidator_RejectsMalformedFormatStrings(string invalidTemplate)
    {
        Assert.Throws<FormatException>(() => CompositeFormat.Parse(invalidTemplate));
    }

    [Fact]
    public void PlaceholderExtractor_CapturesSpacedIndicesAndNormalizesLeadingZeros()
    {
        var (enMinArgs, enPlaceholders) = ParseAndExtractPlaceholders("Downloading model {0 }...", "Common", "Test", "en");
        var (viMinArgs, viPlaceholders) = ParseAndExtractPlaceholders("Đang tải mô hình {1 }...", "Common", "Test", "vi");
        var (paddedMinArgs, paddedPlaceholders) = ParseAndExtractPlaceholders("Downloading model {00}...", "Common", "Test", "en");

        Assert.Equal(1, enMinArgs);
        Assert.Equal(new[] { 0 }, enPlaceholders);
        Assert.Equal(2, viMinArgs);
        Assert.Equal(new[] { 1 }, viPlaceholders);
        Assert.NotEqual(enMinArgs, viMinArgs);
        Assert.NotEqual(enPlaceholders, viPlaceholders);
        Assert.Equal(enMinArgs, paddedMinArgs);
        Assert.Equal(enPlaceholders, paddedPlaceholders);
    }

    [Theory]
    [InlineData("\u23F0", true)]  // Alarm clock
    [InlineData("\u231A", true)]  // Watch
    [InlineData("\u25B6", true)]  // Play button
    [InlineData("\u2B50", true)]  // Star
    [InlineData("\U0001F600", true)] // Grinning face
    [InlineData("Đang tải mô hình {0}…", false)]
    [InlineData("Download model — ±50 ms", false)]
    public void EmojiDetector_CatchesBmpAndSmpEmojiWithoutFlaggingCopy(string text, bool expectedHasEmoji)
    {
        bool detected = text.EnumerateRunes().Any(r => IsEmojiCodePoint(r.Value));
        Assert.Equal(expectedHasEmoji, detected);
    }

    private static string[] DiscoverAreas(string[] manifestNames, string suffix)
    {
        return manifestNames
            .Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal)
                     && n.EndsWith(suffix, StringComparison.Ordinal))
            .Select(n => n.Substring(
                ResourcePrefix.Length,
                n.Length - ResourcePrefix.Length - suffix.Length))
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
    }

    private static Dictionary<string, string> ToDictionary(ResourceSet set)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in set)
        {
            if (entry.Key is string key && entry.Value is string value)
            {
                dict[key] = value;
            }
        }

        return dict;
    }

    private static (int MinimumArgumentCount, int[] Placeholders) ParseAndExtractPlaceholders(string value, string area, string key, string culture)
    {
        // Validate exact runtime string.Format syntax first (rejects e.g. "{0oops}", stray braces).
        CompositeFormat? parsed = null;
        try
        {
            parsed = CompositeFormat.Parse(value);
        }
        catch (FormatException ex)
        {
            Assert.Fail($"[{area}.{key}] ({culture}) has invalid format template '{value}': {ex.Message}");
        }

        int[] placeholders = StrictPlaceholderRegex
            .Matches(value)
            .Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))
            .OrderBy(x => x)
            .ToArray();

        return (parsed!.MinimumArgumentCount, placeholders);
    }

    private static void AssertNoEmoji(string value, string area, string key, string culture)
    {
        foreach (var rune in value.EnumerateRunes())
        {
            Assert.False(
                IsEmojiCodePoint(rune.Value),
                $"[{area}.{key}] ({culture}) contains emoji code point U+{rune.Value:X4}.");
        }
    }

    private static bool IsEmojiCodePoint(int cp) =>
        (cp >= 0x1F000 && cp <= 0x1FAFF) ||
        (cp >= 0x2600 && cp <= 0x27BF) ||
        (cp >= 0x231A && cp <= 0x231B) ||
        (cp >= 0x23E9 && cp <= 0x23F3) ||
        (cp >= 0x23F8 && cp <= 0x23FA) ||
        (cp >= 0x25AA && cp <= 0x25AB) ||
        cp == 0x25B6 ||
        cp == 0x25C0 ||
        (cp >= 0x25FB && cp <= 0x25FE) ||
        (cp >= 0x2934 && cp <= 0x2935) ||
        (cp >= 0x2B05 && cp <= 0x2B07) ||
        (cp >= 0x2B1B && cp <= 0x2B1C) ||
        cp == 0x2B50 ||
        cp == 0x2B55 ||
        cp == 0x3030 ||
        cp == 0x303D ||
        cp == 0x3297 ||
        cp == 0x3299 ||
        cp == 0x20E3 ||
        cp == 0xFE0F ||
        cp == 0x200D;
}
