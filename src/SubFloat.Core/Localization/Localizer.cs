using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Resources;

namespace SubFloat.Core.Localization;

/// <summary>
/// Provides runtime-switchable localized strings backed by embedded .resx resource areas.
/// </summary>
public sealed class Localizer
{
    private const string ResourceNamespacePrefix = "SubFloat.Core.Localization.Resources.";

    private static readonly HashSet<string> KnownCultures = new(
        CultureInfo.GetCultures(CultureTypes.AllCultures)
            .Select(c => c.Name)
            .Where(static name => name.Length > 0),
        StringComparer.OrdinalIgnoreCase);

    public static CultureInfo DefaultCulture { get; } = CultureInfo.GetCultureInfo("vi");

    private readonly ConcurrentDictionary<string, ResourceManager> _managers = new(StringComparer.Ordinal);
    private readonly Lock _cultureGate = new();
    private volatile CultureInfo _currentCulture = DefaultCulture;

    public event EventHandler? CultureChanged;

    public CultureInfo CurrentCulture => _currentCulture;

    public string this[string area, string key] => GetString(area, key);

    public void SetCulture(string cultureName)
    {
        if (string.IsNullOrWhiteSpace(cultureName))
        {
            throw new ArgumentException("Culture name cannot be empty.", nameof(cultureName));
        }

        string trimmed = cultureName.Trim();
        if (!KnownCultures.Contains(trimmed))
        {
            throw new CultureNotFoundException(nameof(cultureName), $"Unknown culture '{trimmed}'.");
        }

        SetCulture(CultureInfo.GetCultureInfo(trimmed));
    }

    public void SetCulture(CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);

        if (culture.Name.Length > 0 && !KnownCultures.Contains(culture.Name))
        {
            throw new CultureNotFoundException(nameof(culture), $"Unknown culture '{culture.Name}'.");
        }

        lock (_cultureGate)
        {
            if (string.Equals(_currentCulture.Name, culture.Name, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _currentCulture = culture;
            // Deliver under the culture gate so subscribers always observe transitions in strict order.
            CultureChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Resolves a localized string for <paramref name="area"/> and <paramref name="key"/> in the current culture,
    /// falling back to the neutral English resource and finally an empty string without throwing or leaking key names.
    /// </summary>
    public string GetString(string area, string key) => GetString(area, key, _currentCulture);

    public string Format(string area, string key, params object?[]? args)
    {
        var culture = _currentCulture;
        var template = GetString(area, key, culture);
        if (template.Length == 0)
        {
            return string.Empty;
        }

        if (args is null)
        {
            return template;
        }

        try
        {
            return string.Format(culture, template, args);
        }
        catch (FormatException)
        {
            return template;
        }
    }

    private string GetString(string area, string key, CultureInfo culture)
    {
        if (string.IsNullOrWhiteSpace(area) || string.IsNullOrWhiteSpace(key))
        {
            return string.Empty;
        }

        var manager = _managers.GetOrAdd(
            area,
            static a => new ResourceManager($"{ResourceNamespacePrefix}{a}", typeof(CoreAssembly).Assembly));

        try
        {
            return manager.GetString(key, culture)
                ?? manager.GetString(key, CultureInfo.InvariantCulture)
                ?? string.Empty;
        }
        catch (MissingManifestResourceException)
        {
            return string.Empty;
        }
    }
}
