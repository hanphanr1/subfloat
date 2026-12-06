using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using SubFloat.App.Design;

namespace SubFloat.App.Tests.UiSmoke;

/// <summary>
/// Authoritative screenshot and animation-frame manifest for PLAN LC-40, plus pure PNG header / pixel-variance /
/// WCAG 2.1 contrast-probe helpers (SPEC §5.4 gate 8).
/// </summary>
public static class UiSmokeManifest
{
    public const int AnimationFrameCount = 60;
    public const int AnimationFps = 10;

    public static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static readonly IReadOnlyList<string> OverlayBackdropScreenshots =
    [
        "overlay-dual-dark.png",
        "overlay-dual-white.png",
        "overlay-dual-busy.png",
        "overlay-source-dark.png",
        "overlay-source-white.png",
        "overlay-source-busy.png",
        "overlay-translation-dark.png",
        "overlay-translation-white.png",
        "overlay-translation-busy.png",
    ];

    public static readonly IReadOnlyList<string> RequiredScreenshots =
    [
        // Overlay modes x 3 procedural backdrops (9)
        "overlay-dual-dark.png",
        "overlay-dual-white.png",
        "overlay-dual-busy.png",
        "overlay-source-dark.png",
        "overlay-source-white.png",
        "overlay-source-busy.png",
        "overlay-translation-dark.png",
        "overlay-translation-white.png",
        "overlay-translation-busy.png",

        // Unlocked overlay (1)
        "overlay-unlocked-dark.png",

        // SPEC §5.3 overlay states (8)
        "state-overlay-loading.png",
        "state-overlay-listening.png",
        "state-overlay-silence.png",
        "state-overlay-paused.png",
        "state-overlay-slow.png",
        "state-overlay-translation-unavailable.png",
        "state-overlay-error-nodevice.png",
        "state-overlay-error-appcaptureblocked.png",

        // SPEC §5.3 Main Window Overview states (10)
        "state-overview-idle.png",
        "state-overview-setup-required.png",
        "state-overview-downloading.png",
        "state-overview-loading.png",
        "state-overview-listening.png",
        "state-overview-paused.png",
        "state-overview-slow.png",
        "state-overview-translation-unavailable.png",
        "state-overview-error-nodevice.png",
        "state-overview-error-appcaptureblocked.png",

        // All 8 Main Window pages in Dark at 100% (8)
        "page-overview-dark-100.png",
        "page-captions-dark-100.png",
        "page-audio-dark-100.png",
        "page-hotkeys-dark-100.png",
        "page-translation-dark-100.png",
        "page-models-dark-100.png",
        "page-history-dark-100.png",
        "page-about-dark-100.png",

        // All 8 Main Window pages in Light at 100% (8)
        "page-overview-light-100.png",
        "page-captions-light-100.png",
        "page-audio-light-100.png",
        "page-hotkeys-light-100.png",
        "page-translation-light-100.png",
        "page-models-light-100.png",
        "page-history-light-100.png",
        "page-about-light-100.png",

        // 150% and 200% Vietnamese scaling captures (SPEC §5.4 gate 11) (5)
        "scale-overview-vi-dark-150.png",
        "scale-captions-vi-dark-150.png",
        "scale-overview-vi-dark-200.png",
        "scale-captions-vi-dark-200.png",
        "scale-overlay-vi-200.png",

        // History states (5)
        "history-loading.png",
        "history-load-error.png",
        "history-empty.png",
        "history-off.png",
        "history-master-detail.png",

        // High-Contrast themes (2)
        "theme-highcontrast-dark.png",
        "theme-highcontrast-light.png",

        // Tray menu (1)
        "tray-menu-dark.png",

        // Setup steps 1-5 (5)
        "setup-step1-language.png",
        "setup-step2-models.png",
        "setup-step3-download.png",
        "setup-step4-listening-test.png",
        "setup-step5-done.png",
    ];

