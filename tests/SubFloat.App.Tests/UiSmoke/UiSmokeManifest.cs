using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using SubFloat.App.Design;

namespace SubFloat.App.Tests.UiSmoke;

/// <summary>
/// Authoritative screenshot and animation-frame manifest for PLAN LC-40, plus pure PNG header / pixel-variance /
/// per-line WCAG 2.1 contrast-probe and edge-safe outline-ring probe helpers (SPEC §5.4 gate 8).
/// </summary>
public static class UiSmokeManifest
{
    public const int AnimationFrameCount = 60;
    public const int AnimationFps = 10;
    public const int OverlayModesDemoGifMinFrames = 6;
    public const string OverlayModesDemoGifFileName = "overlay-modes-demo.gif";

    public static readonly IReadOnlyList<string> PremiumOverlayModeScreenshots =
    [
        "overlay-mode-none.png",
        "overlay-mode-frosted.png",
        "overlay-mode-translucent-dark.png",
        "overlay-hover-controls.png",
    ];

    public const string P0hComparisonSampleEn =
        "You can practice your listening skills and also your pronunciation skills every day.";

    public const string P0hComparisonSampleVi =
        "Bạn có thể luyện kỹ năng nghe và giữ nhịp phát âm tiếng Việt rõ nét, tự nhiên hơn.";

    public static readonly IReadOnlyList<string> P0hVariantScreenshots =
    [
        "p0h-variant-a-dark.png",
        "p0h-variant-a-light.png",
        "p0h-variant-b-dark.png",
        "p0h-variant-b-light.png",
        "p0h-variant-c-dark.png",
        "p0h-variant-c-light.png",
    ];

    public static readonly IReadOnlyList<string> P0hFontComparisonScreenshots =
    [
        "p0h-font-bevietnampro.png",
        "p0h-font-inter.png",
        "p0h-font-nunitosans.png",
    ];

    public static readonly IReadOnlyList<string> P0hCompositeSheets =
    [
        "p0h-variants-comparison.png",
        "p0h-fonts-comparison.png",
    ];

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

        // P0-F Premium Overlay modes & hover mini-controls (4)
        "overlay-mode-none.png",
        "overlay-mode-frosted.png",
        "overlay-mode-translucent-dark.png",
        "overlay-hover-controls.png",

        // P0-H Aesthetic Variants (A Minimal / B Frosted Glass Pro / C Cinematic) on Light & Dark + Bundled OFL Fonts (11)
        "p0h-variant-a-dark.png",
        "p0h-variant-a-light.png",
        "p0h-variant-b-dark.png",
        "p0h-variant-b-light.png",
        "p0h-variant-c-dark.png",
        "p0h-variant-c-light.png",
        "p0h-font-bevietnampro.png",
        "p0h-font-inter.png",
        "p0h-font-nunitosans.png",
        "p0h-variants-comparison.png",
        "p0h-fonts-comparison.png",

        // SPEC §5.3 overlay states including full error coverage (11)
        "state-overlay-loading.png",
        "state-overlay-listening.png",
        "state-overlay-silence.png",
        "state-overlay-paused.png",
        "state-overlay-slow.png",
        "state-overlay-translation-unavailable.png",
        "state-overlay-error-nodevice.png",
        "state-overlay-error-appcaptureblocked.png",
        "state-overlay-error-modelcorrupt.png",
        "state-overlay-error-endpointrefused.png",
        "state-overlay-error-diskfull.png",

        // SPEC §5.3 Main Window Overview states including full error coverage (13)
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
        "state-overview-error-modelcorrupt.png",
        "state-overview-error-endpointrefused.png",
        "state-overview-error-diskfull.png",

