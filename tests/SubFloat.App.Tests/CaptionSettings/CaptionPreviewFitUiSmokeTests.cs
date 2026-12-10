using System.Diagnostics;
using System.Runtime.Versioning;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SubFloat.App.Design;
using SubFloat.App.Features.CaptionPreferences;
using SubFloat.App.Features.Overlay.Captions;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using Xunit;

// UiSmoke namespace on purpose: the real CaptionSettingsView needs the shared UiSmoke STA Application (design
// dictionaries for StaticResource lookups), which only the `ui` CI job (FullyQualifiedName~.UiSmoke.) hosts.
namespace SubFloat.App.Tests.UiSmoke;

/// <summary>
/// SPEC §5.4 gate 11 regression: the Captions page live preview stays completely inside its clipping preview stage at
/// the 200% scaling viewport (840 DIP window − 240 DIP nav rail = 600 DIP page) and at the 64 px maximum caption size,
/// and is rendered 1:1 (never upscaled) when it already fits.
/// </summary>
[SupportedOSPlatform("windows")]
[Collection(UiSmokeCollection.Name)]
public sealed class CaptionPreviewFitUiSmokeTests(UiSmokeWpfHost wpf)
{
    private const double Tolerance = 0.5;

    [Theory]
    [InlineData(600.0, 28.0, false)]
    [InlineData(600.0, 64.0, false)]
    [InlineData(800.0, 64.0, false)]
    [InlineData(800.0, 16.0, true)]
    public void Live_caption_preview_stays_inside_preview_stage(double pageWidth, double fontSize, bool expectNativeScale)
    {
        wpf.Invoke(() =>
        {
            try
            {
                wpf.ApplyTheme(ResolvedTheme.Dark);
                var localizer = new Localizer();
                localizer.SetCulture("vi");
                var settings = new AppSettings();
                settings.Ui.Language = "vi";
                settings.Captions.FontSize = fontSize;

                using var vm = new CaptionSettingsViewModel(
                    new SmokeShellController(settings),
                    localizer,
                    new WpfFontCatalogProvider(),
                    new SmokeUiDispatcher(wpf.Dispatcher),
                    TimeProvider.System);

                var view = new CaptionSettingsView(vm);
                var window = new Window
                {
                    WindowStyle = WindowStyle.None,
                    ResizeMode = ResizeMode.NoResize,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    Width = pageWidth,
                    Height = 900,
                    Left = 60,
                    Top = 40,
                    Content = view,
                };
                wpf.Track(window);
                window.Show();
                PumpUntil(() => vm.PreviewStyle.TranslationFontSize == fontSize && vm.PreviewSnapshot is not null);
                PumpUntil(() => view.FindName("LiveCaptionPreview") is FrameworkElement { ActualWidth: > 0 });

                var preview = (FrameworkElement)view.FindName("LiveCaptionPreview");
                var plate = (FrameworkElement)preview.FindName("PlateBackground");
                var stageStyle = (Style)view.FindResource("Captions.PreviewStage");
                Border stage = FindAncestor<Border>(preview, b => ReferenceEquals(b.Style, stageStyle))
                    ?? throw new InvalidOperationException("Captions.PreviewStage border not found above LiveCaptionPreview.");

                Assert.True(stage.ClipToBounds);
                foreach (FrameworkElement element in new[] { preview, plate })
                {
                    Rect bounds = element.TransformToAncestor(stage).TransformBounds(new Rect(element.RenderSize));
                    string where = $"{element.Name} at page {pageWidth} DIP / font {fontSize} px: bounds {bounds} vs stage {stage.RenderSize}";
                    Assert.True(bounds.Width > 0 && bounds.Height > 0, $"Empty preview: {where}.");
                    Assert.True(bounds.Left >= -Tolerance && bounds.Top >= -Tolerance, $"Clipped left/top: {where}.");
                    Assert.True(
                        bounds.Right <= stage.ActualWidth + Tolerance && bounds.Bottom <= stage.ActualHeight + Tolerance,
                        $"Clipped right/bottom: {where}.");

                    // DownOnly: the preview may shrink to fit but is never magnified.
                    Assert.True(bounds.Width <= element.RenderSize.Width + Tolerance, $"Upscaled: {where}.");
                    if (expectNativeScale)
                    {
                        Assert.True(Math.Abs(bounds.Width - element.RenderSize.Width) <= Tolerance, $"Expected 1:1 fidelity: {where}.");
                    }
                }
            }
            finally
            {
                wpf.CloseTrackedWindows();
            }
        });
    }

