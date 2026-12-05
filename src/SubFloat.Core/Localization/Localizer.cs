using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Resources;

namespace SubFloat.Core.Localization;

/// <summary>
/// Event data for <see cref="Localizer.CultureChanged"/> carrying the newly active culture and a strictly increasing
/// transition version so subscribers running outside the culture lock can ignore stale notifications.
/// </summary>
public sealed class CultureChangedEventArgs(CultureInfo culture, long version) : EventArgs
{
    public CultureInfo Culture { get; } = culture;

    public long Version { get; } = version;
}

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
    private long _cultureVersion;

    /// <summary>
    /// Raised after <see cref="CurrentCulture"/> switches to a different culture.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This event is invoked outside the internal culture lock after <see cref="CurrentCulture"/> has already updated.
    /// Subscribers must ignore events whose <see cref="CultureChangedEventArgs.Version"/> is not greater than the last
    /// applied version: arrival order across subscribers can differ (including delivering stale notifications last)
    /// when a handler calls <see cref="SetCulture(string)"/> or <see cref="SetCulture(CultureInfo)"/>, or when multiple
    /// threads switch cultures concurrently.
    /// </para>
    /// <para>
    /// Standard multicast invocation semantics apply: a throwing handler skips later handlers for that notification,
    /// <see cref="CurrentCulture"/> has already switched, and the internal culture lock is not held.
    /// </para>
    /// </remarks>
    public event EventHandler<CultureChangedEventArgs>? CultureChanged;

    public CultureInfo CurrentCulture => _currentCulture;

    public string this[string area, string key] => GetString(area, key);

    /// <summary>
    /// Switches <see cref="CurrentCulture"/> to the specified culture by name.
    /// </summary>
    /// <remarks>
    /// Any known non-invariant system culture (<see cref="CultureTypes.AllCultures"/>, excluding
    /// <see cref="CultureInfo.InvariantCulture"/> and empty names) is accepted so future catalogs can add languages
    /// without changing validation. Cultures without dedicated translations fall back to neutral English resources.
    /// </remarks>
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

    /// <summary>
    /// Switches <see cref="CurrentCulture"/> to the specified <see cref="CultureInfo"/>.
    /// </summary>
    /// <remarks>
    /// Rejects <see cref="CultureInfo.InvariantCulture"/>, cultures with an empty name, and unknown cultures with
    /// <see cref="CultureNotFoundException"/> without changing <see cref="CurrentCulture"/>, advancing the transition
    /// version, or raising <see cref="CultureChanged"/>. Any other known system culture
    /// (<see cref="CultureTypes.AllCultures"/>) is accepted so future catalogs can add languages; cultures without
    /// dedicated translations fall back to neutral English resources.
    /// </remarks>
    public void SetCulture(CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);

        if (string.IsNullOrWhiteSpace(culture.Name) || !KnownCultures.Contains(culture.Name))
        {
            throw new CultureNotFoundException(nameof(culture), $"Unknown culture '{culture.Name}'.");
        }

        long version;
        lock (_cultureGate)
        {
            if (string.Equals(_currentCulture.Name, culture.Name, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _currentCulture = culture;
            version = ++_cultureVersion;
        }

        // Raised outside _cultureGate so handlers cannot deadlock against another thread calling SetCulture
        // (for example via Dispatcher.Invoke). Subscribers can compare args.Version to ignore stale events.
        CultureChanged?.Invoke(this, new CultureChangedEventArgs(culture, version));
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
