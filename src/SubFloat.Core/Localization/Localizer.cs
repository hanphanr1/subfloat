using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Resources;

namespace SubFloat.Core.Localization;

/// <summary>
/// Provides runtime-switchable localized strings backed by embedded .resx resource areas.
/// </summary>
public sealed class Localizer
{
    private const string ResourceNamespacePrefix = "SubFloat.Core.Localization.Resources.";

    private readonly ConcurrentDictionary<string, ResourceManager> _managers = new(StringComparer.Ordinal);
    private volatile CultureInfo _currentCulture = CultureInfo.GetCultureInfo("vi");

    public event EventHandler? CultureChanged;

    public CultureInfo CurrentCulture => _currentCulture;

    public string this[string area, string key] => GetString(area, key);

    public void SetCulture(string cultureName)
    {
        if (string.IsNullOrWhiteSpace(cultureName))
        {
            throw new ArgumentException("Culture name cannot be empty.", nameof(cultureName));
        }

        SetCulture(CultureInfo.GetCultureInfo(cultureName));
    }

    public void SetCulture(CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);

        if (string.Equals(_currentCulture.Name, culture.Name, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _currentCulture = culture;
        CultureChanged?.Invoke(this, EventArgs.Empty);
    }

    public string GetString(string area, string key) => GetString(area, key, _currentCulture);

    public string Format(string area, string key, params object[] args)
    {
        var culture = _currentCulture;
        var template = GetString(area, key, culture);
        return string.Format(culture, template, args);
    }

    private string GetString(string area, string key, CultureInfo culture)
    {
        if (string.IsNullOrWhiteSpace(area))
        {
            throw new ArgumentException("Area cannot be empty.", nameof(area));
        }

        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Key cannot be empty.", nameof(key));
        }

        var manager = _managers.GetOrAdd(
            area,
            static a => new ResourceManager($"{ResourceNamespacePrefix}{a}", typeof(CoreAssembly).Assembly));

        return manager.GetString(key, culture)
            ?? throw new MissingManifestResourceException(
                $"Missing localization key '{key}' in area '{area}' for culture '{culture.Name}'.");
    }
}