        // SPEC §5.3 Tray hotkey conflict state (1)
        "state-tray-hotkey-conflict.png",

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
    /// Returns the fraction (0.0–1.0) of pixels whose B, G, or R channel differs by more than
    /// <paramref name="channelThreshold"/> between two equal-sized BGRA32 images.
    /// </summary>
    public static double ComputeDifferingPixelFraction(
        ReadOnlySpan<byte> firstBgra,
        ReadOnlySpan<byte> secondBgra,
        int width,
        int height,
        int channelThreshold = 8)
    {
        int pixels = width * height;
        if (pixels <= 0 || firstBgra.Length < pixels * 4 || secondBgra.Length < pixels * 4)
        {
            return 0.0;
        }

        int differing = 0;
        for (int p = 0; p < pixels; p++)
        {
            int offset = p * 4;
            if (Math.Abs(firstBgra[offset] - secondBgra[offset]) > channelThreshold
                || Math.Abs(firstBgra[offset + 1] - secondBgra[offset + 1]) > channelThreshold
                || Math.Abs(firstBgra[offset + 2] - secondBgra[offset + 2]) > channelThreshold)
            {
                differing++;
            }
        }

        return (double)differing / pixels;
    }

    /// <summary>Screenshots that contain the History page (and therefore its CheckBox) for the single-accent hue probe.</summary>
    public static readonly IReadOnlyList<string> HistoryAccentProbeScreenshots =
    [
        "page-history-dark-100.png",
        "page-history-light-100.png",
        "history-master-detail.png",
        "history-empty.png",
        "history-off.png",
        "history-load-error.png",
        "history-loading.png",
    ];

    /// <summary>
    /// Counts opaque, strongly saturated blue pixels (HSV hue 190°–250°, saturation ≥ 0.6, value ≥ 0.4), e.g. the
    /// WPF-UI default accent <c>#0091F8</c> (hue ≈ 205°). SubFloat's amber accent, neutrals and their anti-aliased
    /// blends can never land in this band, so any hit is a second accent hue (SPEC §5.4 gate 1).
    /// </summary>
    public static int CountSaturatedBluePixels(ReadOnlySpan<byte> bgraPixels, int width, int height)
    {
        int count = 0;
        int pixels = Math.Min(width * height, bgraPixels.Length / 4);
        for (int p = 0; p < pixels; p++)
        {
            int offset = p * 4;
            if (bgraPixels[offset + 3] >= 250
                && IsSaturatedBlue(bgraPixels[offset + 2], bgraPixels[offset + 1], bgraPixels[offset]))
            {
                count++;
            }
        }

        return count;
    }

    public static bool IsSaturatedBlue(byte red, byte green, byte blue)
    {
        int max = Math.Max(red, Math.Max(green, blue));
        int min = Math.Min(red, Math.Min(green, blue));
        int delta = max - min;

        // Value < 0.4 or saturation < 0.6: too dark or too grey to read as an accent hue.
        if (max * 10 < 255 * 4 || delta * 10 < max * 6)
        {
            return false;
        }

        // Hues 190°–250° need blue as the strict maximum (blue == green == max is cyan at 180°).
        if (blue != max || green == max)
        {
            return false;
        }

        double hue = 240.0 + (60.0 * (red - green) / delta);
        return hue is >= 190.0 and <= 250.0;
    }

    /// <summary>Mean WCAG relative luminance of opaque pixels (sampled), 0 = black, 1 = white.</summary>
    public static double MeanRelativeLuminance(ReadOnlySpan<byte> bgraPixels, int width, int height)
    {
        int pixels = Math.Min(width * height, bgraPixels.Length / 4);
        int step = Math.Max(1, pixels / 65_536);
        double sum = 0;
        int sampled = 0;
        for (int p = 0; p < pixels; p += step)
        {
            int offset = p * 4;
            if (bgraPixels[offset + 3] < 250)
            {
                continue;
            }

            sum += ColorContrast.RelativeLuminance(new SrgbColor(byte.MaxValue, bgraPixels[offset + 2], bgraPixels[offset + 1], bgraPixels[offset]));
            sampled++;
        }

        return sampled == 0 ? double.NaN : sum / sampled;
    }

    /// <summary>
    /// Probes WCAG 2.1 contrast of rendered caption text pixels against the plate background inside
    /// <paramref name="plateRect"/> of a BGRA32 image (SPEC §5.4 gate 8).
    /// </summary>
    public static ContrastProbeResult MeasureCaptionContrast(
        ReadOnlySpan<byte> bgraPixels,
        int imageWidth,
        int imageHeight,
        PixelRegion plateRect) =>
        MeasureLineContrast(bgraPixels, imageWidth, imageHeight, plateRect, textSampleRect: null);

