using System.Collections;
using System.Text.RegularExpressions;

namespace SubFloat.Core.Settings;

/// <summary>
/// Brings loaded settings into range in place: clamps numbers, resets unknown enum values and missing
/// sections to defaults, clears URLs that are not plain http(s) URLs, and drops list entries that cannot be used.
/// Never throws on bad data.
/// </summary>
public static partial class SettingsValidator
{
    private static readonly string[] UiLanguages = ["vi", "en"];

    /// <summary>Corrects <paramref name="settings"/> and returns the JSON paths that were changed.</summary>
    public static SettingsCorrections Validate(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var corrections = new SettingsCorrections();
        var defaults = new AppSettings();

        settings.Ui = Section(settings.Ui, "ui", corrections);
        ValidateUi(settings.Ui, defaults.Ui, corrections);
        settings.Captions = Section(settings.Captions, "captions", corrections);
        ValidateCaptions(settings.Captions, defaults.Captions, corrections);
        settings.Overlay = Section(settings.Overlay, "overlay", corrections);
        ValidateOverlay(settings.Overlay, defaults.Overlay, corrections);
        settings.Audio = Section(settings.Audio, "audio", corrections);
        ValidateAudio(settings.Audio, defaults.Audio, corrections);
        settings.Languages = Section(settings.Languages, "languages", corrections);
        ValidateLanguages(settings.Languages, defaults.Languages, corrections);
        settings.Asr = Section(settings.Asr, "asr", corrections);
        ValidateAsr(settings.Asr, defaults.Asr, corrections);
        settings.Translation = Section(settings.Translation, "translation", corrections);
        ValidateTranslation(settings.Translation, defaults.Translation, corrections);
        settings.Compute = Section(settings.Compute, "compute", corrections);
        ValidateCompute(settings.Compute, defaults.Compute, corrections);
        settings.Hotkeys = Section(settings.Hotkeys, "hotkeys", corrections);
        ValidateHotkeys(settings.Hotkeys, defaults.Hotkeys, corrections);
        settings.History = Section(settings.History, "history", corrections);
        settings.History.RetentionDays = Clamp(
            settings.History.RetentionDays, SettingsLimits.MinRetentionDays, SettingsLimits.MaxRetentionDays, "history.retentionDays", corrections);
        settings.Privacy = Section(settings.Privacy, "privacy", corrections);
        settings.LicenceAcceptances = Section(settings.LicenceAcceptances, "licenceAcceptances", corrections);
        ValidateLicences(settings.LicenceAcceptances, corrections);

        return corrections;
    }

    private static void ValidateUi(UiSettings ui, UiSettings defaults, SettingsCorrections corrections)
    {
        string language = (ui.Language ?? "").Trim().ToLowerInvariant();
        ui.Language = Text(ui.Language, Array.IndexOf(UiLanguages, language) >= 0 ? language : defaults.Language, "ui.language", corrections);
        ui.Theme = Defined(ui.Theme, defaults.Theme, "ui.theme", corrections);
        ui.ReducedMotion = Defined(ui.ReducedMotion, defaults.ReducedMotion, "ui.reducedMotion", corrections);
    }

