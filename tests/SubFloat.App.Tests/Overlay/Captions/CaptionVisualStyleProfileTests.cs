using SubFloat.App.Design;
using SubFloat.App.Features.Overlay.Captions;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Overlay.Captions;

public sealed class CaptionVisualStyleProfileTests
{
    [Fact]
    public void Variant_a_minimal_uses_transparent_backdrop_forced_outline_shadow_and_crisp_tokens()
    {
        Assert.Equal(OverlayBackgroundMode.None, CaptionVisualStyleProfile.EffectiveBackgroundMode(CaptionVisualStyle.Minimal, OverlayBackgroundMode.TranslucentDark));
        Assert.Equal(0.0, CaptionVisualStyleProfile.EffectivePlateOpacity(CaptionVisualStyle.Minimal, OverlayBackgroundMode.TranslucentDark, 0.80));
        Assert.True(CaptionVisualStyleProfile.IsOutlineForced(CaptionVisualStyle.Minimal, 0.80, OverlayBackgroundMode.TranslucentDark));
        Assert.True(CaptionVisualStyleProfile.IsOutlineDrawn(CaptionVisualStyle.Minimal, outlineSetting: false, plateOpacity: 0.80, OverlayBackgroundMode.TranslucentDark));
        Assert.True(CaptionVisualStyleProfile.IsDropShadowDrawn(CaptionVisualStyle.Minimal, subtleDropShadowSetting: false, OverlayBackgroundMode.TranslucentDark));
        Assert.False(CaptionVisualStyleProfile.UsesBoldTranslationWeight(CaptionVisualStyle.Minimal));
        Assert.Equal(CaptionVisualStyleProfile.MinimalReferenceOutline, CaptionVisualStyleProfile.OutlineThickness(CaptionVisualStyle.Minimal, 28), 3);
        Assert.InRange(CaptionVisualStyleProfile.MinimalReferenceOutline, 1.55, 1.75);
        Assert.InRange(CaptionVisualStyleProfile.MinimalDropShadowIntensity, 1.45, 1.65);
        Assert.Equal(CaptionVisualStyleProfile.MinimalDropShadowIntensity, CaptionVisualStyleProfile.DropShadowIntensity(CaptionVisualStyle.Minimal));
        Assert.Equal(0.0, CaptionVisualStyleProfile.EffectivePlateOpacity(CaptionVisualStyle.Minimal, OverlayBackgroundMode.None, 0.72));

        CaptionDropShadowProfile minimalShadow = CaptionDropShadowProfile.For(CaptionVisualStyle.Minimal);
        Assert.True(minimalShadow.CoreFillAlpha > CaptionDropShadowProfile.ReferenceCoreFillAlpha);
        Assert.True(minimalShadow.CorePenAlpha > CaptionDropShadowProfile.ReferenceCorePenAlpha);
        Assert.True(minimalShadow.MidPenAlpha > CaptionDropShadowProfile.ReferenceMidPenAlpha);
        Assert.True(minimalShadow.OuterPenAlpha > CaptionDropShadowProfile.ReferenceOuterPenAlpha);
        Assert.True(minimalShadow.OuterPenAlpha < 0.35);

        CaptionVisualStyleBrushes brushes = CaptionVisualStyleProfile.ResolveBrushes(CaptionVisualStyle.Minimal, OverlayBackgroundMode.TranslucentDark);
        Assert.Equal(DesignTokenKeys.Brushes.OverlayMinimalTranslation, brushes.TranslationBrushKey);
        Assert.Equal(DesignTokenKeys.Brushes.OverlayMinimalSource, brushes.SourceBrushKey);
        Assert.Equal(DesignTokenKeys.Brushes.OverlayMinimalOutline, brushes.OutlineBrushKey);
        Assert.Equal(DesignTokenKeys.Brushes.Transparent, brushes.PlateBackgroundBrushKey);
        Assert.False(brushes.ShowFrostedHighlight);
    }

    [Fact]
    public void Variant_b_frosted_glass_pro_uses_warm_gradient_fill_and_luminous_hairline_border()
    {
        Assert.Equal(OverlayBackgroundMode.FrostedGlass, CaptionVisualStyleProfile.EffectiveBackgroundMode(CaptionVisualStyle.FrostedGlassPro, OverlayBackgroundMode.None));
        Assert.Equal(1.0, CaptionVisualStyleProfile.EffectivePlateOpacity(CaptionVisualStyle.FrostedGlassPro, OverlayBackgroundMode.None, 0.20));
        Assert.False(CaptionVisualStyleProfile.IsOutlineForced(CaptionVisualStyle.FrostedGlassPro, 0.20, OverlayBackgroundMode.None));
        Assert.False(CaptionVisualStyleProfile.UsesBoldTranslationWeight(CaptionVisualStyle.FrostedGlassPro));

        CaptionVisualStyleBrushes brushes = CaptionVisualStyleProfile.ResolveBrushes(CaptionVisualStyle.FrostedGlassPro, OverlayBackgroundMode.None);
        Assert.Equal(DesignTokenKeys.Brushes.OverlayFrostedProTranslation, brushes.TranslationBrushKey);
        Assert.Equal(DesignTokenKeys.Brushes.OverlayFrostedProSource, brushes.SourceBrushKey);
        Assert.Equal(DesignTokenKeys.Brushes.OverlayFrostedProOutline, brushes.OutlineBrushKey);
        Assert.Equal(DesignTokenKeys.Brushes.OverlayFrostedProFill, brushes.PlateBackgroundBrushKey);
        Assert.Equal(DesignTokenKeys.Brushes.OverlayFrostedProBorder, brushes.FrostedHighlightBrushKey);
        Assert.True(brushes.ShowFrostedHighlight);
        Assert.Equal(CaptionVisualStyleProfile.FrostedProHighlightOpacity, brushes.FrostedHighlightOpacity, 3);
    }

