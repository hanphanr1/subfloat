namespace SubFloat.App.Design;

/// <summary>
/// Canonical WPF resource keys defined under <c>Design/*.xaml</c>.
/// Feature XAML and code reference these keys instead of raw literals (SPEC §5.1, §5.4).
/// </summary>
public static class DesignTokenKeys
{
    public static class Colors
    {
        public const string Background = "Color.Background";
        public const string Surface = "Color.Surface";
        public const string Elevated = "Color.Elevated";
        public const string Popover = "Color.Popover";
        public const string Foreground = "Color.Foreground";
        public const string MutedForeground = "Color.MutedForeground";
        public const string Border = "Color.Border";
        public const string Input = "Color.Input";
        public const string Accent = "Color.Accent";
        public const string AccentHover = "Color.Accent.Hover";
        public const string AccentPressed = "Color.Accent.Pressed";
        public const string AccentForeground = "Color.AccentForeground";
        public const string Success = "Color.Success";
        public const string Warning = "Color.Warning";
        public const string Destructive = "Color.Destructive";

        public const string OverlayTranslation = "Color.Overlay.Translation";
        public const string OverlaySource = "Color.Overlay.Source";
        public const string OverlayPlate = "Color.Overlay.Plate";
        public const string OverlayOutline = "Color.Overlay.Outline";
        public const string OverlayPlateBorder = "Color.Overlay.PlateBorder";
        public const string OverlayFrostedTint = "Color.Overlay.FrostedTint";
        public const string OverlayFrostedHighlight = "Color.Overlay.FrostedHighlight";
        public const string OverlayHoverBar = "Color.Overlay.HoverBar";

        public const string OverlayMinimalTranslation = "Color.Overlay.Minimal.Translation";
        public const string OverlayMinimalSource = "Color.Overlay.Minimal.Source";
        public const string OverlayMinimalOutline = "Color.Overlay.Minimal.Outline";

        public const string OverlayFrostedProTop = "Color.Overlay.FrostedPro.Top";
        public const string OverlayFrostedProBottom = "Color.Overlay.FrostedPro.Bottom";
        public const string OverlayFrostedProBorderTop = "Color.Overlay.FrostedPro.BorderTop";
        public const string OverlayFrostedProBorderMid = "Color.Overlay.FrostedPro.BorderMid";
        public const string OverlayFrostedProBorderBottom = "Color.Overlay.FrostedPro.BorderBottom";
        public const string OverlayFrostedProTranslation = "Color.Overlay.FrostedPro.Translation";
        public const string OverlayFrostedProSource = "Color.Overlay.FrostedPro.Source";
        public const string OverlayFrostedProOutline = "Color.Overlay.FrostedPro.Outline";

        public const string OverlayCinematicPlate = "Color.Overlay.Cinematic.Plate";
        public const string OverlayCinematicPlateBorder = "Color.Overlay.Cinematic.PlateBorder";
        public const string OverlayCinematicTranslation = "Color.Overlay.Cinematic.Translation";
        public const string OverlayCinematicSource = "Color.Overlay.Cinematic.Source";
        public const string OverlayCinematicOutline = "Color.Overlay.Cinematic.Outline";

        public static readonly string[] CoreSemanticKeys =
        [
            Background,
            Surface,
            Elevated,
            Popover,
            Foreground,
            MutedForeground,
            Border,
            Input,
            Accent,
            AccentForeground,
            Success,
            Warning,
            Destructive,
        ];
    }

    public static class Brushes
    {
        public const string Background = "Brush.Background";
        public const string Surface = "Brush.Surface";
        public const string Elevated = "Brush.Elevated";
        public const string Popover = "Brush.Popover";
        public const string Foreground = "Brush.Foreground";
        public const string MutedForeground = "Brush.MutedForeground";
        public const string Border = "Brush.Border";
        public const string Input = "Brush.Input";
        public const string Accent = "Brush.Accent";
        public const string AccentHover = "Brush.Accent.Hover";
        public const string AccentPressed = "Brush.Accent.Pressed";
        public const string AccentForeground = "Brush.AccentForeground";
        public const string Success = "Brush.Success";
        public const string Warning = "Brush.Warning";
        public const string Destructive = "Brush.Destructive";
        public const string Transparent = "Brush.Transparent";