    /// <summary>
    /// Probes WCAG 2.1 contrast of one specific caption line (<paramref name="textSampleRect"/>, or the inner text band
    /// of <paramref name="plateRect"/> when null) against the worst-case plate background sampled from
    /// <paramref name="plateRect"/> padding (SPEC §5.2 &amp; §5.4 gate 8). Enables independent verification of BOTH
    /// secondary (source) and primary (translation) tracks in Dual mode.
    /// </summary>
    public static ContrastProbeResult MeasureLineContrast(
        ReadOnlySpan<byte> bgraPixels,
        int imageWidth,
        int imageHeight,
        PixelRegion plateRect,
        PixelRegion? textSampleRect)
    {
        if (imageWidth <= 0 || imageHeight <= 0 || bgraPixels.Length < imageWidth * imageHeight * 4)
        {
            return new ContrastProbeResult(0, 0, 0, default, default);
        }

        int px0 = Math.Clamp(plateRect.X, 0, Math.Max(0, imageWidth - 1));
        int py0 = Math.Clamp(plateRect.Y, 0, Math.Max(0, imageHeight - 1));
        int px1 = Math.Clamp(plateRect.X + plateRect.Width, px0 + 1, imageWidth);
        int py1 = Math.Clamp(plateRect.Y + plateRect.Height, py0 + 1, imageHeight);

        int padY = Math.Max(2, Math.Min(10, (py1 - py0) / 8));
        int padX = Math.Max(2, Math.Min(14, (px1 - px0) / 16));

        List<double> plateEdgeLuminances = [];
        for (int y = py0; y < py1; y++)
        {
            bool isPlatePaddingBand = (y < py0 + padY) || (y >= py1 - padY);
            int rowBase = y * imageWidth * 4;
            for (int x = px0; x < px1; x++)
            {
                bool isPlateSideMargin = (x < px0 + padX) || (x >= px1 - padX);
                if (!isPlatePaddingBand && !isPlateSideMargin)
                {
                    continue;
                }

                int idx = rowBase + (x * 4);
                var c = new SrgbColor(255, bgraPixels[idx + 2], bgraPixels[idx + 1], bgraPixels[idx]);
                plateEdgeLuminances.Add(ColorContrast.RelativeLuminance(c));
            }
        }

        int tx0, ty0, tx1, ty1;
        if (textSampleRect is { } lineRect)
        {
            tx0 = Math.Clamp(lineRect.X, 0, Math.Max(0, imageWidth - 1));
            ty0 = Math.Clamp(lineRect.Y, 0, Math.Max(0, imageHeight - 1));
            tx1 = Math.Clamp(lineRect.X + lineRect.Width, tx0 + 1, imageWidth);
            ty1 = Math.Clamp(lineRect.Y + lineRect.Height, ty0 + 1, imageHeight);
        }
        else
        {
            tx0 = Math.Clamp(px0 + padX, 0, Math.Max(0, imageWidth - 1));
            ty0 = Math.Clamp(py0 + padY, 0, Math.Max(0, imageHeight - 1));
            tx1 = Math.Clamp(px1 - padX, tx0 + 1, imageWidth);
            ty1 = Math.Clamp(py1 - padY, ty0 + 1, imageHeight);
        }

        List<double> textBandLuminances = [];
        SrgbColor brightestText = new(255, 0, 0, 0);
        double maxTextLum = -1;

        for (int y = ty0; y < ty1; y++)
        {
            int rowBase = y * imageWidth * 4;
            for (int x = tx0; x < tx1; x++)
            {
                int idx = rowBase + (x * 4);
                var c = new SrgbColor(255, bgraPixels[idx + 2], bgraPixels[idx + 1], bgraPixels[idx]);
                double lum = ColorContrast.RelativeLuminance(c);
                textBandLuminances.Add(lum);
                if (lum > maxTextLum)
                {
                    maxTextLum = lum;
                    brightestText = c;
                }
            }
        }

        if (textBandLuminances.Count == 0 || plateEdgeLuminances.Count == 0)
        {
            return new ContrastProbeResult(0, 0, 0, brightestText, default);
        }

        textBandLuminances.Sort();
        plateEdgeLuminances.Sort();

        // 99.5th percentile inside the line band represents crisp glyph fill interior (ignores anti-aliasing fringes).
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
    /// Measures per-glyph-edge outline contrast when plate opacity is low (&lt; 0.70, forced outline per SPEC §5.2).
    /// Clamps every neighbour coordinate to valid image bounds and computes the median local ring contrast across all
    /// bright glyph boundary pixels (requiring at least 24 edge pixels), so a single stray dark pixel can never pass
    /// as a forced outline and edge-touching glyphs never throw.
    /// </summary>
    public static double MeasureOutlineRingContrast(
        ReadOnlySpan<byte> bgraPixels,
        int imageWidth,
        int imageHeight,
        PixelRegion captionRect)
    {
        if (imageWidth <= 0 || imageHeight <= 0 || bgraPixels.Length < imageWidth * imageHeight * 4)
        {
            return 0;
        }

        int x0 = Math.Clamp(captionRect.X, 0, imageWidth - 1);
        int y0 = Math.Clamp(captionRect.Y, 0, imageHeight - 1);
        int x1 = Math.Clamp(captionRect.X + captionRect.Width, x0 + 1, imageWidth);
        int y1 = Math.Clamp(captionRect.Y + captionRect.Height, y0 + 1, imageHeight);

        List<double> perEdgePixelContrasts = [];

        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                int idx = ((y * imageWidth) + x) * 4;
                double lum = PixelLuminance(bgraPixels, idx);
                if (lum <= 0.75)
                {
                    continue;
                }

                // Only inspect bright glyph boundary pixels (adjacent at radius 1 to a darker pixel < 0.70).
                bool isBoundary = false;
                for (int dy = -1; dy <= 1 && !isBoundary; dy++)
                {
                    int ny = Math.Clamp(y + dy, 0, imageHeight - 1);
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0)
                        {
                            continue;
                        }

                        int nx = Math.Clamp(x + dx, 0, imageWidth - 1);
                        double adjLum = PixelLuminance(bgraPixels, ((ny * imageWidth) + nx) * 4);
                        if (adjLum < 0.70)
                        {
                            isBoundary = true;
                            break;
                        }
                    }
                }

