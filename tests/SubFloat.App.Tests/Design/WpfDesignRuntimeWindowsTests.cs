using System.IO;
using System.IO.Packaging;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using SubFloat.App.Design;
using SubFloat.App.Infrastructure.Motion;
using SubFloat.Core.Settings;
using Wpf.Ui.Appearance;
using Wpf.Ui.Markup;
using Xunit;

namespace SubFloat.App.Tests.Design;

/// <summary>
/// Windows WPF runtime verification of LC-29: loads actual compiled XAML resource dictionaries,
/// switches themes cleanly, verifies reduced-motion animations, checks Windows <c>Segoe UI</c>
/// Vietnamese 134-letter coverage, and verifies caption fallback resolves ja/ko/zh samples.
/// </summary>
public sealed class WpfDesignRuntimeWindowsTests
{
    private static readonly TimeSpan StaTimeout = TimeSpan.FromSeconds(20);

    [Fact]
    public void Compiled_design_dictionaries_load_and_theme_switching_replaces_tokens_in_place()
    {
        RunOnSta(() =>
        {
            EnsurePackScheme();

            var root = new ResourceDictionary();
            root.MergedDictionaries.Add(new ThemesDictionary { Theme = ApplicationTheme.Dark });
            root.MergedDictionaries.Add(new ControlsDictionary());
            root.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri("Design/Tokens.Dark.xaml") });
            root.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri("Design/Typography.xaml") });
            root.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri("Design/Layout.xaml") });
            root.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri("Design/Motion.xaml") });
            root.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri("Design/Icons.xaml") });
            root.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri("Design/Controls.xaml") });

            Assert.Equal(Color.FromRgb(0x12, 0x12, 0x14), Assert.IsType<Color>(root[DesignTokenKeys.Colors.Background]));
            Assert.Equal(Color.FromRgb(0xF2, 0xB8, 0x4B), Assert.IsType<Color>(root[DesignTokenKeys.Colors.Accent]));
            Assert.True(Assert.IsType<SolidColorBrush>(root[DesignTokenKeys.Brushes.Accent]).IsFrozen);
            Assert.True(Assert.IsType<DrawingImage>(root[DesignTokenKeys.Icons.App]).IsFrozen);
            Assert.True(Assert.IsType<DrawingImage>(root[DesignTokenKeys.Icons.TrayListening]).IsFrozen);

            int countBefore = root.MergedDictionaries.Count;
            ThemeManager.ApplyTo(root, ResolvedTheme.Light);
            Assert.Equal(countBefore, root.MergedDictionaries.Count);
            Assert.Equal(Color.FromRgb(0xFA, 0xFA, 0xFA), Assert.IsType<Color>(root[DesignTokenKeys.Colors.Background]));
            Assert.Equal(Color.FromRgb(0x8A, 0x5A, 0x00), Assert.IsType<Color>(root[DesignTokenKeys.Colors.Accent]));

            ThemeManager.ApplyTo(root, ResolvedTheme.HighContrast);
            Assert.Equal(countBefore, root.MergedDictionaries.Count);
            Assert.IsType<SolidColorBrush>(root[DesignTokenKeys.Brushes.Background]);

            ThemeManager.ApplyTo(root, ResolvedTheme.Dark);
            Assert.Equal(countBefore, root.MergedDictionaries.Count);
            Assert.Equal(Color.FromRgb(0x12, 0x12, 0x14), Assert.IsType<Color>(root[DesignTokenKeys.Colors.Background]));
        });
    }

    [Fact]
    public void Motion_animations_are_frozen_interruptible_and_honour_reduced_motion()
    {
        RunOnSta(() =>
        {
            var source = new StaticAnimationSource(animationsEnabled: false);
            using var reduced = new ReducedMotionService(source, ReducedMotionPreference.System);

            DoubleAnimationUsingKeyFrames transformAnim = MotionAnimations.CreateTo(
                0.0, MotionPolicy.CaptionEnter, MotionKind.Transform, MotionAnimations.EnterSpline, reduced);
            Assert.True(transformAnim.IsFrozen);
            Assert.Single(transformAnim.KeyFrames);
            Assert.Equal(TimeSpan.Zero, transformAnim.KeyFrames[0].KeyTime.TimeSpan);

            DoubleAnimationUsingKeyFrames opacityAnim = MotionAnimations.CreateTo(
                1.0, MotionPolicy.CaptionEnter, MotionKind.Opacity, MotionAnimations.EnterSpline, reduced);
            Assert.True(opacityAnim.IsFrozen);
            Assert.Single(opacityAnim.KeyFrames);
            Assert.Equal(TimeSpan.FromMilliseconds(80), opacityAnim.KeyFrames[0].KeyTime.TimeSpan);

            var fullSource = new StaticAnimationSource(animationsEnabled: true);
            using var fullMotion = new ReducedMotionService(fullSource, ReducedMotionPreference.Off);
            DoubleAnimationUsingKeyFrames normalAnim = MotionAnimations.CreateTo(
                1.0, MotionPolicy.CaptionEnter, MotionKind.Opacity, MotionAnimations.EnterSpline, fullMotion);
            Assert.Equal(MotionPolicy.CaptionEnter, normalAnim.KeyFrames[0].KeyTime.TimeSpan);
        });
    }

    [Fact]
    public void Windows_segoe_ui_and_bundled_be_vietnam_pro_cover_all_134_vietnamese_letters()
    {
        RunOnSta(() =>
        {
            var segoeTypeface = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            Assert.True(segoeTypeface.TryGetGlyphTypeface(out GlyphTypeface? segoeGlyphs));
            Assert.NotNull(segoeGlyphs);

            foreach (char ch in OpenTypeFontInspector.VietnamesePrecomposedLetters)
            {
                Assert.True(
                    segoeGlyphs!.CharacterToGlyphMap.TryGetValue(ch, out ushort glyph) && glyph != 0,
                    $"Segoe UI is missing Vietnamese glyph '{ch}' (U+{(int)ch:X4}).");
            }

            foreach (string fileName in new[] { "BeVietnamPro-Medium.ttf", "BeVietnamPro-SemiBold.ttf" })
            {
                string fullPath = Path.Combine(DesignTestPaths.FontsDir, fileName);
                var gt = new GlyphTypeface(new Uri(fullPath, UriKind.Absolute));
                foreach (char ch in OpenTypeFontInspector.VietnamesePrecomposedLetters)
                {
                    Assert.True(
                        gt.CharacterToGlyphMap.TryGetValue(ch, out ushort glyph) && glyph != 0,
                        $"{fileName} is missing Vietnamese glyph '{ch}' (U+{(int)ch:X4}).");
                }
            }
        });
    }

    [Theory]
    [InlineData("ja", OpenTypeFontInspector.JapaneseSample)]
    [InlineData("ko", OpenTypeFontInspector.KoreanSample)]
    [InlineData("zh", OpenTypeFontInspector.ChineseSample)]
    public void Caption_fallback_stack_resolves_cjk_samples_to_real_glyphs(string languageCode, string sample)
    {
        RunOnSta(() =>
        {
            EnsurePackScheme();

            var typo = new ResourceDictionary { Source = ThemeManager.GetPackUri("Design/Typography.xaml") };
            FontFamily fallback = Assert.IsType<FontFamily>(typo[DesignTokenKeys.Fonts.CaptionFallback]);
            string[] familyNames = fallback.Source.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

            List<GlyphTypeface> fallbackFaces = [];
            foreach (string name in familyNames)
            {
                var tf = new Typeface(new FontFamily(name), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
                if (tf.TryGetGlyphTypeface(out GlyphTypeface? gt) && gt is not null)
                {
                    fallbackFaces.Add(gt);
                }
            }

            Assert.NotEmpty(fallbackFaces);

            foreach (char ch in sample)
            {
                if (char.IsWhiteSpace(ch))
                {
                    continue;
                }

                bool resolved = fallbackFaces.Any(gt => gt.CharacterToGlyphMap.TryGetValue(ch, out ushort glyph) && glyph != 0);
                Assert.True(
                    resolved,
                    $"Caption fallback stack '{fallback.Source}' did not resolve {languageCode} character '{ch}' (U+{(int)ch:X4}).");
            }
        });
    }

    private static void EnsurePackScheme()
    {
        if (!UriParser.IsKnownScheme("pack"))
        {
            _ = PackUriHelper.UriSchemePack;
        }

        // Touching Application.Current triggers WPF's static constructor registering pack://application:,,,/.
        _ = Application.Current;
        if (Application.ResourceAssembly is null)
        {
            try
            {
                Application.ResourceAssembly = typeof(App).Assembly;
            }
            catch (InvalidOperationException)
            {
                // Already set by another test in the same process.
            }
        }
    }

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        })
        {
            IsBackground = true,
        };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(StaTimeout), "WPF STA test thread timed out.");
        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private sealed class StaticAnimationSource(bool animationsEnabled) : ISystemAnimationSource
    {
        public bool AnimationsEnabled { get; } = animationsEnabled;

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }
    }
}