    private static void ValidateCaptions(CaptionSettings captions, CaptionSettings defaults, SettingsCorrections corrections)
    {
        captions.Mode = Defined(captions.Mode, defaults.Mode, "captions.mode", corrections);
        // Unrecognized visualStyle tokens fall back to Custom, not the Minimal property default, so a corrupt
        // value keeps the stored plate, outline, and shadow fields effective. Omitted JSON never reaches this
        // branch: the property initializer is already Minimal, which is a defined member.
        captions.VisualStyle = Defined(captions.VisualStyle, CaptionVisualStyle.Custom, "captions.visualStyle", corrections);
        captions.FontFamily = Required(captions.FontFamily, defaults.FontFamily, "captions.fontFamily", corrections);
        // Legacy default token. It used to resolve to the bundled Be Vietnam Pro stack, and users could not
        // store a real Segoe UI Variable face under this name. Map it so upgrades keep Be Vietnam Pro.
        if (string.Equals(captions.FontFamily, "Segoe UI Variable", StringComparison.OrdinalIgnoreCase))
        {
            captions.FontFamily = CaptionSettings.BundledFontFamily;
            corrections.Add("captions.fontFamily");
        }
        captions.FontSize = Clamp(
            captions.FontSize, SettingsLimits.MinFontSize, SettingsLimits.MaxFontSize, defaults.FontSize, "captions.fontSize", corrections);
        captions.BackgroundMode = Defined(captions.BackgroundMode, defaults.BackgroundMode, "captions.backgroundMode", corrections);
        captions.PlateOpacity = Clamp(
            captions.PlateOpacity, SettingsLimits.MinPlateOpacity, SettingsLimits.MaxPlateOpacity, defaults.PlateOpacity, "captions.plateOpacity", corrections);
        captions.AutoHideSilenceSeconds = ClampAutoHideSilence(captions.AutoHideSilenceSeconds, corrections);
        captions.MaxLines = Clamp(captions.MaxLines, SettingsLimits.MinMaxLines, SettingsLimits.MaxMaxLines, "captions.maxLines", corrections);
    }

    private static int ClampAutoHideSilence(int value, SettingsCorrections corrections)
    {
        int result = value switch
        {
            <= SettingsLimits.AutoHideSilenceOff => SettingsLimits.AutoHideSilenceOff,
            < SettingsLimits.MinAutoHideSilenceSeconds => SettingsLimits.MinAutoHideSilenceSeconds,
            > SettingsLimits.MaxAutoHideSilenceSeconds => SettingsLimits.MaxAutoHideSilenceSeconds,
            _ => value,
        };
        if (result != value)
        {
            corrections.Add("captions.autoHideSilenceSeconds");
        }

        return result;
    }

    private static void ValidateOverlay(OverlaySettings overlay, OverlaySettings defaults, SettingsCorrections corrections)
    {
        overlay.Preset = Defined(overlay.Preset, defaults.Preset, "overlay.preset", corrections);
        overlay.MonitorId = Optional(overlay.MonitorId, "overlay.monitorId", corrections);
        overlay.Placements = Section(overlay.Placements, "overlay.placements", corrections);

        var fallback = new OverlayPlacement();
        foreach (string monitor in overlay.Placements.Keys.ToArray())
        {
            OverlayPlacement? placement = overlay.Placements[monitor];
            if (placement is null || string.IsNullOrWhiteSpace(monitor))
            {
                overlay.Placements.Remove(monitor);
                corrections.Add("overlay.placements");
                continue;
            }

            placement.X = Clamp(placement.X, SettingsLimits.MinPlacement, SettingsLimits.MaxPlacement, fallback.X, "overlay.placements", corrections);
            placement.Y = Clamp(placement.Y, SettingsLimits.MinPlacement, SettingsLimits.MaxPlacement, fallback.Y, "overlay.placements", corrections);
        }
    }

    private static void ValidateAudio(AudioSettings audio, AudioSettings defaults, SettingsCorrections corrections)
    {
        audio.Source = Defined(audio.Source, defaults.Source, "audio.source", corrections);
        audio.DeviceId = Optional(audio.DeviceId, "audio.deviceId", corrections);
        audio.ProcessName = Optional(audio.ProcessName, "audio.processName", corrections);
        if (audio.ProcessId is <= 0)
        {
            audio.ProcessId = null;
            corrections.Add("audio.processId");
        }
    }

    private static void ValidateLanguages(LanguageSettings languages, LanguageSettings defaults, SettingsCorrections corrections)
    {
        string source = NormaliseLanguage(languages.Source);
        languages.Source = Text(languages.Source, IsLanguageCode(source) ? source : defaults.Source, "languages.source", corrections);

        string target = NormaliseLanguage(languages.Target);
        bool usableTarget = IsLanguageCode(target) && target != LanguageSettings.AutoDetect;
        languages.Target = Text(languages.Target, usableTarget ? target : defaults.Target, "languages.target", corrections);
    }

