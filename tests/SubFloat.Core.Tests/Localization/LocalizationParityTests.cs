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

    private static readonly HashSet<string> IdenticalAllowlist = new(StringComparer.Ordinal)
    {
        "AppName",
    };

    private static readonly Regex PlaceholderRegex = new(@"(?<!\{)(?:\{\{)*\{(\d+)(?:[^{}]*)\}", RegexOptions.Compiled);

    [Fact]
    public void AllAreas_HaveCompleteValidParityBetweenEnglishAndVietnamese()
    {
        var assembly = typeof(CoreAssembly).Assembly;
        var areaNames = assembly
            .GetManifestResourceNames()
            .Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal)
                     && n.EndsWith(ResourceSuffix, StringComparison.Ordinal))
            .Select(n => n.Substring(
                ResourcePrefix.Length,
                n.Length - ResourcePrefix.Length - ResourceSuffix.Length))
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        Assert.NotEmpty(areaNames);

        var enCulture = CultureInfo.InvariantCulture;
        var viCulture = CultureInfo.GetCultureInfo("vi");

        foreach (var area in areaNames)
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

                var enPlaceholders = ExtractPlaceholders(enVal);
                var viPlaceholders = ExtractPlaceholders(viVal!);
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

    private static string[] ExtractPlaceholders(string value)
    {
        return PlaceholderRegex
            .Matches(value)
            .Select(m => m.Groups[1].Value)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();
    }

    private static void AssertNoEmoji(string value, string area, string key, string culture)
    {
        foreach (var rune in value.EnumerateRunes())
        {
            var cp = rune.Value;
            var isEmoji =
                (cp >= 0x1F1E6 && cp <= 0x1F1FF) ||
                (cp >= 0x1F300 && cp <= 0x1FAFF) ||
                (cp >= 0x2600 && cp <= 0x27BF) ||
                cp == 0x20E3 ||
                cp == 0xFE0F ||
                cp == 0x200D;

            Assert.False(isEmoji, $"[{area}.{key}] ({culture}) contains emoji code point U+{cp:X4}.");
        }
    }
}