    public static string FrameFileName(int index) =>
        string.Create(CultureInfo.InvariantCulture, $"frame_{index:D3}.png");

    /// <summary>Parses the PNG magic signature and IHDR width/height without external codecs.</summary>
    public static bool TryReadPngHeader(string path, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (!File.Exists(path))
        {
            return false;
        }

        byte[] header = new byte[24];
        using (var stream = File.OpenRead(path))
        {
            if (stream.Length < 24 || stream.Read(header, 0, 24) != 24)
            {
                return false;
            }
        }

        if (!header.AsSpan(0, 8).SequenceEqual(PngSignature))
        {
            return false;
        }

        // Chunk 0 must be IHDR (bytes 12..15 = 'I','H','D','R').
        if (header[12] != (byte)'I' || header[13] != (byte)'H' || header[14] != (byte)'D' || header[15] != (byte)'R')
        {
            return false;
        }

        width = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(16, 4));
        height = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(20, 4));
        return width > 0 && height > 0;
    }

    /// <summary>Returns true when a BGRA32 pixel buffer contains more than a single solid RGB colour.</summary>
    public static bool HasNonSolidPixels(ReadOnlySpan<byte> bgraPixels, int width, int height)
    {
        if (width <= 0 || height <= 0 || bgraPixels.Length < width * height * 4)
        {
            return false;
        }

        byte b0 = bgraPixels[0];
        byte g0 = bgraPixels[1];
        byte r0 = bgraPixels[2];
        int step = Math.Max(1, (width * height) / 4_096);

        for (int p = 0; p < width * height; p += step)
        {
            int offset = p * 4;
            if (Math.Abs(bgraPixels[offset] - b0) > 2
                || Math.Abs(bgraPixels[offset + 1] - g0) > 2
                || Math.Abs(bgraPixels[offset + 2] - r0) > 2)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Probes WCAG 2.1 contrast of rendered caption text pixels against the plate background inside
    /// <paramref name="plateRect"/> of a BGRA32 image (SPEC §5.4 gate 8).
    /// </summary>
    public static ContrastProbeResult MeasureCaptionContrast(
        ReadOnlySpan<byte> bgraPixels,
        int imageWidth,
        int imageHeight,
        PixelRegion plateRect)
    {
        int x0 = Math.Clamp(plateRect.X, 0, Math.Max(0, imageWidth - 1));
        int y0 = Math.Clamp(plateRect.Y, 0, Math.Max(0, imageHeight - 1));
        int x1 = Math.Clamp(plateRect.X + plateRect.Width, x0 + 1, imageWidth);
        int y1 = Math.Clamp(plateRect.Y + plateRect.Height, y0 + 1, imageHeight);

        List<double> textBandLuminances = [];
        List<double> plateEdgeLuminances = [];
        SrgbColor brightestText = new(255, 0, 0, 0);
        double maxTextLum = -1;

        int padY = Math.Max(2, Math.Min(10, (y1 - y0) / 8));
        int padX = Math.Max(2, Math.Min(14, (x1 - x0) / 16));

        for (int y = y0; y < y1; y++)
        {
            bool isPlatePaddingBand = (y < y0 + padY) || (y >= y1 - padY);
            int rowBase = y * imageWidth * 4;

            for (int x = x0; x < x1; x++)
            {
                bool isPlateSideMargin = (x < x0 + padX) || (x >= x1 - padX);
                int idx = rowBase + (x * 4);
                var c = new SrgbColor(255, bgraPixels[idx + 2], bgraPixels[idx + 1], bgraPixels[idx]);
                double lum = ColorContrast.RelativeLuminance(c);

                if (isPlatePaddingBand || isPlateSideMargin)
                {
                    plateEdgeLuminances.Add(lum);
                }
                else
                {
                    textBandLuminances.Add(lum);
                    if (lum > maxTextLum)
                    {
                        maxTextLum = lum;
                        brightestText = c;
                    }
                }
            }
        }

        if (textBandLuminances.Count == 0 || plateEdgeLuminances.Count == 0)
        {
            return new ContrastProbeResult(0, 0, 0, brightestText, default);
        }

        textBandLuminances.Sort();
        plateEdgeLuminances.Sort();

        // 99.5th percentile inside text band represents crisp glyph fill interior (ignores anti-aliasing fringes).
        double fgLum = textBandLuminances[(int)((textBandLuminances.Count - 1) * 0.995)];
        // 90th percentile of plate padding represents worst-case bright plate pixel over white/busy backdrops.
        double bgWorstLum = plateEdgeLuminances[(int)((plateEdgeLuminances.Count - 1) * 0.90)];
        double bgMedianLum = plateEdgeLuminances[plateEdgeLuminances.Count / 2];

        double worstContrast = (Math.Max(fgLum, bgWorstLum) + 0.05) / (Math.Min(fgLum, bgWorstLum) + 0.05);
        double medianContrast = (Math.Max(fgLum, bgMedianLum) + 0.05) / (Math.Min(fgLum, bgMedianLum) + 0.05);

        byte bgApprox = (byte)Math.Clamp(Math.Round(Math.Pow(bgWorstLum, 1.0 / 2.2) * 255.0), 0, 255);
        return new ContrastProbeResult(
            worstContrast,
            medianContrast,
            fgLum,
            brightestText,
            new SrgbColor(255, bgApprox, bgApprox, bgApprox));
    }

    /// <summary>
    /// Measures contrast between rendered bright glyph interior pixels and adjacent dark outline ring pixels
    /// when plate opacity is low (&lt; 0.70, forced outline per SPEC §5.2).
    /// </summary>
    public static double MeasureOutlineRingContrast(
        ReadOnlySpan<byte> bgraPixels,
        int imageWidth,
        int imageHeight,
        PixelRegion captionRect)
    {
        int x0 = Math.Clamp(captionRect.X + 4, 2, Math.Max(2, imageWidth - 3));
        int y0 = Math.Clamp(captionRect.Y + 4, 2, Math.Max(2, imageHeight - 3));
        int x1 = Math.Clamp(captionRect.X + captionRect.Width - 4, x0 + 1, imageWidth - 2);
        int y1 = Math.Clamp(captionRect.Y + captionRect.Height - 4, y0 + 1, imageHeight - 2);

        double maxFgLum = 0;
        double minOutlineLum = 1.0;
        bool foundOutline = false;

        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                int idx = ((y * imageWidth) + x) * 4;
                double lum = ColorContrast.RelativeLuminance(new SrgbColor(255, bgraPixels[idx + 2], bgraPixels[idx + 1], bgraPixels[idx]));
                if (lum > 0.70)
                {
                    if (lum > maxFgLum)
                    {
                        maxFgLum = lum;
                    }

                    // Sample immediate neighborhood (radius 3 px) for the forced dark outline stroke.
                    for (int dy = -3; dy <= 3; dy++)
                    {
                        for (int dx = -3; dx <= 3; dx++)
                        {
                            int nIdx = (((y + dy) * imageWidth) + (x + dx)) * 4;
                            double nLum = ColorContrast.RelativeLuminance(
                                new SrgbColor(255, bgraPixels[nIdx + 2], bgraPixels[nIdx + 1], bgraPixels[nIdx]));
                            if (nLum < minOutlineLum)
                            {
                                minOutlineLum = nLum;
                                foundOutline = true;
                            }
                        }
                    }
                }
            }
        }

        if (!foundOutline || maxFgLum <= 0)
        {
            return 0;
        }

        return (maxFgLum + 0.05) / (minOutlineLum + 0.05);
    }
}

public readonly record struct PixelRegion(int X, int Y, int Width, int Height);

public readonly record struct ContrastProbeResult(
    double WorstCaseRatio,
    double MedianRatio,
    double ForegroundLuminance,
    SrgbColor PeakForeground,
    SrgbColor ApproximatePlateBackground);
