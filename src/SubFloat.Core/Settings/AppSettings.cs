using System.Text.Json.Serialization;

namespace SubFloat.Core.Settings;

/// <summary>
/// The whole persisted settings document (<c>settings.json</c>). Only the typed members below are read and written:
/// unknown JSON members are dropped (an allowlist), so nothing but this schema ever reaches the file.
/// It never holds a secret: keys live in <see cref="ISecretStore"/>, referenced by name (see <see cref="SecretNames"/>).
/// </summary>
public sealed class AppSettings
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

public sealed class UiSettings
{
    /// <summary>UI language code: <c>vi</c> or <c>en</c>.</summary>
    public string Language { get; set; } = "vi";

    public ThemePreference Theme { get; set; } = ThemePreference.Dark;

    public ReducedMotionPreference ReducedMotion { get; set; } = ReducedMotionPreference.System;
}

public sealed class CaptionSettings
{
    /// <summary>Bundled OpenType caption font included in the app package (Vietnamese diacritics, stable line box).</summary>
    public const string BundledFontFamily = "Be Vietnam Pro";

    /// <summary>
    /// Default caption font. Same string as <see cref="BundledFontFamily"/> so the font list shows Be Vietnam Pro once,
    /// marked as the default, with Inter, Nunito Sans, and installed faces (including Segoe UI Variable) after it.
    /// </summary>
    public const string DefaultFontFamily = BundledFontFamily;

    /// <summary>Bundled Inter static OpenType caption font (SIL OFL 1.1).</summary>
    public const string BundledInterFontFamily = "Inter";

    /// <summary>Bundled Nunito Sans static OpenType caption font (SIL OFL 1.1).</summary>
    public const string BundledNunitoSansFontFamily = "Nunito Sans";

    public CaptionMode Mode { get; set; } = CaptionMode.Dual;

    /// <summary>Selectable overlay aesthetic preset (Minimal, FrostedGlassPro, Cinematic, or Custom manual controls).</summary>
    public CaptionVisualStyle VisualStyle { get; set; } = CaptionVisualStyle.Minimal;

    /// <summary>Caption font; defaults to bundled <see cref="BundledFontFamily"/> with Segoe UI and CJK fallbacks in the font stack.</summary>
    public string FontFamily { get; set; } = DefaultFontFamily;

    /// <summary>Translation line size in DIPs at 1080p (source line is 0.8×). Range 16–64.</summary>
    public double FontSize { get; set; } = 28;

    /// <summary>Overlay caption plate background style.</summary>
    public OverlayBackgroundMode BackgroundMode { get; set; } = OverlayBackgroundMode.TranslucentDark;

    /// <summary>Caption plate opacity for <see cref="OverlayBackgroundMode.TranslucentDark"/>, 0.00–0.80.</summary>
    public double PlateOpacity { get; set; } = 0.72;

    public bool Outline { get; set; } = true;

    /// <summary>Subtle downward drop shadow alongside text outline for legibility over bright or fast-moving video.</summary>
    public bool SubtleDropShadow { get; set; } = true;

    /// <summary>Disable overlay transitions and animations (completes updates immediately at 0 ms).</summary>
    public bool ReducedMotion { get; set; }

    /// <summary>Seconds of silence before smoothly hiding background and captions (0 = off, 2–30 s; default 6 s).</summary>
    public int AutoHideSilenceSeconds { get; set; } = SettingsLimits.DefaultAutoHideSilenceSeconds;

    /// <summary>Lines per language, 1–2.</summary>
    public int MaxLines { get; set; } = 2;

    /// <summary>The outline actually drawn: forced on in <see cref="CaptionVisualStyle.Minimal"/>, <see cref="OverlayBackgroundMode.None"/>, or when the dark plate is too transparent.</summary>
    [JsonIgnore]
    public bool EffectiveOutline =>
        VisualStyle == CaptionVisualStyle.Minimal
        || Outline
        || (VisualStyle == CaptionVisualStyle.Custom
            && (BackgroundMode == OverlayBackgroundMode.None
                || (BackgroundMode == OverlayBackgroundMode.TranslucentDark && PlateOpacity < SettingsLimits.ForcedOutlineBelowPlateOpacity)));