    [Fact]
    public void Variant_c_cinematic_uses_solid_dark_bar_bold_vi_weight_and_refined_accent_tint()
    {
        Assert.Equal(OverlayBackgroundMode.TranslucentDark, CaptionVisualStyleProfile.EffectiveBackgroundMode(CaptionVisualStyle.Cinematic, OverlayBackgroundMode.None));
        Assert.Equal(1.0, CaptionVisualStyleProfile.EffectivePlateOpacity(CaptionVisualStyle.Cinematic, OverlayBackgroundMode.None, 0.20));
        Assert.False(CaptionVisualStyleProfile.IsOutlineForced(CaptionVisualStyle.Cinematic, 0.20, OverlayBackgroundMode.None));
        Assert.True(CaptionVisualStyleProfile.UsesBoldTranslationWeight(CaptionVisualStyle.Cinematic));

        CaptionVisualStyleBrushes brushes = CaptionVisualStyleProfile.ResolveBrushes(CaptionVisualStyle.Cinematic, OverlayBackgroundMode.None);
        Assert.Equal(DesignTokenKeys.Brushes.OverlayCinematicTranslation, brushes.TranslationBrushKey);
        Assert.Equal(DesignTokenKeys.Brushes.OverlayCinematicSource, brushes.SourceBrushKey);
        Assert.Equal(DesignTokenKeys.Brushes.OverlayCinematicOutline, brushes.OutlineBrushKey);
        Assert.Equal(DesignTokenKeys.Brushes.OverlayCinematicPlate, brushes.PlateBackgroundBrushKey);
        Assert.Equal(DesignTokenKeys.Brushes.OverlayCinematicPlateBorder, brushes.PlateBorderBrushKey);
        Assert.False(brushes.ShowFrostedHighlight);
    }

    [Fact]
    public void Custom_style_preserves_all_three_legacy_background_modes_and_normalizes_unknown_values()
    {
        // Out-of-range values fall back to Custom so stored plate fields stay effective. Omitted JSON is Minimal instead.
        Assert.Equal(CaptionVisualStyle.Custom, CaptionVisualStyleProfile.Normalize((CaptionVisualStyle)999));
        Assert.Equal(CaptionVisualStyleProfile.DefaultDropShadowIntensity, CaptionVisualStyleProfile.DropShadowIntensity(CaptionVisualStyle.Custom));
        Assert.Equal(CaptionVisualStyleProfile.DefaultDropShadowIntensity, CaptionVisualStyleProfile.DropShadowIntensity(CaptionVisualStyle.FrostedGlassPro));
        Assert.Equal(CaptionVisualStyleProfile.DefaultDropShadowIntensity, CaptionVisualStyleProfile.DropShadowIntensity(CaptionVisualStyle.Cinematic));
        Assert.Equal(CaptionVisualStyleProfile.DefaultDropShadowIntensity, CaptionVisualStyleProfile.DropShadowIntensity((CaptionVisualStyle)999));

        CaptionDropShadowProfile customShadow = CaptionDropShadowProfile.For(CaptionVisualStyle.Custom);
        Assert.Equal(CaptionDropShadowProfile.ReferenceCoreFillAlpha, customShadow.CoreFillAlpha);
        Assert.Equal(CaptionDropShadowProfile.ReferenceCorePenAlpha, customShadow.CorePenAlpha);
        Assert.Equal(CaptionDropShadowProfile.ReferenceMidPenAlpha, customShadow.MidPenAlpha);
        Assert.Equal(CaptionDropShadowProfile.ReferenceOuterPenAlpha, customShadow.OuterPenAlpha);

        Assert.Equal(OverlayBackgroundMode.None, CaptionVisualStyleProfile.EffectiveBackgroundMode(CaptionVisualStyle.Custom, OverlayBackgroundMode.None));
        Assert.Equal(OverlayBackgroundMode.FrostedGlass, CaptionVisualStyleProfile.EffectiveBackgroundMode(CaptionVisualStyle.Custom, OverlayBackgroundMode.FrostedGlass));
        Assert.Equal(OverlayBackgroundMode.TranslucentDark, CaptionVisualStyleProfile.EffectiveBackgroundMode(CaptionVisualStyle.Custom, OverlayBackgroundMode.TranslucentDark));

        Assert.Equal(0.0, CaptionVisualStyleProfile.EffectivePlateOpacity(CaptionVisualStyle.Custom, OverlayBackgroundMode.None, 0.72));
        Assert.Equal(1.0, CaptionVisualStyleProfile.EffectivePlateOpacity(CaptionVisualStyle.Custom, OverlayBackgroundMode.FrostedGlass, 0.72));
        Assert.Equal(0.65, CaptionVisualStyleProfile.EffectivePlateOpacity(CaptionVisualStyle.Custom, OverlayBackgroundMode.TranslucentDark, 0.65), 3);

        CaptionVisualStyleBrushes frosted = CaptionVisualStyleProfile.ResolveBrushes(CaptionVisualStyle.Custom, OverlayBackgroundMode.FrostedGlass);
        Assert.Equal(DesignTokenKeys.Brushes.OverlayFrostedTint, frosted.PlateBackgroundBrushKey);
        Assert.True(frosted.ShowFrostedHighlight);
    }
}
