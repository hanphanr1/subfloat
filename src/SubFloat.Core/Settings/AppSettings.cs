using System.Text.Json;
using System.Text.Json.Serialization;

namespace SubFloat.Core.Settings;

/// <summary>
/// Base of every settings object: JSON members this version does not know are kept here and written back,
/// so a file touched by a newer build loses nothing when an older build saves it.
/// </summary>
public abstract class SettingsNode
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

/// <summary>
/// The whole persisted settings document (<c>settings.json</c>). It never holds a secret:
/// keys live in <see cref="ISecretStore"/>.
/// </summary>
public sealed class AppSettings : SettingsNode
{
    /// <summary>Schema written by this build. Bump it together with a new step in <see cref="SettingsMigrator"/>.</summary>
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public UiSettings Ui { get; set; } = new();

    public CaptionSettings Captions { get; set; } = new();

    public OverlaySettings Overlay { get; set; } = new();

    public AudioSettings Audio { get; set; } = new();

    public LanguageSettings Languages { get; set; } = new();

    public AsrSettings Asr { get; set; } = new();

    public TranslationSettings Translation { get; set; } = new();

    public ComputeSettings Compute { get; set; } = new();

    public HotkeySettings Hotkeys { get; set; } = new();

    public HistorySettings History { get; set; } = new();

    public PrivacySettings Privacy { get; set; } = new();

    /// <summary>Model licences the user accepted before downloading, newest last.</summary>
    public List<LicenceAcceptance> LicenceAcceptances { get; set; } = [];
}

public sealed class UiSettings : SettingsNode
{
    /// <summary>UI language code: <c>vi</c> or <c>en</c>.</summary>
    public string Language { get; set; } = "vi";

    public ThemePreference Theme { get; set; } = ThemePreference.Dark;

    public ReducedMotionPreference ReducedMotion { get; set; } = ReducedMotionPreference.System;
}

public sealed class CaptionSettings : SettingsNode
{
    public CaptionMode Mode { get; set; } = CaptionMode.Dual;

    /// <summary>Caption font; the bundled default falls back to the system fonts of SPEC §5.1.</summary>
    public string FontFamily { get; set; } = "Be Vietnam Pro";

    /// <summary>Translation line size in DIPs at 1080p (source line is 0.8×). Range 16–64.</summary>
    public double FontSize { get; set; } = 28;

    /// <summary>Caption plate opacity, 0–1.</summary>
    public double PlateOpacity { get; set; } = 0.72;

    public bool Outline { get; set; } = true;

    /// <summary>Lines per language, 1–2.</summary>
    public int MaxLines { get; set; } = 2;

    /// <summary>The outline actually drawn: forced on whenever the plate is too transparent to guarantee contrast.</summary>
    [JsonIgnore]
    public bool EffectiveOutline => Outline || PlateOpacity < SettingsLimits.ForcedOutlineBelowPlateOpacity;
}

public sealed class OverlaySettings : SettingsNode
{
    /// <summary>Locked = click-through with no frame.</summary>
    public bool Locked { get; set; } = true;

    public OverlayPreset Preset { get; set; } = OverlayPreset.BottomCenter;

    /// <summary>Monitor the overlay was last shown on; <c>null</c> = primary monitor.</summary>
    public string? MonitorId { get; set; }

    /// <summary>Dragged position per monitor id, used when <see cref="Preset"/> is <see cref="OverlayPreset.Custom"/>.</summary>
    public Dictionary<string, OverlayPlacement> Placements { get; set; } = [];
}

/// <summary>
/// Centre of the overlay as a fraction (0–1) of the monitor's work area, so it survives resolution and DPI changes.
/// </summary>
public sealed class OverlayPlacement : SettingsNode
{
    public double X { get; set; } = 0.5;

    public double Y { get; set; } = 0.9;
}

public sealed class AudioSettings : SettingsNode
{
    public AudioSourceKind Source { get; set; } = AudioSourceKind.System;

