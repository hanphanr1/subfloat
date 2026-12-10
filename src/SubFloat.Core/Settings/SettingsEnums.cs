using System.Text.Json.Serialization;

namespace SubFloat.Core.Settings;

/// <summary>App colour theme. Windows high-contrast is detected from the system and overrides both.</summary>
[JsonConverter(typeof(TolerantEnumConverter<ThemePreference>))]
public enum ThemePreference
{
    Dark,
    Light,
    System,
}

/// <summary>Whether motion is reduced: follow the Windows "Show animations" switch, or force it.</summary>
[JsonConverter(typeof(TolerantEnumConverter<ReducedMotionPreference>))]
public enum ReducedMotionPreference
{
    System,
    On,
    Off,
}

/// <summary>Which caption lines are shown. Declaration order is the hotkey cycle order.</summary>
[JsonConverter(typeof(TolerantEnumConverter<CaptionMode>))]
public enum CaptionMode
{
    Source,
    Translation,
    Dual,
}

/// <summary>Overlay caption plate background style. Declaration order is the quick-cycle order.</summary>
[JsonConverter(typeof(TolerantEnumConverter<OverlayBackgroundMode>))]
public enum OverlayBackgroundMode
{
    None,
    FrostedGlass,
    TranslucentDark,
}

/// <summary>
/// Cohesive aesthetic preset style for the caption overlay (background/frame, color palette, and typography weight).
/// Fresh installs and JSON that omits <c>visualStyle</c> use <see cref="Minimal"/> (Variant A).
/// <see cref="Custom"/> follows the explicit background mode, opacity, outline, and shadow fields directly.
/// An unrecognized token is not a declared member; validation resets it to <see cref="Custom"/> so those manual fields stay effective.
/// </summary>
[JsonConverter(typeof(TolerantEnumConverter<CaptionVisualStyle>))]
public enum CaptionVisualStyle
{
    Custom,
    Minimal,
    FrostedGlassPro,
    Cinematic,
}

/// <summary>Overlay position preset; <see cref="Custom"/> means the stored per-monitor placement is used.</summary>
[JsonConverter(typeof(TolerantEnumConverter<OverlayPreset>))]
public enum OverlayPreset
{
    Custom,
    BottomCenter,
    BottomLeft,
    BottomRight,
    TopCenter,
    TopLeft,
    TopRight,
    Center,
}

/// <summary>Persisted audio source choice. File playback is a command-line demo/diagnostics source and is not stored.</summary>
[JsonConverter(typeof(TolerantEnumConverter<AudioSourceKind>))]
public enum AudioSourceKind
{
    System,
    Microphone,
    Application,
}

[JsonConverter(typeof(TolerantEnumConverter<TranslationProvider>))]
public enum TranslationProvider
{
    Local,
    OpenAiCompatible,
}

[JsonConverter(typeof(TolerantEnumConverter<OfflineTranslationTier>))]
public enum OfflineTranslationTier
{
    Auto,
    Light,
    Standard,
}

/// <summary>Built-in preset for the remote OpenAI-compatible translation endpoint.</summary>
[JsonConverter(typeof(TolerantEnumConverter<RemoteTranslationPreset>))]
public enum RemoteTranslationPreset
{
    Custom,
    MiniMax,
}

/// <summary>Endpoint region preference for the built-in MiniMax preset.</summary>
[JsonConverter(typeof(TolerantEnumConverter<MiniMaxRegion>))]
public enum MiniMaxRegion
{
    Auto,
    International,
    China,
}

[JsonConverter(typeof(TolerantEnumConverter<ComputeMode>))]
public enum ComputeMode
{
    Auto,
    Cpu,
    Gpu,
}

[JsonConverter(typeof(TolerantEnumConverter<GpuProbeResult>))]
public enum GpuProbeResult
{
    Unknown,
    Passed,
    Failed,
}