    /// <summary>The drop shadow actually drawn: forced on in <see cref="CaptionVisualStyle.Minimal"/> and <see cref="OverlayBackgroundMode.None"/> so text reads crisply without a box.</summary>
    [JsonIgnore]
    public bool EffectiveDropShadow =>
        VisualStyle == CaptionVisualStyle.Minimal
        || SubtleDropShadow
        || (VisualStyle == CaptionVisualStyle.Custom && BackgroundMode == OverlayBackgroundMode.None);
}

public sealed class OverlaySettings
{
    /// <summary>Locked = click-through with no frame.</summary>
    public bool Locked { get; set; } = true;

    public OverlayPreset Preset { get; set; } = OverlayPreset.BottomCenter;

    /// <summary>Monitor the overlay was last shown on; <c>null</c> = primary monitor.</summary>
    public string? MonitorId { get; set; }

    private Dictionary<string, OverlayPlacement> _placements = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Dragged position per monitor id, used when <see cref="Preset"/> is <see cref="OverlayPreset.Custom"/>.
    /// Ids differing only in letter case are one entry. On load or assignment, the last of several variants wins.
    /// </summary>
    public Dictionary<string, OverlayPlacement> Placements
    {
        get => _placements;
        set => _placements = value is null || value.Comparer == StringComparer.OrdinalIgnoreCase ? value! : IgnoreCase(value);
    }

    private static Dictionary<string, OverlayPlacement> IgnoreCase(Dictionary<string, OverlayPlacement> placements)
    {
        var result = new Dictionary<string, OverlayPlacement>(placements.Count, StringComparer.OrdinalIgnoreCase);
        foreach ((string monitor, OverlayPlacement placement) in placements)
        {
            result[monitor] = placement;
        }

        return result;
    }
}

/// <summary>
/// Centre of the overlay as a fraction (0–1) of the monitor's work area, so it survives resolution and DPI changes.
/// </summary>
public sealed class OverlayPlacement
{
    public double X { get; set; } = 0.5;

    public double Y { get; set; } = 0.9;
}

public sealed class AudioSettings
{
    public AudioSourceKind Source { get; set; } = AudioSourceKind.System;

    /// <summary>Endpoint id for the microphone source; <c>null</c> = the default device.</summary>
    public string? DeviceId { get; set; }

    /// <summary>Last chosen process for the application source; re-matched by <see cref="ProcessName"/> after a restart.</summary>
    public int? ProcessId { get; set; }

    public string? ProcessName { get; set; }

    public bool IncludeChildren { get; set; } = true;
}

public sealed class LanguageSettings
{
    public const string AutoDetect = "auto";

    /// <summary>Spoken language code, or <see cref="AutoDetect"/>.</summary>
    public string Source { get; set; } = AutoDetect;

    public string Target { get; set; } = "vi";

    /// <summary>
    /// The user chose <see cref="Source"/> (in Setup or Settings). A source nobody chose may be moved to the realtime
    /// default (see <see cref="FirstRunDefaults.PreferStreaming"/>); a chosen one never is.
    /// </summary>
    public bool SourceExplicit { get; set; }
}

public sealed class AsrSettings
{
    public string ModelId { get; set; } = "whisper-small-q5_1";

    /// <summary>Silence that ends a speech segment, 300–800 ms.</summary>
    public int VadEndMs { get; set; } = 500;

    /// <summary>Streaming ASR CPU threads: 0 = auto (1–2 based on physical cores), 1–4 = explicit user override.</summary>
    public int Threads { get; set; }

    /// <summary>Drops standalone English speech fillers (<c>um</c>, <c>uh</c>, <c>er</c>, <c>ah</c>, <c>hmm</c>, <c>mm</c>) from committed captions and finals.</summary>
    public bool HideFillers { get; set; } = true;
}

public sealed class TranslationSettings
{
    public TranslationProvider Provider { get; set; } = TranslationProvider.Local;

    /// <summary>Local translation model id from the model catalog.</summary>
    public string ModelId { get; set; } = "opus-mt-ct2-int8";

    public OfflineTranslationTier OfflineTier { get; set; }

    /// <summary>OpenAI-compatible API endpoint. <see cref="SecretNames.ForTranslationEndpoint"/> selects its key in <see cref="ISecretStore"/>.</summary>
    public TranslationEndpoint Endpoint { get; set; } = new();