                if (!isBoundary)
                {
                    continue;
                }

                // Find the darkest outline pixel in this glyph edge pixel's local 3 px neighbourhood (clamped to bounds).
                double localMinLum = lum;
                for (int dy = -3; dy <= 3; dy++)
                {
                    int ny = Math.Clamp(y + dy, 0, imageHeight - 1);
                    int rowBase = ny * imageWidth * 4;
                    for (int dx = -3; dx <= 3; dx++)
                    {
                        int nx = Math.Clamp(x + dx, 0, imageWidth - 1);
                        double nLum = PixelLuminance(bgraPixels, rowBase + (nx * 4));
                        if (nLum < localMinLum)
                        {
                            localMinLum = nLum;
                        }
                    }
                }

                perEdgePixelContrasts.Add((lum + 0.05) / (localMinLum + 0.05));
            }
        }

        // Require enough glyph boundary pixels to prove real outlined text rather than a stray dark dot.
        if (perEdgePixelContrasts.Count < 24)
        {
            return 0;
        }

        perEdgePixelContrasts.Sort();
        return perEdgePixelContrasts[perEdgePixelContrasts.Count / 2];
    }

    private static double PixelLuminance(ReadOnlySpan<byte> bgraPixels, int idx) =>
        ColorContrast.RelativeLuminance(new SrgbColor(255, bgraPixels[idx + 2], bgraPixels[idx + 1], bgraPixels[idx]));
}

public readonly record struct PixelRegion(int X, int Y, int Width, int Height);

public readonly record struct CaptionLineRegion(string Track, int Slot, PixelRegion Bounds);

public readonly record struct ContrastProbeResult(
    double WorstCaseRatio,
    double MedianRatio,
    double ForegroundLuminance,
    SrgbColor PeakForeground,
    SrgbColor ApproximatePlateBackground);
