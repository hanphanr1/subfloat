using System.IO;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using SubFloat.App.Design;
using SubFloat.App.Tests.Infrastructure;
using Xunit;

namespace SubFloat.App.Tests.UiSmoke;

/// <summary>
/// Runs the LC-40 screenshot suite, SPEC §5.4 gate 8 pixel contrast probe, 60-frame README animation sequence,
/// and screenshot manifest completeness checks. Order-independent: each test lazily ensures its artifacts exist.
/// </summary>
[SupportedOSPlatform("windows")]
[Collection(UiSmokeCollection.Name)]
public sealed class UiScreenshotAndProbeTests(UiSmokeWpfHost wpf)
{
    private UiScreenshotGenerator Generator => wpf.Screenshots;

    private static double MeanCornerLuminance(byte[] bgra, int width, int height)
    {
        const int sample = 16;
        if (width < sample * 2 || height < sample * 2)
        {
            return 0;
        }

        double sum = 0;
        int count = 0;
        (int X, int Y)[] origins = [(0, 0), (width - sample, 0), (0, height - sample), (width - sample, height - sample)];
        foreach ((int ox, int oy) in origins)
        {
            for (int y = oy; y < oy + sample; y++)
            {
                int row = y * width * 4;
                for (int x = ox; x < ox + sample; x++)
                {
                    int idx = row + (x * 4);
                    sum += ColorContrast.RelativeLuminance(new SrgbColor(255, bgra[idx + 2], bgra[idx + 1], bgra[idx]));
                    count++;
                }
            }
        }

        return count == 0 ? 0 : sum / count;
    }

