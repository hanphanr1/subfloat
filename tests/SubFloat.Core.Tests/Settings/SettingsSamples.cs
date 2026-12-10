using SubFloat.Core.Settings;

namespace SubFloat.Core.Tests.Settings;

internal static class SettingsSamples
{
    /// <summary>Every field set to a non-default value. Names and studios are fictional.</summary>
    public static AppSettings FullyPopulated()
    {
        var settings = new AppSettings();
        settings.Ui.Language = "en";
        settings.Ui.Theme = ThemePreference.Light;
        settings.Ui.ReducedMotion = ReducedMotionPreference.On;
        settings.Captions.Mode = CaptionMode.Source;
        settings.Captions.VisualStyle = CaptionVisualStyle.Cinematic;
        settings.Captions.FontFamily = "Segoe UI";
        settings.Captions.FontSize = 36.5;
        settings.Captions.BackgroundMode = OverlayBackgroundMode.FrostedGlass;
        settings.Captions.PlateOpacity = 0.55;
        settings.Captions.Outline = false;
        settings.Captions.SubtleDropShadow = false;
        settings.Captions.ReducedMotion = true;
        settings.Captions.AutoHideSilenceSeconds = 12;
        settings.Captions.MaxLines = 1;
        settings.Overlay.Locked = false;
        settings.Overlay.Preset = OverlayPreset.Custom;
        settings.Overlay.MonitorId = "DISPLAY2";
        settings.Overlay.Placements["DISPLAY1"] = new OverlayPlacement { X = 0.5, Y = 0.9 };
        settings.Overlay.Placements["DISPLAY2"] = new OverlayPlacement { X = 0.125, Y = 0.25 };
        settings.Audio.Source = AudioSourceKind.Application;
        settings.Audio.DeviceId = "device-fixture-1";
        settings.Audio.ProcessId = 4242;
        settings.Audio.ProcessName = "fictional-player";
        settings.Audio.IncludeChildren = false;
        settings.Languages.Source = "en";
        settings.Languages.Target = "ja";
        settings.Asr.ModelId = "whisper-small";
        settings.Asr.VadEndMs = 650;
        settings.Asr.Threads = 2;
        settings.Translation.Provider = TranslationProvider.OpenAiCompatible;
        settings.Translation.ModelId = "custom-model";
        settings.Translation.Endpoint.BaseUrl = "http://127.0.0.1:18080/v1";
        settings.Translation.Endpoint.Model = "fixture-model";
        settings.Translation.ConsentGiven = true;
        settings.Translation.Glossary.Add(new GlossaryEntry { Source = "Fictional Studio", Target = "Xưởng Hư Cấu" });
        settings.Compute.Mode = ComputeMode.Gpu;
        settings.Compute.GpuProbe = new GpuProbeRecord
        {
            Result = GpuProbeResult.Passed,
            RuntimeFingerprint = "vulkan:fixture-driver-1",
            ProbedAt = new DateTimeOffset(2026, 12, 1, 8, 30, 0, TimeSpan.Zero),
            Detail = "probe exited 0",
        };
        settings.Hotkeys.ShowHideCaptions = "Ctrl+Shift+C";
        settings.Hotkeys.ToggleLock = "Ctrl+Shift+L";
        settings.Hotkeys.CycleMode = "Ctrl+Shift+M";
        settings.Hotkeys.PauseResume = "";
        settings.History.Enabled = false;
        settings.History.RetentionDays = 7;
        settings.Privacy.LogTranscripts = true;
        settings.LicenceAcceptances.Add(new LicenceAcceptance
        {
            ModelId = "whisper-small",
            Licence = "MIT",
            LicenceUrl = "https://example.com/licence",
            AcceptedAt = new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.Zero),
        });
        return settings;
    }
}