    private static void ValidateAsr(AsrSettings asr, AsrSettings defaults, SettingsCorrections corrections)
    {
        asr.ModelId = Required(asr.ModelId, defaults.ModelId, "asr.modelId", corrections);
        asr.VadEndMs = Clamp(asr.VadEndMs, SettingsLimits.MinVadEndMs, SettingsLimits.MaxVadEndMs, "asr.vadEndMs", corrections);
        if (asr.Threads is < SettingsLimits.MinAsrThreads or > SettingsLimits.MaxAsrThreads)
        {
            asr.Threads = defaults.Threads;
            corrections.Add("asr.threads");
        }
    }

    private static void ValidateTranslation(TranslationSettings translation, TranslationSettings defaults, SettingsCorrections corrections)
    {
        translation.Provider = Defined(translation.Provider, defaults.Provider, "translation.provider", corrections);
        translation.OfflineTier = Defined(translation.OfflineTier, defaults.OfflineTier, "translation.offlineTier", corrections);
        translation.ModelId = Required(translation.ModelId, defaults.ModelId, "translation.modelId", corrections);
        translation.Endpoint = Section(translation.Endpoint, "translation.endpoint", corrections);
        translation.Endpoint.Preset = Defined(translation.Endpoint.Preset, defaults.Endpoint.Preset, "translation.endpoint.preset", corrections);
        translation.Endpoint.Region = Defined(translation.Endpoint.Region, defaults.Endpoint.Region, "translation.endpoint.region", corrections);
        translation.Endpoint.ResolvedRegion = Defined(translation.Endpoint.ResolvedRegion, defaults.Endpoint.ResolvedRegion, "translation.endpoint.resolvedRegion", corrections);
        translation.Endpoint.BaseUrl = Url(translation.Endpoint.BaseUrl, "translation.endpoint.baseUrl", corrections);
        translation.Endpoint.Model = Text(translation.Endpoint.Model, (translation.Endpoint.Model ?? "").Trim(), "translation.endpoint.model", corrections);
        translation.Glossary = Section(translation.Glossary, "translation.glossary", corrections);

        int before = translation.Glossary.Count;
        translation.Glossary.RemoveAll(entry => entry is null || string.IsNullOrWhiteSpace(entry.Source));
        if (translation.Glossary.Count != before)
        {
            corrections.Add("translation.glossary");
        }

        foreach (GlossaryEntry entry in translation.Glossary)
        {
            entry.Source = Text(entry.Source, entry.Source.Trim(), "translation.glossary", corrections);
            entry.Target = Text(entry.Target, (entry.Target ?? "").Trim(), "translation.glossary", corrections);
        }
    }

    private static void ValidateCompute(ComputeSettings compute, ComputeSettings defaults, SettingsCorrections corrections)
    {
        compute.Mode = Defined(compute.Mode, defaults.Mode, "compute.mode", corrections);
        compute.GpuProbe = Section(compute.GpuProbe, "compute.gpuProbe", corrections);
        compute.GpuProbe.Result = Defined(compute.GpuProbe.Result, defaults.GpuProbe.Result, "compute.gpuProbe.result", corrections);
    }

    private static void ValidateHotkeys(HotkeySettings hotkeys, HotkeySettings defaults, SettingsCorrections corrections)
    {
        // Null means "never set" and takes the default; an empty string is a deliberately unbound action.
        hotkeys.ShowHideCaptions = Gesture(hotkeys.ShowHideCaptions, defaults.ShowHideCaptions, "hotkeys.showHideCaptions", corrections);
        hotkeys.ToggleLock = Gesture(hotkeys.ToggleLock, defaults.ToggleLock, "hotkeys.toggleLock", corrections);
        hotkeys.CycleMode = Gesture(hotkeys.CycleMode, defaults.CycleMode, "hotkeys.cycleMode", corrections);
        hotkeys.PauseResume = Gesture(hotkeys.PauseResume, defaults.PauseResume, "hotkeys.pauseResume", corrections);
    }