    [Fact]
    public void Live_caption_preview_matches_centered_be_vietnam_pro_overlay_hierarchy()
    {
        wpf.Invoke(() =>
        {
            try
            {
                wpf.ApplyTheme(ResolvedTheme.Dark);
                var localizer = new Localizer();
                localizer.SetCulture("vi");
                var settings = new AppSettings();
                settings.Ui.Language = "vi";

                using var vm = new CaptionSettingsViewModel(
                    new SmokeShellController(settings),
                    localizer,
                    new WpfFontCatalogProvider(),
                    new SmokeUiDispatcher(wpf.Dispatcher),
                    TimeProvider.System);

                var view = new CaptionSettingsView(vm);
                var window = new Window
                {
                    WindowStyle = WindowStyle.None,
                    ResizeMode = ResizeMode.NoResize,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    Width = 900,
                    Height = 900,
                    Left = 60,
                    Top = 40,
                    Content = view,
                };
                wpf.Track(window);
                window.Show();
                PumpUntil(() => view.FindName("LiveCaptionPreview") is CaptionPreviewRenderer { ActualWidth: > 0 });

                var preview = (CaptionPreviewRenderer)view.FindName("LiveCaptionPreview");
                var plate = (Border)preview.FindName("PlateBackground");
                var sourceHost = (StackPanel)preview.FindName("SourceSlotHost");
                var translationHost = (StackPanel)preview.FindName("TranslationSlotHost");
                var stageStyle = (Style)view.FindResource("Captions.PreviewStage");
                Border stage = FindAncestor<Border>(preview, b => ReferenceEquals(b.Style, stageStyle))
                    ?? throw new InvalidOperationException("Captions.PreviewStage border not found.");

                // Shrink-to-content centered pill inside the preview stage.
                Rect plateBounds = plate.TransformToAncestor(stage).TransformBounds(new Rect(plate.RenderSize));
                Assert.True(plateBounds.Width > 0 && plateBounds.Width < stage.ActualWidth - 20,
                    $"Expected shrink-to-content preview pill narrower than stage ({stage.ActualWidth}), got {plateBounds.Width:F1}.");
                Assert.InRange(Math.Abs((plateBounds.Left + (plateBounds.Width / 2.0)) - (stage.ActualWidth / 2.0)), 0, 2.5);

                // EN secondary (Medium, 0.8x, Be Vietnam Pro primary) above VI primary (SemiBold, 1.0x, Be Vietnam Pro primary).
                var enLine = Assert.IsType<OutlinedCaptionText>(sourceHost.Children[0]);
                var viLine = Assert.IsType<OutlinedCaptionText>(translationHost.Children[0]);
                Assert.Contains("Be Vietnam Pro", enLine.FontFamily.Source, StringComparison.Ordinal);
                Assert.Contains("Be Vietnam Pro", viLine.FontFamily.Source, StringComparison.Ordinal);
                Assert.True(
                    viLine.FontFamily.Source.IndexOf("Be Vietnam Pro", StringComparison.Ordinal)
                    < viLine.FontFamily.Source.IndexOf("Segoe UI", StringComparison.Ordinal),
                    $"Expected Be Vietnam Pro first in preview font stack, got '{viLine.FontFamily.Source}'.");
                Assert.Equal(FontWeights.Medium, enLine.FontWeight);
                Assert.Equal(FontWeights.SemiBold, viLine.FontWeight);
                Assert.True(viLine.FontSize > enLine.FontSize);
                Assert.Equal(CaptionVisualStyleProfile.MinimalReferenceOutline, viLine.OutlineThickness, 2);

                Rect enRect = enLine.TransformToAncestor(stage).TransformBounds(new Rect(enLine.RenderSize));
                Rect viRect = viLine.TransformToAncestor(stage).TransformBounds(new Rect(viLine.RenderSize));
                Assert.True(enRect.Bottom <= viRect.Top + 1.0, $"Expected EN above VI in preview: en={enRect}, vi={viRect}");
            }
            finally
            {
                wpf.CloseTrackedWindows();
            }
        });
    }

    private void PumpUntil(Func<bool> condition)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), "Timed out waiting for the Captions page to load.");
            wpf.Pump();
            Thread.Sleep(10);
        }

        wpf.Pump();
    }

    private static T? FindAncestor<T>(DependencyObject start, Func<T, bool> match)
        where T : DependencyObject
    {
        for (DependencyObject? current = VisualTreeHelper.GetParent(start); current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is T candidate && match(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}