    /// <summary>Endpoint id for the microphone source; <c>null</c> = the default device.</summary>
    public string? DeviceId { get; set; }

    /// <summary>Last chosen process for the application source; re-matched by <see cref="ProcessName"/> after a restart.</summary>
    public int? ProcessId { get; set; }

    public string? ProcessName { get; set; }

    public bool IncludeChildren { get; set; } = true;
}

public sealed class LanguageSettings : SettingsNode
{
    public const string AutoDetect = "auto";

    /// <summary>Spoken language code, or <see cref="AutoDetect"/>.</summary>
    public string Source { get; set; } = AutoDetect;

    public string Target { get; set; } = "vi";
}

public sealed class AsrSettings : SettingsNode
{
    public string ModelId { get; set; } = "whisper-base";

    /// <summary>Silence that ends a speech segment, 300–800 ms.</summary>
    public int VadEndMs { get; set; } = 500;
}

public sealed class TranslationSettings : SettingsNode
{
    public TranslationProvider Provider { get; set; } = TranslationProvider.Local;

    /// <summary>Local translation model id from the model catalog.</summary>
    public string ModelId { get; set; } = "qwen2.5-1.5b-instruct-q4km";

    /// <summary>OpenAI-compatible API endpoint. Its key is in <see cref="ISecretStore"/> under <see cref="SecretNames.TranslationApiKey"/>.</summary>
    public TranslationEndpoint Endpoint { get; set; } = new();

    /// <summary>The user agreed that text leaves this device for a non-loopback endpoint.</summary>
    public bool ConsentGiven { get; set; }

    public List<GlossaryEntry> Glossary { get; set; } = [];
}

public sealed class TranslationEndpoint : SettingsNode
{
    public string BaseUrl { get; set; } = "";

    public string Model { get; set; } = "";
}

public sealed class GlossaryEntry : SettingsNode
{
    public string Source { get; set; } = "";

    public string Target { get; set; } = "";
}

public sealed class ComputeSettings : SettingsNode
{
    public ComputeMode Mode { get; set; } = ComputeMode.Auto;

    /// <summary>Result of the last child-process GPU probe; invalid once the runtime fingerprint changes.</summary>
    public GpuProbeRecord GpuProbe { get; set; } = new();
}

public sealed class GpuProbeRecord : SettingsNode
{
    public GpuProbeResult Result { get; set; } = GpuProbeResult.Unknown;

    /// <summary>Runtime + driver identity the probe ran against.</summary>
    public string? RuntimeFingerprint { get; set; }

    public DateTimeOffset? ProbedAt { get; set; }

    /// <summary>Short reason shown to the user (exit code, timeout). Never transcript text.</summary>
    public string? Detail { get; set; }
}

/// <summary>Global hotkey gestures (parsed by the hotkey layer). An empty string means unbound.</summary>
public sealed class HotkeySettings : SettingsNode
{
    public string ShowHideCaptions { get; set; } = "Ctrl+Alt+C";

    public string ToggleLock { get; set; } = "Ctrl+Alt+L";

    public string CycleMode { get; set; } = "Ctrl+Alt+M";

    public string PauseResume { get; set; } = "Ctrl+Alt+P";
}

public sealed class HistorySettings : SettingsNode
{
    public bool Enabled { get; set; } = true;

    /// <summary>Sessions older than this are purged, 1–365 days.</summary>
    public int RetentionDays { get; set; } = 30;
}

public sealed class PrivacySettings : SettingsNode
{
    /// <summary>Include transcript text in log files (for bug reports only).</summary>
    public bool LogTranscripts { get; set; }
}

public sealed class LicenceAcceptance : SettingsNode
{
    public string ModelId { get; set; } = "";

    /// <summary>Licence name as shown on the licence screen, e.g. <c>MIT</c>.</summary>
    public string Licence { get; set; } = "";

    public string LicenceUrl { get; set; } = "";

    public DateTimeOffset AcceptedAt { get; set; }
}