    private static void ValidateLicences(List<LicenceAcceptance> licences, SettingsCorrections corrections)
    {
        int before = licences.Count;
        licences.RemoveAll(licence => licence is null || string.IsNullOrWhiteSpace(licence.ModelId));
        if (licences.Count != before)
        {
            corrections.Add("licenceAcceptances");
        }

        foreach (LicenceAcceptance licence in licences)
        {
            licence.Licence = Text(licence.Licence, licence.Licence ?? "", "licenceAcceptances", corrections);
            licence.LicenceUrl = Url(licence.LicenceUrl, "licenceAcceptances", corrections);
        }
    }

    private static string NormaliseLanguage(string? code) => (code ?? "").Trim().ToLowerInvariant();

    private static bool IsLanguageCode(string code) => LanguageCodePattern().IsMatch(code);

    // BCP 47 shape only (e.g. "vi", "zh-hans"); whether the catalog offers the language is checked by the catalog.
    [GeneratedRegex("^[a-z]{2,3}(-[a-z0-9]{2,8})*$|^auto$", RegexOptions.CultureInvariant)]
    private static partial Regex LanguageCodePattern();

    private static T Section<T>(T? value, string path, SettingsCorrections corrections)
        where T : class, new()
    {
        if (value is not null)
        {
            return value;
        }

        corrections.Add(path);
        return new T();
    }

    private static TEnum Defined<TEnum>(TEnum value, TEnum fallback, string path, SettingsCorrections corrections)
        where TEnum : struct, Enum
    {
        if (Enum.IsDefined(value))
        {
            return value;
        }

        corrections.Add(path);
        return fallback;
    }

    private static double Clamp(double value, double min, double max, double fallback, string path, SettingsCorrections corrections)
    {
        double result = double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
        if (!result.Equals(value))
        {
            corrections.Add(path);
        }

        return result;
    }

    private static int Clamp(int value, int min, int max, string path, SettingsCorrections corrections)
    {
        int result = Math.Clamp(value, min, max);
        if (result != value)
        {
            corrections.Add(path);
        }

        return result;
    }

    private static string Text(string? value, string result, string path, SettingsCorrections corrections)
    {
        if (!string.Equals(value, result, StringComparison.Ordinal))
        {
            corrections.Add(path);
        }

        return result;
    }

    private static string Required(string? value, string fallback, string path, SettingsCorrections corrections)
    {
        string trimmed = (value ?? "").Trim();
        return Text(value, trimmed.Length > 0 ? trimmed : fallback, path, corrections);
    }

    // A URL that is not a plain http(s) URL is cleared rather than repaired: whatever made it invalid (user-info,
    // a query, a fragment, no scheme) may be a credential, and none of it is kept.
    private static string Url(string? value, string path, SettingsCorrections corrections)
    {
        string trimmed = (value ?? "").Trim();
        return Text(value, SettingsUrl.IsAllowed(trimmed) ? trimmed : "", path, corrections);
    }

    private static string Gesture(string? value, string fallback, string path, SettingsCorrections corrections)
    {
        return Text(value, value is null ? fallback : value.Trim(), path, corrections);
    }

    private static string? Optional(string? value, string path, SettingsCorrections corrections)
    {
        if (value is null)
        {
            return null;
        }

        string trimmed = value.Trim();
        string? result = trimmed.Length > 0 ? trimmed : null;
        if (!string.Equals(value, result, StringComparison.Ordinal))
        {
            corrections.Add(path);
        }

        return result;
    }
}

/// <summary>JSON paths that <see cref="SettingsValidator"/> changed, in the order it changed them.</summary>
public sealed class SettingsCorrections : IReadOnlyList<string>
{
    private readonly List<string> _paths = [];

    public int Count => _paths.Count;

    public string this[int index] => _paths[index];

    public IEnumerator<string> GetEnumerator() => _paths.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    internal void Add(string path) => _paths.Add(path);
}
