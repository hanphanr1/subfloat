using System.Runtime.Versioning;
using System.Windows;
using System.Windows.Media;
using SubFloat.App.Features.Overlay.Captions;
using SubFloat.App.Features.Overlay.Windowing;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Settings;
using Xunit;
using static SubFloat.App.Tests.Overlay.Captions.CaptionWindowsTestKit;

namespace SubFloat.App.Tests.Overlay.Captions;

/// <summary>
/// LC-P0-1 on real WPF objects (CI windows): with <c>captions.mode = Translation</c> or Dual, a final and its Vietnamese
/// translation arriving while the next utterance streams end up as drawn, visible text in the overlay's translation slot,
/// with the bundled caption font and with a caption font that is not installed (system fallback). Each test runs on its
/// own STA thread with bounded waits.
/// </summary>
[SupportedOSPlatform("windows")]
[Collection("OverlayWindowWindowsTests")]
public sealed class TranslationModeRenderingWindowsTests
{
    private const string Source1 = "Getting started is simple, you just open the settings page and pick a model.";
    private const string Translation1 = "Sự khởi đầu đơn giản.";

    [Theory]
    [InlineData(CaptionMode.Translation)]
    [InlineData(CaptionMode.Dual)]
    public void The_vietnamese_translation_is_drawn_visible_in_the_translation_slot(CaptionMode mode)
    {
        RunOnSta(() =>
        {
            (_, CaptionOverlayView view) = ShowCaptionOverlay();
            view.Render(view.ViewModel.ApplySettings(new CaptionSettings
            {
                VisualStyle = CaptionVisualStyle.Custom,
                Mode = mode,
            }));
            CaptionPresenter presenter = Drive(view, mode);
            try
            {
                OutlinedCaptionLine line = view.TranslationLineElement(0);
                AssertDrawnVisible(line, Translation1);
                Assert.Equal(Visibility.Visible, view.TranslationLineElement(1).Visibility);

                Visibility source = mode == CaptionMode.Translation ? Visibility.Collapsed : Visibility.Visible;
                Assert.Equal(source, view.SourceLineElement(0).Visibility);
                Assert.Equal(source, view.SourceLineElement(1).Visibility);
                PumpUntil(() => view.Plate.Opacity > 0);
            }
            finally
            {
                presenter.Dispose();
            }
        });
    }

    [Theory]
    [InlineData(CaptionMode.Translation)]
    [InlineData(CaptionMode.Dual)]
    public void A_caption_font_that_is_not_installed_falls_back_and_still_draws_the_translation(CaptionMode mode)
    {
        RunOnSta(() =>
        {
            (_, CaptionOverlayView view) = ShowCaptionOverlay();
            view.Render(view.ViewModel.ApplySettings(new CaptionSettings
            {
                Mode = mode,
                FontFamily = "SubFloat Missing Font 7f3c",
            }));
            CaptionPresenter presenter = Drive(view, mode);
            try
            {
                OutlinedCaptionLine line = view.TranslationLineElement(0);
                AssertDrawnVisible(line, Translation1);
                Assert.Contains("SubFloat Missing Font 7f3c", line.TextStyle!.Typeface.FontFamily.Source, StringComparison.Ordinal);
            }
            finally
            {
                presenter.Dispose();
            }
        });
    }

    [Fact]
    public void The_bundled_caption_font_loads_from_the_pack_resource_and_covers_the_translation()
    {
        RunOnSta(() =>
        {
            (_, CaptionOverlayView view) = ShowCaptionOverlay();
            view.Render(view.ViewModel.ApplySettings(new CaptionSettings { Mode = CaptionMode.Translation, FontFamily = CaptionSettings.BundledFontFamily }));
            CaptionPresenter presenter = Drive(view, CaptionMode.Translation);
            try
            {
                OutlinedCaptionLine line = view.TranslationLineElement(0);
                AssertDrawnVisible(line, Translation1);
                Assert.StartsWith("/SubFloat;component/Assets/Fonts/#Be Vietnam Pro", line.TextStyle!.Typeface.FontFamily.Source, StringComparison.Ordinal);

                // The same resource on its own (no system install needed): it must load and cover the translation.
                var bundled = new FontFamily(new Uri("pack://application:,,,/"), "/SubFloat;component/Assets/Fonts/#Be Vietnam Pro");
                var typeface = new Typeface(bundled, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
                Assert.True(typeface.TryGetGlyphTypeface(out GlyphTypeface glyphs), "the bundled caption font loads from its pack URI");
                foreach (char c in Translation1.Normalize(System.Text.NormalizationForm.FormC))
                {
                    Assert.True(glyphs.CharacterToGlyphMap.TryGetValue(c, out ushort glyph) && glyph != 0, $"glyph for U+{(int)c:X4}");
                }
            }
            finally
            {
                presenter.Dispose();
            }
        });
    }

    /// <summary>Final, then the next utterance streams, then the translation 1 s after the final (the real report).</summary>
    private static CaptionPresenter Drive(CaptionOverlayView view, CaptionMode mode)
    {
        var clock = new CaptionTestClock();
        var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = mode, CellsPerLine = view.ComputeCellsPerLine(), TargetLanguage = "vi" }, clock);
        CaptionOverlayViewModel vm = view.ViewModel;
        presenter.SnapshotChanged += (_, snapshot) => view.Render(vm.ApplySnapshot(snapshot));
        vm.AttachPresenter();
        view.Render(vm.ApplySnapshot(presenter.CurrentSnapshot));
        presenter.SetStatus(CaptionOverlayStatus.Listening);
        Pump();

        presenter.UpdatePartial(new CaptionPartialUpdate(1, string.Empty, "Getting started", "en"));
        clock.Advance(TimeSpan.FromMilliseconds(400));
        presenter.ApplyFinal(new CaptionFinalUpdate(1, Source1, TimeSpan.Zero, TimeSpan.FromSeconds(2), "en"));
        clock.Advance(TimeSpan.FromMilliseconds(300));
        presenter.UpdatePartial(new CaptionPartialUpdate(2, string.Empty, "Then you press start", "en"));
        clock.Advance(TimeSpan.FromMilliseconds(700));
        presenter.UpdateTranslation(new CaptionTranslationUpdate(1, Translation1, IsFinal: true));
        Pump();
        return presenter;
    }

    private static void AssertDrawnVisible(OutlinedCaptionLine line, string text)
    {
        Assert.Equal(text, line.Text);
        Assert.False(line.IsExpiring);
        Assert.Equal(Visibility.Visible, line.Visibility);
        Assert.True(line.IsVisible, "the line is in a shown window and not collapsed");
        Assert.True(line.ActualHeight > 0, "the slot has height");
        Assert.True(line.ActualWidth > 0, "the slot has width");

        // The enter motion fades the line in; it settles fully opaque.
        PumpUntil(() => line.Opacity >= 0.99);
        PumpUntil(() => VisualTreeHelper.GetDrawing(line) is { } drawing && !drawing.Bounds.IsEmpty && drawing.Bounds.Width > 10);
        Rect bounds = VisualTreeHelper.GetDrawing(line)!.Bounds;
        Assert.True(bounds.Height > 0);
        Assert.True(line.FitScale > 0);
    }
}