        public const string OverlayTranslation = "Brush.Overlay.Translation";
        public const string OverlaySource = "Brush.Overlay.Source";
        public const string OverlayPlate = "Brush.Overlay.Plate";
        public const string OverlayOutline = "Brush.Overlay.Outline";
        public const string OverlayPlateBorder = "Brush.Overlay.PlateBorder";
        public const string OverlayFrostedTint = "Brush.Overlay.FrostedTint";
        public const string OverlayFrostedHighlight = "Brush.Overlay.FrostedHighlight";
        public const string OverlayHoverBar = "Brush.Overlay.HoverBar";

        public const string OverlayMinimalTranslation = "Brush.Overlay.Minimal.Translation";
        public const string OverlayMinimalSource = "Brush.Overlay.Minimal.Source";
        public const string OverlayMinimalOutline = "Brush.Overlay.Minimal.Outline";

        public const string OverlayFrostedProFill = "Brush.Overlay.FrostedPro.Fill";
        public const string OverlayFrostedProBorder = "Brush.Overlay.FrostedPro.Border";
        public const string OverlayFrostedProTranslation = "Brush.Overlay.FrostedPro.Translation";
        public const string OverlayFrostedProSource = "Brush.Overlay.FrostedPro.Source";
        public const string OverlayFrostedProOutline = "Brush.Overlay.FrostedPro.Outline";

        public const string OverlayCinematicPlate = "Brush.Overlay.Cinematic.Plate";
        public const string OverlayCinematicPlateBorder = "Brush.Overlay.Cinematic.PlateBorder";
        public const string OverlayCinematicTranslation = "Brush.Overlay.Cinematic.Translation";
        public const string OverlayCinematicSource = "Brush.Overlay.Cinematic.Source";
        public const string OverlayCinematicOutline = "Brush.Overlay.Cinematic.Outline";

        public static readonly string[] CoreSemanticKeys =
        [
            Background,
            Surface,
            Elevated,
            Popover,
            Foreground,
            MutedForeground,
            Border,
            Input,
            Accent,
            AccentForeground,
            Success,
            Warning,
            Destructive,
            Transparent,
        ];
    }

    public static class Fonts
    {
        public const string Chrome = "Font.Chrome";
        public const string Caption = "Font.Caption";
        public const string CaptionBundled = "Font.CaptionBundled";
        public const string CaptionBundledInter = "Font.CaptionBundled.Inter";
        public const string CaptionBundledNunitoSans = "Font.CaptionBundled.NunitoSans";
        public const string CaptionFallback = "Font.CaptionFallback";
    }

    public static class Radii
    {
        public const string Chip = "Radius.Chip";
        public const string Control = "Radius.Control";
        public const string Card = "Radius.Card";
        public const string OverlayPlate = "Radius.OverlayPlate";
        public const string Dialog = "Radius.Dialog";
    }

    public static class Icons
    {
        public const string App = "Icon.App";
        public const string TrayIdle = "Icon.Tray.Idle";
        public const string TrayListening = "Icon.Tray.Listening";
        public const string TrayPaused = "Icon.Tray.Paused";
        public const string TrayLoading = "Icon.Tray.Loading";
        public const string TrayWarning = "Icon.Tray.Warning";
        public const string TrayError = "Icon.Tray.Error";

        public const string TrayLightIdle = "Icon.Tray.Light.Idle";
        public const string TrayLightListening = "Icon.Tray.Light.Listening";
        public const string TrayLightPaused = "Icon.Tray.Light.Paused";
        public const string TrayLightLoading = "Icon.Tray.Light.Loading";
        public const string TrayLightWarning = "Icon.Tray.Light.Warning";
        public const string TrayLightError = "Icon.Tray.Light.Error";
    }
}
