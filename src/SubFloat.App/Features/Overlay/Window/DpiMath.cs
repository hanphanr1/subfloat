namespace SubFloat.App.Features.Overlay.Windowing;

/// <summary>
/// Conversions between device-independent units (1/96 inch, what WPF lays out in) and the device pixels of one
/// monitor (what Win32 positions in). The app is Per-Monitor-V2 aware, so every monitor has its own DPI.
/// </summary>
public static class DpiMath
{
    public const uint BaseDpi = 96;

    /// <summary>The scale factor of <paramref name="dpi"/>, for example 1.5 for 144 DPI.</summary>
    public static double Scale(uint dpi) => Checked(dpi) / (double)BaseDpi;

    /// <summary>Whole device pixels for <paramref name="dips"/>; halves round away from zero.</summary>
    public static int ToPixels(double dips, uint dpi) =>
        (int)Math.Round(dips * Checked(dpi) / BaseDpi, MidpointRounding.AwayFromZero);

    public static double ToDips(int pixels, uint dpi) => pixels * (double)BaseDpi / Checked(dpi);

    private static uint Checked(uint dpi) =>
        dpi == 0 ? throw new ArgumentOutOfRangeException(nameof(dpi), dpi, "DPI must be positive.") : dpi;
}
