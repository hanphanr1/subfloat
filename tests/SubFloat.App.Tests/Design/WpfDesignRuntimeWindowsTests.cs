using System.IO;
using System.IO.Packaging;
using System.Windows;
using System.Windows.Controls;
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

            var initialThemesDict = new ThemesDictionary { Theme = ApplicationTheme.Dark };
            var root = new ResourceDictionary();
            root.MergedDictionaries.Add(initialThemesDict);
            root.MergedDictionaries.Add(new ControlsDictionary());
            root.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri("Design/Tokens.Dark.xaml") });
            root.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri("Design/Typography.xaml") });
            root.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri("Design/Layout.xaml") });
            root.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri("Design/Motion.xaml") });
            root.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri("Design/Icons.xaml") });
            root.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri("Design/Controls.xaml") });

            // Host root on a Grid with a DynamicResource consumer to prove live brush updates on theme switch.
            var host = new Grid { Resources = root };
            var surfaceConsumer = new Border();
            surfaceConsumer.SetResourceReference(Border.BackgroundProperty, DesignTokenKeys.Brushes.Background);
            host.Children.Add(surfaceConsumer);

            Assert.Equal(Color.FromRgb(0x12, 0x12, 0x14), Assert.IsType<Color>(root[DesignTokenKeys.Colors.Background]));
            Assert.Equal(Color.FromRgb(0xF2, 0xB8, 0x4B), Assert.IsType<Color>(root[DesignTokenKeys.Colors.Accent]));
            Assert.Equal(Color.FromRgb(0x12, 0x12, 0x14), Assert.IsType<SolidColorBrush>(surfaceConsumer.Background).Color);
            Assert.True(Assert.IsType<SolidColorBrush>(root[DesignTokenKeys.Brushes.Accent]).IsFrozen);
            Assert.True(Assert.IsType<DrawingImage>(root[DesignTokenKeys.Icons.App]).IsFrozen);
            Assert.True(Assert.IsType<DrawingImage>(root[DesignTokenKeys.Icons.TrayListening]).IsFrozen);
            Assert.True(Assert.IsType<DrawingImage>(root[DesignTokenKeys.Icons.TrayLightListening]).IsFrozen);

            int countBefore = root.MergedDictionaries.Count;
            ThemeManager.ApplyTo(root, ResolvedTheme.Light);
            Assert.Equal(countBefore, root.MergedDictionaries.Count);
            ResourceDictionary lightThemesDict = root.MergedDictionaries[0];
            Assert.NotSame(initialThemesDict, lightThemesDict);
            Assert.Equal(ThemeResolver.GetWpfUiThemePackUriString(ResolvedTheme.Light), lightThemesDict.Source?.OriginalString);
            Assert.Equal(Color.FromRgb(0xFA, 0xFA, 0xFA), Assert.IsType<Color>(root[DesignTokenKeys.Colors.Background]));
            Assert.Equal(Color.FromRgb(0x8A, 0x5A, 0x00), Assert.IsType<Color>(root[DesignTokenKeys.Colors.Accent]));
            Assert.Equal(Color.FromRgb(0xFA, 0xFA, 0xFA), Assert.IsType<SolidColorBrush>(surfaceConsumer.Background).Color);

            ThemeManager.ApplyTo(root, ResolvedTheme.HighContrast, isLightHighContrast: true);
            Assert.Equal(countBefore, root.MergedDictionaries.Count);
            ResourceDictionary hcWhiteThemesDict = root.MergedDictionaries[0];
            Assert.NotSame(lightThemesDict, hcWhiteThemesDict);
            Assert.EndsWith("/HCWhite.xaml", hcWhiteThemesDict.Source?.OriginalString ?? "", StringComparison.Ordinal);
            Assert.EndsWith(ThemeResolver.HighContrastDictionaryPath, root.MergedDictionaries[2].Source?.OriginalString ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Equal(Visibility.Collapsed, Assert.IsType<Visibility>(root["Theme.HighContrastMarker"]));

            ThemeManager.ApplyTo(root, ResolvedTheme.HighContrast, isLightHighContrast: false);
            Assert.Equal(countBefore, root.MergedDictionaries.Count);
            ResourceDictionary hcThemesDict = root.MergedDictionaries[0];
            Assert.NotSame(hcWhiteThemesDict, hcThemesDict);
            Assert.Equal(ThemeResolver.GetWpfUiThemePackUriString(ResolvedTheme.HighContrast, isLightHighContrast: false), hcThemesDict.Source?.OriginalString);
            Assert.EndsWith("/HCBlack.xaml", hcThemesDict.Source?.OriginalString ?? "", StringComparison.Ordinal);
            Assert.EndsWith(ThemeResolver.HighContrastDictionaryPath, root.MergedDictionaries[2].Source?.OriginalString ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Equal(SystemColors.WindowColor, Assert.IsType<SolidColorBrush>(surfaceConsumer.Background).Color);

            // High Contrast: a disabled primary button drops translucency for the legible system GrayText pair.
            var disabledPrimary = new Button { Content = "Bắt đầu phụ đề", IsEnabled = false, Style = Assert.IsType<Style>(root["SubFloat.Button.Primary"]) };
            host.Children.Add(disabledPrimary);
            Assert.True(disabledPrimary.ApplyTemplate());
            Border primaryRoot = Assert.IsType<Border>(disabledPrimary.Template.FindName("RootBorder", disabledPrimary));
            Assert.Equal(1.0, primaryRoot.Opacity);
            Assert.Equal(SystemColors.GrayTextColor, Assert.IsType<SolidColorBrush>(disabledPrimary.Foreground).Color);

            // The default overload follows the active Windows scheme's polarity.
            ThemeManager.ApplyTo(root, ResolvedTheme.HighContrast);
            Assert.Equal(
                ThemeResolver.GetWpfUiThemePackUriString(ResolvedTheme.HighContrast, ThemeManager.IsSystemHighContrastLight()),
                root.MergedDictionaries[0].Source?.OriginalString);

            ThemeManager.ApplyTo(root, ResolvedTheme.Dark);
            Assert.Equal(countBefore, root.MergedDictionaries.Count);
            ResourceDictionary darkThemesDict = root.MergedDictionaries[0];
            Assert.NotSame(hcThemesDict, darkThemesDict);
            Assert.Equal(ThemeResolver.GetWpfUiThemePackUriString(ResolvedTheme.Dark), darkThemesDict.Source?.OriginalString);
            Assert.Equal(Color.FromRgb(0x12, 0x12, 0x14), Assert.IsType<Color>(root[DesignTokenKeys.Colors.Background]));
            Assert.Equal(Color.FromRgb(0x12, 0x12, 0x14), Assert.IsType<SolidColorBrush>(surfaceConsumer.Background).Color);
            Assert.Null(root["Theme.HighContrastMarker"]);
            Assert.Equal(0.45, primaryRoot.Opacity, precision: 2);
        });
    }

    [Fact]
    public void All_control_and_typography_styles_resolve_apply_template_and_measure_cleanly()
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

            var panel = new Grid { Resources = root };
            var available = new Size(320, 80);

            (string StyleKey, FrameworkElement Element)[] cases =
            [
                ("SubFloat.Button.Primary", new Button { Content = "Tải mô hình" }),
                ("SubFloat.Button.Secondary", new Button { Content = "Khóa vị trí" }),
                ("SubFloat.Button.Ghost", new Button { Content = "Đổi phím tắt" }),
                ("SubFloat.Button.Destructive", new Button { Content = "Xóa lịch sử" }),
                ("SubFloat.Border.Card", new Border()),
                ("SubFloat.Border.Elevated", new Border()),
                ("SubFloat.Border.Popover", new Border()),
                ("SubFloat.Border.Dialog", new Border()),
                ("SubFloat.Border.Chip", new Border()),
                ("SubFloat.Border.StatusPill", new Border()),
                ("SubFloat.Border.CaptionPlate", new Border()),
                ("SubFloat.TextBox", new TextBox { Text = "Tiếng Việt" }),
                ("SubFloat.ListBoxItem.Row", new ListBoxItem { Content = "Hàng cài đặt" }),
                ("SubFloat.ListBoxItem.Nav", new ListBoxItem { Content = "Lịch sử" }),
                ("SubFloat.Separator", new Separator()),
                ("SubFloat.CheckBox", new CheckBox { Content = "Lưu lịch sử", IsChecked = true }),
                ("Text.Base", new TextBlock { Text = "Base" }),
                ("Text.Caption", new TextBlock { Text = "Caption" }),
                ("Text.CaptionMuted", new TextBlock { Text = "Muted" }),
                ("Text.Body", new TextBlock { Text = "Body" }),
                ("Text.BodyStrong", new TextBlock { Text = "BodyStrong" }),
                ("Text.Muted", new TextBlock { Text = "Muted" }),
                ("Text.Tabular", new TextBlock { Text = "128 ms" }),
                ("Text.TabularMuted", new TextBlock { Text = "42%" }),
                ("Text.Subtitle", new TextBlock { Text = "Subtitle" }),
                ("Text.Title", new TextBlock { Text = "Title" }),
                ("Text.Display", new TextBlock { Text = "Display" }),
                ("Text.Caption.Translation", new TextBlock { Text = "Phụ đề tiếng Việt" }),
                ("Text.Caption.Source", new TextBlock { Text = "English source" }),
            ];

            foreach ((string key, FrameworkElement element) in cases)
            {
                Style style = Assert.IsType<Style>(root[key]);
                element.Style = style;
                panel.Children.Add(element);
                if (element is Control control)
                {
                    Assert.True(control.ApplyTemplate(), $"Control style '{key}' failed ApplyTemplate().");
                }

                element.Measure(available);
                Assert.False(double.IsNaN(element.DesiredSize.Width));
                Assert.False(double.IsNaN(element.DesiredSize.Height));
            }

            // SPEC §5.4 gate 1: an unstyled CheckBox picks up the implicit token style (amber accent, never WPF-UI blue).
            var implicitCheckBox = new CheckBox { Content = "Lưu lịch sử", IsChecked = true };
            panel.Children.Add(implicitCheckBox);
            Assert.True(implicitCheckBox.ApplyTemplate(), "Implicit CheckBox style failed ApplyTemplate().");
            implicitCheckBox.Measure(available);
            Border checkBoxBox = Assert.IsType<Border>(implicitCheckBox.Template.FindName("CheckBoxBox", implicitCheckBox));
            Color accent = Assert.IsType<SolidColorBrush>(root[DesignTokenKeys.Brushes.Accent]).Color;
            Assert.Equal(accent, Assert.IsType<SolidColorBrush>(checkBoxBox.Background).Color);
            Assert.Equal(accent, Assert.IsType<SolidColorBrush>(checkBoxBox.BorderBrush).Color);
            Assert.True(implicitCheckBox.MinHeight >= 24.0);
            Assert.Same(root["FocusVisual.Accent"], implicitCheckBox.FocusVisualStyle);

            // Verify FocusVisual.Accent renders an outer 2 px ring outside primary button bounds (MAJOR-2).
            Style focusStyle = Assert.IsType<Style>(root["FocusVisual.Accent"]);
            Setter templateSetter = Assert.Single(focusStyle.Setters.OfType<Setter>(), s => s.Property == Control.TemplateProperty);
            ControlTemplate focusTemplate = Assert.IsType<ControlTemplate>(templateSetter.Value);
            Border focusRing = Assert.IsType<Border>(focusTemplate.LoadContent());
            Assert.True(focusRing.Margin.Left < 0 && focusRing.Margin.Top < 0 && focusRing.Margin.Right < 0 && focusRing.Margin.Bottom < 0);
            Assert.Equal(new Thickness(2), focusRing.BorderThickness);

            // Verify FocusVisual.Accent.Inset renders an inset 2 px ring for full-width list/nav rows (MINOR-2).
            Style insetFocusStyle = Assert.IsType<Style>(root["FocusVisual.Accent.Inset"]);
            Setter insetTemplateSetter = Assert.Single(insetFocusStyle.Setters.OfType<Setter>(), s => s.Property == Control.TemplateProperty);
            ControlTemplate insetTemplate = Assert.IsType<ControlTemplate>(insetTemplateSetter.Value);
            Border insetRing = Assert.IsType<Border>(insetTemplate.LoadContent());
            Assert.Equal(new Thickness(0), insetRing.Margin);
            Assert.Equal(new Thickness(2), insetRing.BorderThickness);
        });
    }

    [Fact]
    public void Lazy_wpf_ui_merge_preserves_pre_window_theme_polarity_is_idempotent_and_keeps_amber_checkbox_precedence()
    {
        RunOnSta(() =>
        {
            EnsurePackScheme();

            // Simulate the RAM-light App.xaml startup state (no WPF-UI dictionaries loaded yet).
            var root = new ResourceDictionary();
            root.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri("Design/Tokens.Dark.xaml") });
            root.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri("Design/Motion.xaml") });
            root.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri("Design/Icons.xaml") });
            root.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri("Design/Controls.xaml") });

            Assert.True(ThemeManager.HasMatchingTheme(root, ResolvedTheme.Dark));
            Assert.False(ThemeManager.HasMatchingTheme(root, ResolvedTheme.Light));

            // Switch to High Contrast White BEFORE any chrome window opens (still without WPF-UI merged).
            ThemeManager.ApplyTo(root, ResolvedTheme.HighContrast, isLightHighContrast: true);
            Assert.Equal(4, root.MergedDictionaries.Count);
            Assert.True(ThemeManager.HasMatchingTheme(root, ResolvedTheme.HighContrast, isLightHighContrast: true));
            Assert.False(ThemeManager.HasMatchingTheme(root, ResolvedTheme.HighContrast, isLightHighContrast: false));

            // First MainWindow/SetupWindow open lazily inserts WPF-UI theme (HCWhite) + ControlsDictionary at indices 0..1.
            ThemeManager.EnsureWpfUiResourcesLoaded(root);
            Assert.Equal(6, root.MergedDictionaries.Count);
            Assert.Equal(
                ThemeResolver.GetWpfUiThemePackUriString(ResolvedTheme.HighContrast, isLightHighContrast: true),
                root.MergedDictionaries[0].Source?.OriginalString);
            Assert.IsType<ControlsDictionary>(root.MergedDictionaries[1]);
            Assert.EndsWith(
                ThemeResolver.HighContrastDictionaryPath,
                root.MergedDictionaries[2].Source?.OriginalString ?? string.Empty,
                StringComparison.OrdinalIgnoreCase);

            // Second call is an idempotent no-op.
            ThemeManager.EnsureWpfUiResourcesLoaded(root);
            Assert.Equal(6, root.MergedDictionaries.Count);

            // Switch to Dark after WPF-UI is loaded and verify our Controls.xaml amber CheckBox still overrides WPF-UI.
            ThemeManager.ApplyTo(root, ResolvedTheme.Dark);
            Assert.True(ThemeManager.HasMatchingTheme(root, ResolvedTheme.Dark));
            Assert.Equal(
                ThemeResolver.GetWpfUiThemePackUriString(ResolvedTheme.Dark),
                root.MergedDictionaries[0].Source?.OriginalString);

            var panel = new Grid { Resources = root };
            var checkBox = new CheckBox { Content = "Lưu lịch sử", IsChecked = true };
            panel.Children.Add(checkBox);
            Assert.True(checkBox.ApplyTemplate());
            Border checkBoxBox = Assert.IsType<Border>(checkBox.Template.FindName("CheckBoxBox", checkBox));
            Color accent = Assert.IsType<SolidColorBrush>(root[DesignTokenKeys.Brushes.Accent]).Color;
            Assert.Equal(accent, Assert.IsType<SolidColorBrush>(checkBoxBox.Background).Color);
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