    /// <summary>
    /// Counts dark halo pixels next to bright ink, and bright glyph pixels next to that halo.
    /// White backdrop away from the glyphs is ignored, so a plate-sized white field cannot dilute the ratio.
    /// </summary>
    private static (int DarkHalo, int BrightGlyph) CountHaloAgainstGlyphs(byte[] bgra, int width, int height, PixelRegion plate)
    {
        int x0 = Math.Clamp(plate.X, 0, Math.Max(0, width - 1));
        int y0 = Math.Clamp(plate.Y, 0, Math.Max(0, height - 1));
        int x1 = Math.Clamp(plate.X + plate.Width, x0 + 1, width);
        int y1 = Math.Clamp(plate.Y + plate.Height, y0 + 1, height);
        int dark = 0;
        int bright = 0;
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                double lum = LuminanceAt(bgra, width, x, y);
                if (lum < 0.30)
                {
                    if (HasNeighbor(bgra, width, height, x, y, x0, y0, x1, y1, radius: 3, brighterThan: 0.75))
                    {
                        dark++;
                    }
                }
                else if (lum > 0.85 && HasNeighbor(bgra, width, height, x, y, x0, y0, x1, y1, radius: 2, darkerThan: 0.45))
                {
                    bright++;
                }
            }
        }

        return (dark, bright);
    }

    private static bool HasNeighbor(
        byte[] bgra,
        int width,
        int height,
        int x,
        int y,
        int x0,
        int y0,
        int x1,
        int y1,
        int radius,
        double? brighterThan = null,
        double? darkerThan = null)
    {
        int ny0 = Math.Max(y0, y - radius);
        int ny1 = Math.Min(y1 - 1, y + radius);
        int nx0 = Math.Max(x0, x - radius);
        int nx1 = Math.Min(x1 - 1, x + radius);
        for (int ny = ny0; ny <= ny1; ny++)
        {
            for (int nx = nx0; nx <= nx1; nx++)
            {
                if (nx == x && ny == y)
                {
                    continue;
                }

                double lum = LuminanceAt(bgra, width, nx, ny);
                if (brighterThan is double bright && lum > bright)
                {
                    return true;
                }

                if (darkerThan is double dark && lum < dark)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static double LuminanceAt(byte[] bgra, int width, int x, int y)
    {
        int idx = ((y * width) + x) * 4;
        return ColorContrast.RelativeLuminance(new SrgbColor(255, bgra[idx + 2], bgra[idx + 1], bgra[idx]));
    }

    [Fact]
    public void Overlay_screenshots_pass_wcag_contrast_probe_on_dark_white_and_busy_backdrops()
    {
        Generator.EnsureAllScreenshotsGenerated();

        foreach (string fileName in UiSmokeManifest.OverlayBackdropScreenshots)
        {
            Assert.True(
                Generator.OverlayCaptures.TryGetValue(fileName, out OverlayCaptureResult? capture) && capture is not null,
                $"Missing capture result for {fileName}");

            Assert.NotEmpty(capture.LineBounds);
            if (fileName.Contains("-dual-", StringComparison.Ordinal))
            {
                Assert.Contains(capture.LineBounds, l => l.Track == "Source");
                Assert.Contains(capture.LineBounds, l => l.Track == "Translation");
            }

            foreach (CaptionLineRegion lineRegion in capture.LineBounds)
            {
                ContrastProbeResult lineProbe = UiSmokeManifest.MeasureLineContrast(
                    capture.BgraPixels,
                    capture.Width,
                    capture.Height,
                    capture.PlateBounds,
                    lineRegion.Bounds);

                TestContext.Current.TestOutputHelper?.WriteLine(
                    $"Contrast probe [{fileName} | {lineRegion.Track}[{lineRegion.Slot}]] ({capture.CaptureMethodSummary}): worst={lineProbe.WorstCaseRatio:F2}:1, median={lineProbe.MedianRatio:F2}:1, peakFg={lineProbe.PeakForeground.ToHex()}, approxPlateBg={lineProbe.ApproximatePlateBackground.ToHex()}");

                Assert.True(
                    lineProbe.WorstCaseRatio >= ColorContrast.MinimumTextContrast,
                    $"Overlay line {lineRegion.Track}[{lineRegion.Slot}] contrast failed WCAG AA (>= 4.5:1) on {fileName}: measured {lineProbe.WorstCaseRatio:F2}:1 (median {lineProbe.MedianRatio:F2}:1).");
            }
        }

        // Also probe SPEC §5.2 forced-outline readability when plate opacity < 0.70 over pure white.
        using var temp = new TestTempDirectory();
        string lowPlatePng = temp.Combine("low-plate-white.png");
        OverlayCaptureResult lowPlateCapture = Generator.CaptureLowPlateOpacityForcedOutlineOverWhite(lowPlatePng);
        double outlineContrast = UiSmokeManifest.MeasureOutlineRingContrast(
            lowPlateCapture.BgraPixels,
            lowPlateCapture.Width,
            lowPlateCapture.Height,
            lowPlateCapture.PlateBounds);

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Forced-outline contrast probe (plateOpacity=0.25 over #FFFFFF): glyph-to-outline={outlineContrast:F2}:1");

        Assert.True(
            outlineContrast >= ColorContrast.MinimumTextContrast,
            $"Forced outline contrast below WCAG AA (>= 4.5:1): measured {outlineContrast:F2}:1.");
    }

    [Fact]
    public void Readme_animation_renders_60_valid_non_static_frames_at_10_fps()
    {
        Generator.EnsureAnimationFramesGenerated();

        int expectedWidth = 0;
        int expectedHeight = 0;
        byte[]? firstFrame = null;
        int distinctStepChanges = 0;
        byte[]? prevSample = null;

        for (int i = 0; i < UiSmokeManifest.AnimationFrameCount; i++)
        {
            string fileName = UiSmokeManifest.FrameFileName(i);
            string fullPath = Path.Combine(UiSmokePaths.FramesDir, fileName);

            Assert.True(File.Exists(fullPath), $"Missing README animation frame: {fileName}");
            Assert.True(new FileInfo(fullPath).Length > 0, $"Empty README animation frame: {fileName}");
            Assert.True(
                UiSmokeManifest.TryReadPngHeader(fullPath, out int w, out int h),
                $"Invalid PNG header in frame: {fileName}");

            if (i == 0)
            {
                expectedWidth = w;
                expectedHeight = h;
                Assert.True(w >= 640 && h >= 200, $"Unexpected frame dimensions {w}x{h}.");
            }
            else
            {
                Assert.Equal(expectedWidth, w);
                Assert.Equal(expectedHeight, h);
            }

            // Sample every 5th frame (plus first & last) for full pixel variance and progression.
            if (i == 0 || i == UiSmokeManifest.AnimationFrameCount - 1 || i % 5 == 0)
            {
                byte[] pixels = UiSmokeWpfHost.LoadPngAsBgra(fullPath, out int pw, out int ph);
                Assert.True(
                    UiSmokeManifest.HasNonSolidPixels(pixels, pw, ph),
                    $"Frame {fileName} appears to be a solid single colour.");

                firstFrame ??= pixels;
                if (prevSample is not null && !pixels.AsSpan().SequenceEqual(prevSample))
                {
                    distinctStepChanges++;
                }

                prevSample = pixels;
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"README animation sequence: {UiSmokeManifest.AnimationFrameCount} frames ({expectedWidth}x{expectedHeight} @ {UiSmokeManifest.AnimationFps} fps), sampled progression changes={distinctStepChanges}");

        Assert.True(distinctStepChanges >= 5, $"Expected animated progression across 60 frames, saw only {distinctStepChanges} changes.");
    }

    [Fact]
    public void Screenshot_manifest_is_complete_with_valid_non_solid_pngs_and_capture_method_report()
    {
        Generator.EnsureAllScreenshotsGenerated();
        Generator.EnsureAnimationFramesGenerated();
        Generator.EnsureOverlayModesDemoGifGenerated();

        Assert.True(File.Exists(UiSmokePaths.CaptureMethodFile), "capture-method.txt was not written.");
        string captureMethodText = File.ReadAllText(UiSmokePaths.CaptureMethodFile);
        Assert.False(string.IsNullOrWhiteSpace(captureMethodText));
        TestContext.Current.TestOutputHelper?.WriteLine(captureMethodText);

        foreach (string fileName in UiSmokeManifest.RequiredScreenshots)
        {
            string fullPath = Path.Combine(UiSmokePaths.ScreenshotsDir, fileName);
            Assert.True(File.Exists(fullPath), $"Required screenshot missing from manifest: {fileName}");

            long fileBytes = new FileInfo(fullPath).Length;
            Assert.True(fileBytes > 0, $"Screenshot is empty (0 bytes): {fileName}");
            Assert.True(
                UiSmokeManifest.TryReadPngHeader(fullPath, out int width, out int height),
                $"Screenshot is not a valid PNG: {fileName}");
            Assert.True(
                width >= 200 && height >= 120,
                $"Screenshot {fileName} has unexpectedly small dimensions ({width}x{height}).");

            byte[] bgra = UiSmokeWpfHost.LoadPngAsBgra(fullPath, out int decodedW, out int decodedH);
            Assert.Equal(width, decodedW);
            Assert.Equal(height, decodedH);
            Assert.True(
                UiSmokeManifest.HasNonSolidPixels(bgra, decodedW, decodedH),
                $"Screenshot {fileName} rendered as a blank/solid single colour.");
        }

        for (int i = 0; i < UiSmokeManifest.AnimationFrameCount; i++)
        {
            string framePath = Path.Combine(UiSmokePaths.FramesDir, UiSmokeManifest.FrameFileName(i));
            Assert.True(File.Exists(framePath), $"Missing frame {UiSmokeManifest.FrameFileName(i)}");
            Assert.True(new FileInfo(framePath).Length > 0, $"Empty frame {UiSmokeManifest.FrameFileName(i)}");
        }

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Manifest complete: {UiSmokeManifest.RequiredScreenshots.Count} screenshots + {UiSmokeManifest.AnimationFrameCount} animation frames verified.");
    }

    [Fact]
    public void History_screenshots_contain_zero_saturated_blue_second_accent_pixels()
    {
        Generator.EnsureAllScreenshotsGenerated();

        // Self-check the probe: WPF-UI's default CheckBox blue must be caught; SubFloat's amber accents must not.
        Assert.True(UiSmokeManifest.IsSaturatedBlue(0x00, 0x91, 0xF8));
        Assert.False(UiSmokeManifest.IsSaturatedBlue(0xF2, 0xB8, 0x4B));
        Assert.False(UiSmokeManifest.IsSaturatedBlue(0x8A, 0x5A, 0x00));

        foreach (string fileName in UiSmokeManifest.HistoryAccentProbeScreenshots)
        {
            string fullPath = Path.Combine(UiSmokePaths.ScreenshotsDir, fileName);
            byte[] bgra = UiSmokeWpfHost.LoadPngAsBgra(fullPath, out int width, out int height);
            int bluePixels = UiSmokeManifest.CountSaturatedBluePixels(bgra, width, height);
            TestContext.Current.TestOutputHelper?.WriteLine($"Accent hue probe [{fileName}]: saturated blue pixels={bluePixels}");
            Assert.True(bluePixels == 0, $"{fileName} contains {bluePixels} saturated blue pixels (second accent hue, SPEC §5.4 gate 1).");
        }
    }

    [Fact]
    public void High_contrast_dark_and_light_captures_have_distinct_dark_and_light_polarity()
    {
        Generator.EnsureAllScreenshotsGenerated();

        string darkPath = Path.Combine(UiSmokePaths.ScreenshotsDir, "theme-highcontrast-dark.png");
        string lightPath = Path.Combine(UiSmokePaths.ScreenshotsDir, "theme-highcontrast-light.png");
        Assert.NotEqual(
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(darkPath))),
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(lightPath))));

        byte[] dark = UiSmokeWpfHost.LoadPngAsBgra(darkPath, out int darkWidth, out int darkHeight);
        byte[] light = UiSmokeWpfHost.LoadPngAsBgra(lightPath, out int lightWidth, out int lightHeight);
        double darkMean = UiSmokeManifest.MeanRelativeLuminance(dark, darkWidth, darkHeight);
        double lightMean = UiSmokeManifest.MeanRelativeLuminance(light, lightWidth, lightHeight);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"High-contrast polarity: dark mean luminance={darkMean:F3}, light mean luminance={lightMean:F3}");

        Assert.True(darkMean < 0.3, $"theme-highcontrast-dark.png should be predominantly dark (mean luminance {darkMean:F3}).");
        Assert.True(lightMean > 0.6, $"theme-highcontrast-light.png should be predominantly light (mean luminance {lightMean:F3}).");
    }

    [Fact]
    public void Premium_overlay_modes_screenshots_and_animated_gif_are_distinct_and_valid()
    {
        Generator.EnsureAllScreenshotsGenerated();
        Generator.EnsureOverlayModesDemoGifGenerated();

        foreach (string fileName in UiSmokeManifest.PremiumOverlayModeScreenshots)
        {
            string fullPath = Path.Combine(UiSmokePaths.ScreenshotsDir, fileName);
            Assert.True(File.Exists(fullPath), $"Missing P0-F overlay mode screenshot: {fileName}");
            Assert.True(new FileInfo(fullPath).Length > 0, $"Empty P0-F overlay mode screenshot: {fileName}");
            Assert.True(
                UiSmokeManifest.TryReadPngHeader(fullPath, out int w, out int h),
                $"Invalid PNG header in {fileName}");
            Assert.True(w >= 640 && h >= 360, $"Unexpected dimensions {w}x{h} for {fileName}");

            byte[] pixels = UiSmokeWpfHost.LoadPngAsBgra(fullPath, out int decodedW, out int decodedH);
            Assert.True(
                UiSmokeManifest.HasNonSolidPixels(pixels, decodedW, decodedH),
                $"Screenshot {fileName} rendered as a solid single colour.");
        }

        // Pairwise pixel-diff assertions prove all 3 background modes visually render distinctly over the same scene.
        byte[] noneBgra = UiSmokeWpfHost.LoadPngAsBgra(
            Path.Combine(UiSmokePaths.ScreenshotsDir, "overlay-mode-none.png"), out int width, out int height);
        byte[] frostedBgra = UiSmokeWpfHost.LoadPngAsBgra(
            Path.Combine(UiSmokePaths.ScreenshotsDir, "overlay-mode-frosted.png"), out int fw, out int fh);
        byte[] darkBgra = UiSmokeWpfHost.LoadPngAsBgra(
            Path.Combine(UiSmokePaths.ScreenshotsDir, "overlay-mode-translucent-dark.png"), out int dw, out int dh);

        Assert.Equal(width, fw);
        Assert.Equal(height, fh);
        Assert.Equal(width, dw);
        Assert.Equal(height, dh);

        double diffNoneVsFrosted = UiSmokeManifest.ComputeDifferingPixelFraction(noneBgra, frostedBgra, width, height);
        double diffNoneVsDark = UiSmokeManifest.ComputeDifferingPixelFraction(noneBgra, darkBgra, width, height);
        double diffFrostedVsDark = UiSmokeManifest.ComputeDifferingPixelFraction(frostedBgra, darkBgra, width, height);

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Overlay mode pairwise pixel diff: none-vs-frosted={diffNoneVsFrosted:P2}, none-vs-dark={diffNoneVsDark:P2}, frosted-vs-dark={diffFrostedVsDark:P2}");

        Assert.True(diffNoneVsFrosted >= 0.01, $"None vs FrostedGlass must be visually distinct (>= 1% pixels), measured {diffNoneVsFrosted:P2}.");
        Assert.True(diffNoneVsDark >= 0.01, $"None vs TranslucentDark must be visually distinct (>= 1% pixels), measured {diffNoneVsDark:P2}.");
        Assert.True(diffFrostedVsDark >= 0.01, $"FrostedGlass vs TranslucentDark must be visually distinct (>= 1% pixels), measured {diffFrostedVsDark:P2}.");

        // Verify centered shrink-to-content pill geometry (never stretched full-width) and EN-above-VI hierarchy.
        foreach (string modeFile in new[] { "overlay-mode-frosted.png", "overlay-mode-translucent-dark.png" })
        {
            Assert.True(
                Generator.OverlayCaptures.TryGetValue(modeFile, out OverlayCaptureResult? modeCapture) && modeCapture is not null,
                $"Missing capture metadata for {modeFile}");

            Assert.True(
                modeCapture.PlateBounds.Width < modeCapture.OverlayBounds.Width - 60,
                $"{modeFile}: caption pill must shrink to content (not full width), got plate={modeCapture.PlateBounds.Width}px vs overlay={modeCapture.OverlayBounds.Width}px.");

            double overlayCenterX = modeCapture.OverlayBounds.X + (modeCapture.OverlayBounds.Width / 2.0);
            double plateCenterX = modeCapture.PlateBounds.X + (modeCapture.PlateBounds.Width / 2.0);
            Assert.True(
                Math.Abs(plateCenterX - overlayCenterX) <= 4.0,
                $"{modeFile}: caption pill is not horizontally centered (plateCenter={plateCenterX:F1} vs overlayCenter={overlayCenterX:F1}).");

            List<CaptionLineRegion> sourceRegions = [.. modeCapture.LineBounds.Where(static l => l.Track == "Source")];
            List<CaptionLineRegion> translationRegions = [.. modeCapture.LineBounds.Where(static l => l.Track == "Translation")];
            Assert.Equal(2, sourceRegions.Count);
            Assert.Equal(2, translationRegions.Count);

            foreach (CaptionLineRegion region in modeCapture.LineBounds)
            {
                double lineCenterX = region.Bounds.X + (region.Bounds.Width / 2.0);
                Assert.True(
                    Math.Abs(lineCenterX - plateCenterX) <= 6.0,
                    $"{modeFile}: {region.Track}[{region.Slot}] is not centered inside pill (lineCenter={lineCenterX:F1} vs plateCenter={plateCenterX:F1}).");
            }

            int lowestSourceBottom = sourceRegions.Max(static r => r.Bounds.Y + r.Bounds.Height);
            int highestTranslationTop = translationRegions.Min(static r => r.Bounds.Y);
            Assert.True(
                lowestSourceBottom <= highestTranslationTop + 1,
                $"{modeFile}: EN source block (bottom={lowestSourceBottom}) must sit cleanly above VI primary block (top={highestTranslationTop}).");
        }

        // Verify outlined+shadowed captions in None mode maintain WCAG AA outline-ring contrast over the bright+dark backdrop.
        Assert.True(
            Generator.OverlayCaptures.TryGetValue("overlay-mode-none.png", out OverlayCaptureResult? noneCapture) && noneCapture is not null);
        double noneOutlineContrast = UiSmokeManifest.MeasureOutlineRingContrast(
            noneCapture.BgraPixels,
            noneCapture.Width,
            noneCapture.Height,
            noneCapture.PlateBounds);
        TestContext.Current.TestOutputHelper?.WriteLine($"None mode outline-ring contrast over Busy backdrop: {noneOutlineContrast:F2}:1");
        Assert.True(
            noneOutlineContrast >= ColorContrast.MinimumTextContrast,
            $"None mode outline contrast fell below WCAG AA (>= 4.5:1): {noneOutlineContrast:F2}:1.");

        // Verify animated GIF artifact exists, is valid GIF89a with NETSCAPE2.0 loop, and has >= 6 frames.
        string gifPath = UiSmokePaths.OverlayModesDemoGifFile;
        Assert.True(File.Exists(gifPath), $"Missing animated GIF artifact: {gifPath}");
        Assert.True(new FileInfo(gifPath).Length > 0, $"Empty animated GIF artifact: {gifPath}");
        Assert.True(
            GifAnimationWriter.TryValidateAnimatedGif(gifPath, out int gifFrames, out bool hasLoop),
            $"Invalid animated GIF artifact at {gifPath}");
        Assert.True(hasLoop, "Animated GIF is missing NETSCAPE2.0 infinite-loop application extension.");
        Assert.True(
            gifFrames >= UiSmokeManifest.OverlayModesDemoGifMinFrames,
            $"Expected >= {UiSmokeManifest.OverlayModesDemoGifMinFrames} frames in {UiSmokeManifest.OverlayModesDemoGifFileName}, found {gifFrames}.");

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Animated GIF verified: {UiSmokeManifest.OverlayModesDemoGifFileName} ({new FileInfo(gifPath).Length:N0} bytes, {gifFrames} frames, loop={hasLoop}).");
    }

    [Fact]
    public void P0h_aesthetic_variants_and_bundled_fonts_are_distinct_valid_and_pass_wcag_aa_on_light_and_dark()
    {
        Generator.EnsureAllScreenshotsGenerated();

        // Confirm the shared P0-H sample contains all five required Vietnamese diacritics ("ế, ể, ị, ữ, ơ").
        foreach (char requiredDiacritic in new[] { 'ế', 'ể', 'ị', 'ữ', 'ơ' })
        {
            Assert.Contains(requiredDiacritic, UiSmokeManifest.P0hComparisonSampleVi);
        }

        // 1. Verify all 11 P0-H PNGs exist, are non-empty, have valid PNG headers, and non-solid pixels.
        string[] allP0hFiles =
        [
            .. UiSmokeManifest.P0hVariantScreenshots,
            .. UiSmokeManifest.P0hFontComparisonScreenshots,
            .. UiSmokeManifest.P0hCompositeSheets,
        ];

        foreach (string fileName in allP0hFiles)
        {
            string fullPath = Path.Combine(UiSmokePaths.ScreenshotsDir, fileName);
            Assert.True(File.Exists(fullPath), $"Missing P0-H screenshot: {fileName}");
            Assert.True(new FileInfo(fullPath).Length > 0, $"Empty P0-H screenshot: {fileName}");
            Assert.True(UiSmokeManifest.TryReadPngHeader(fullPath, out int w, out int h), $"Invalid PNG header in {fileName}");
            Assert.True(w >= 640 && h >= 360, $"Unexpected dimensions {w}x{h} for {fileName}");

            byte[] pixels = UiSmokeWpfHost.LoadPngAsBgra(fullPath, out int dw, out int dh);
            Assert.True(UiSmokeManifest.HasNonSolidPixels(pixels, dw, dh), $"P0-H screenshot {fileName} is solid.");
        }

        // 2. Verify Variants A, B, and C are visually distinct on BOTH dark and light scenes.
        foreach (string scene in new[] { "dark", "light" })
        {
            byte[] a = UiSmokeWpfHost.LoadPngAsBgra(Path.Combine(UiSmokePaths.ScreenshotsDir, $"p0h-variant-a-{scene}.png"), out int w, out int h);
            byte[] b = UiSmokeWpfHost.LoadPngAsBgra(Path.Combine(UiSmokePaths.ScreenshotsDir, $"p0h-variant-b-{scene}.png"), out int bw, out int bh);
            byte[] c = UiSmokeWpfHost.LoadPngAsBgra(Path.Combine(UiSmokePaths.ScreenshotsDir, $"p0h-variant-c-{scene}.png"), out int cw, out int ch);

            Assert.Equal((w, h), (bw, bh));
            Assert.Equal((w, h), (cw, ch));

            double diffAB = UiSmokeManifest.ComputeDifferingPixelFraction(a, b, w, h);
            double diffAC = UiSmokeManifest.ComputeDifferingPixelFraction(a, c, w, h);
            double diffBC = UiSmokeManifest.ComputeDifferingPixelFraction(b, c, w, h);
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"P0-H variant pairwise pixel diff ({scene}): A-vs-B={diffAB:P2}, A-vs-C={diffAC:P2}, B-vs-C={diffBC:P2}");

            Assert.True(diffAB >= 0.01, $"Variant A vs B ({scene}) must be visually distinct (>= 1%), got {diffAB:P2}.");
            Assert.True(diffAC >= 0.01, $"Variant A vs C ({scene}) must be visually distinct (>= 1%), got {diffAC:P2}.");
            Assert.True(diffBC >= 0.005, $"Variant B vs C ({scene}) must be visually distinct (>= 0.5%), got {diffBC:P2}.");
        }

        // 3. Verify all 3 bundled fonts render visually distinct glyph outlines over the exact same split scene.
        byte[] bvp = UiSmokeWpfHost.LoadPngAsBgra(Path.Combine(UiSmokePaths.ScreenshotsDir, "p0h-font-bevietnampro.png"), out int fw, out int fh);
        byte[] inter = UiSmokeWpfHost.LoadPngAsBgra(Path.Combine(UiSmokePaths.ScreenshotsDir, "p0h-font-inter.png"), out int iw, out int ih);
        byte[] nunito = UiSmokeWpfHost.LoadPngAsBgra(Path.Combine(UiSmokePaths.ScreenshotsDir, "p0h-font-nunitosans.png"), out int nw, out int nh);
        Assert.Equal((fw, fh), (iw, ih));
        Assert.Equal((fw, fh), (nw, nh));

        double diffBvpInter = UiSmokeManifest.ComputeDifferingPixelFraction(bvp, inter, fw, fh);
        double diffBvpNunito = UiSmokeManifest.ComputeDifferingPixelFraction(bvp, nunito, fw, fh);
        double diffInterNunito = UiSmokeManifest.ComputeDifferingPixelFraction(inter, nunito, fw, fh);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"P0-H bundled font pairwise pixel diff: BeVietnamPro-vs-Inter={diffBvpInter:P2}, BeVietnamPro-vs-NunitoSans={diffBvpNunito:P2}, Inter-vs-NunitoSans={diffInterNunito:P2}");

        Assert.True(diffBvpInter > 0.001, $"Be Vietnam Pro vs Inter rendered identically ({diffBvpInter:P4}).");
        Assert.True(diffBvpNunito > 0.001, $"Be Vietnam Pro vs Nunito Sans rendered identically ({diffBvpNunito:P4}).");
        Assert.True(diffInterNunito > 0.001, $"Inter vs Nunito Sans rendered identically ({diffInterNunito:P4}).");

        // 4. WCAG AA contrast probe across all 6 variant captures (dark + light).
        foreach (string fileName in new[] { "p0h-variant-b-dark.png", "p0h-variant-b-light.png", "p0h-variant-c-dark.png", "p0h-variant-c-light.png" })
        {
            Assert.True(Generator.OverlayCaptures.TryGetValue(fileName, out OverlayCaptureResult? capture) && capture is not null);
            Assert.NotEmpty(capture.LineBounds);

            foreach (CaptionLineRegion region in capture.LineBounds)
            {
                ContrastProbeResult probe = UiSmokeManifest.MeasureLineContrast(
                    capture.BgraPixels,
                    capture.Width,
                    capture.Height,
                    capture.PlateBounds,
                    region.Bounds);
                TestContext.Current.TestOutputHelper?.WriteLine(
                    $"P0-H contrast [{fileName} | {region.Track}[{region.Slot}]]: worst={probe.WorstCaseRatio:F2}:1, median={probe.MedianRatio:F2}:1");
                Assert.True(
                    probe.WorstCaseRatio >= ColorContrast.MinimumTextContrast,
                    $"P0-H {fileName} {region.Track}[{region.Slot}] failed WCAG AA (>= 4.5:1): {probe.WorstCaseRatio:F2}:1.");
            }
        }

        // Variant A (Minimal, transparent backdrop): outline ring contrast over bright light scene + text contrast over dark scene.
        Assert.True(Generator.OverlayCaptures.TryGetValue("p0h-variant-a-light.png", out OverlayCaptureResult? varALight) && varALight is not null);
        double varALightRing = UiSmokeManifest.MeasureOutlineRingContrast(
            varALight.BgraPixels,
            varALight.Width,
            varALight.Height,
            varALight.PlateBounds);
        TestContext.Current.TestOutputHelper?.WriteLine($"P0-H contrast [p0h-variant-a-light.png]: outline-ring={varALightRing:F2}:1");
        Assert.True(
            varALightRing >= ColorContrast.MinimumTextContrast,
            $"Variant A light outline-ring contrast fell below WCAG AA (>= 4.5:1): {varALightRing:F2}:1.");

        // No opaque box: image corners and the plate padding stay on the light backdrop.
        Assert.True(
            MeanCornerLuminance(varALight.BgraPixels, varALight.Width, varALight.Height) >= 0.85,
            "Variant A light capture corners should stay on the bright backdrop (no full-frame plate).");
        ContrastProbeResult varALightPlate = UiSmokeManifest.MeasureCaptionContrast(
            varALight.BgraPixels,
            varALight.Width,
            varALight.Height,
            varALight.PlateBounds);
        Assert.True(
            varALightPlate.ApproximatePlateBackground.R >= 210
            && varALightPlate.ApproximatePlateBackground.G >= 210
            && varALightPlate.ApproximatePlateBackground.B >= 210,
            $"Variant A light plate padding should stay bright with zero opaque box, got {varALightPlate.ApproximatePlateBackground.ToHex()}.");
        (int darkHalo, int brightGlyph) = CountHaloAgainstGlyphs(
            varALight.BgraPixels,
            varALight.Width,
            varALight.Height,
            varALight.PlateBounds);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"P0-H Variant A light halo: dark={darkHalo}, brightGlyph={brightGlyph}, ratio={(brightGlyph == 0 ? 0 : darkHalo / (double)brightGlyph):F2}");
        Assert.True(darkHalo >= 40, $"Variant A light halo pixel count {darkHalo} is below the floor of 40.");
        Assert.True(brightGlyph > 0, "Variant A light capture has no bright glyph pixels next to the halo.");
        Assert.True(
            darkHalo >= 0.25 * brightGlyph,
            $"Variant A light dark halo ({darkHalo}) is under 25% of adjacent bright glyph pixels ({brightGlyph}).");

        Assert.True(Generator.OverlayCaptures.TryGetValue("p0h-variant-a-dark.png", out OverlayCaptureResult? varADark) && varADark is not null);
        foreach (CaptionLineRegion region in varADark.LineBounds)
        {
            ContrastProbeResult probe = UiSmokeManifest.MeasureLineContrast(
                varADark.BgraPixels,
                varADark.Width,
                varADark.Height,
                varADark.PlateBounds,
                region.Bounds);
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"P0-H contrast [p0h-variant-a-dark.png | {region.Track}[{region.Slot}]]: worst={probe.WorstCaseRatio:F2}:1");
            Assert.True(
                probe.WorstCaseRatio >= ColorContrast.MinimumTextContrast,
                $"Variant A dark {region.Track}[{region.Slot}] failed WCAG AA (>= 4.5:1): {probe.WorstCaseRatio:F2}:1.");
        }
    }
}