    /// <summary>The user agreed that text leaves this device for a non-loopback endpoint.</summary>
    public bool ConsentGiven { get; set; }

    /// <summary>Setup requested an offline pack for the current remote configuration.</summary>
    public bool DownloadOfflineFallback { get; set; }

    public List<GlossaryEntry> Glossary { get; set; } = [];
}

public sealed class TranslationEndpoint
{
    /// <summary>Built-in remote endpoint preset (Custom or MiniMax).</summary>
    public RemoteTranslationPreset Preset { get; set; } = RemoteTranslationPreset.Custom;

    /// <summary>MiniMax endpoint region preference (<see cref="MiniMaxRegion.Auto"/> probes International and China).</summary>
    public MiniMaxRegion Region { get; set; } = MiniMaxRegion.Auto;

    /// <summary>
    /// Cached concrete MiniMax region (<see cref="MiniMaxRegion.International"/> or <see cref="MiniMaxRegion.China"/>)
    /// resolved when <see cref="Region"/> is <see cref="MiniMaxRegion.Auto"/>. <see cref="MiniMaxRegion.Auto"/> means
    /// not yet resolved.
    /// </summary>
    public MiniMaxRegion ResolvedRegion { get; set; } = MiniMaxRegion.Auto;

    /// <summary>
    /// Whether the user explicitly consented to dual-host MiniMax Auto routing
    /// (<c>api.minimax.io</c> and <c>api.minimaxi.com</c>). Pre-upgrade single-host grants leave this
    /// <see langword="false"/> so live caption text is never silently sent to the alternate origin.
    /// </summary>
    public bool DualRegionConsentGiven { get; set; }

    /// <summary>Plain <c>http</c>/<c>https</c> URL without user-info, query or fragment (see <see cref="SettingsUrl"/>); empty = unset.</summary>
    public string BaseUrl { get; set; } = "";

    public string Model { get; set; } = "";

    /// <summary>Use the official MiniMax credential entered during Setup.</summary>
    public bool UseDedicatedMiniMaxAccount { get; set; }
}

public sealed class GlossaryEntry
{
    public string Source { get; set; } = "";

    public string Target { get; set; } = "";
}

public sealed class ComputeSettings
{
    public ComputeMode Mode { get; set; } = ComputeMode.Auto;

    /// <summary>Result of the last child-process GPU probe; invalid once the runtime fingerprint changes.</summary>
    public GpuProbeRecord GpuProbe { get; set; } = new();
}

public sealed class GpuProbeRecord
{
    public GpuProbeResult Result { get; set; } = GpuProbeResult.Unknown;

    /// <summary>Runtime + driver identity the probe ran against.</summary>
    public string? RuntimeFingerprint { get; set; }

    public DateTimeOffset? ProbedAt { get; set; }

    /// <summary>Short reason shown to the user (exit code, timeout). Never transcript text.</summary>
    public string? Detail { get; set; }
}

/// <summary>Global hotkey gestures (parsed by the hotkey layer). An empty string means unbound.</summary>
public sealed class HotkeySettings
{
    public string ShowHideCaptions { get; set; } = "Ctrl+Alt+C";

    public string ToggleLock { get; set; } = "Ctrl+Alt+L";

    public string CycleMode { get; set; } = "Ctrl+Alt+M";

    public string PauseResume { get; set; } = "Ctrl+Alt+P";
}

public sealed class HistorySettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>Sessions older than this are purged, 1–365 days.</summary>
    public int RetentionDays { get; set; } = 30;
}

public sealed class PrivacySettings
{
    /// <summary>Include transcript text in log files (for bug reports only).</summary>
    public bool LogTranscripts { get; set; }
}

public sealed class LicenceAcceptance
{
    public string ModelId { get; set; } = "";

    /// <summary>Licence name as shown on the licence screen, e.g. <c>MIT</c>.</summary>
    public string Licence { get; set; } = "";

    /// <summary>Plain <c>http</c>/<c>https</c> URL without user-info, query or fragment (see <see cref="SettingsUrl"/>).</summary>
    public string LicenceUrl { get; set; } = "";

    public DateTimeOffset AcceptedAt { get; set; }
}
