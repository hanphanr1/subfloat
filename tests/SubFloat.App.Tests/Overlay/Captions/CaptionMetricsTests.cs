using SubFloat.App.Features.Overlay.Captions;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Overlay.Captions;

public sealed class CaptionMetricsTests
{
    private static readonly CaptionPlatePadding Padding = new(Horizontal: 24, Vertical: 12);

    [Theory]
    [InlineData(CaptionMode.Source, 2, 0)]
    [InlineData(CaptionMode.Translation, 0, 2)]
    [InlineData(CaptionMode.Dual, 2, 2)]
    public void Slots_are_reserved_by_mode(CaptionMode mode, int source, int translation)
    {
        CaptionBlockMetrics block = CaptionMetrics.Block(mode, 28, CaptionMetrics.MinLineSpacingEm, Padding);

        Assert.Equal(source, block.SourceSlots);
        Assert.Equal(translation, block.TranslationSlots);
    }

    [Fact]
    public void Source_line_is_four_fifths_of_the_translation_size()
    {
        Assert.Equal(22.4, CaptionMetrics.SourceFontSize(28), 6);
        Assert.Equal(51.2, CaptionMetrics.SourceFontSize(64), 6);
    }

    [Theory]
    [InlineData(28, 1.25)]
    [InlineData(56, 2.5)]
    [InlineData(16, 1.25 * 16 / 28)]
    public void Outline_is_crisp_1_25_pixels_at_the_default_size_and_scales_with_the_font(double size, double expected) =>
        Assert.Equal(expected, CaptionMetrics.OutlineThickness(size), 6);

    [Fact]
    public void Target_line_width_targets_42_characters_at_active_font_size()
    {
        double width28 = CaptionMetrics.TargetLineWidth(28, CaptionMetrics.DefaultCellEm);
        Assert.Equal(42 * 28 * CaptionMetrics.DefaultCellEm, width28, 6);
        Assert.True(CaptionMetrics.TargetLineWidth(40, CaptionMetrics.DefaultCellEm) > width28);
    }

    [Theory]
    [InlineData(double.NaN, 28)]
    [InlineData(double.PositiveInfinity, 28)]
    [InlineData(4, 16)]
    [InlineData(100, 64)]
    [InlineData(30, 30)]
    public void Font_size_is_clamped_to_the_settings_range(double raw, double expected) =>
        Assert.Equal(expected, CaptionMetrics.ClampFontSize(raw));

    [Fact]
    public void Block_height_is_padding_plus_whole_line_slots_plus_one_group_gap_in_dual()
    {
        CaptionBlockMetrics dual = CaptionMetrics.Block(CaptionMode.Dual, 28, 1.5, Padding);

        double expected = (2 * Padding.Vertical) + (2 * dual.SourceLineHeight) + (2 * dual.TranslationLineHeight) + CaptionMetrics.GroupGap;
        Assert.Equal(expected, dual.Height);
        Assert.Equal(Math.Ceiling(dual.SourceLineHeight), dual.SourceLineHeight);
        Assert.Equal(Math.Ceiling(dual.TranslationLineHeight), dual.TranslationLineHeight);
        Assert.True(dual.TranslationLineHeight > dual.SourceLineHeight);
    }

    [Theory]
    [InlineData(CaptionMode.Source)]
    [InlineData(CaptionMode.Translation)]
    public void Single_track_modes_have_no_group_gap(CaptionMode mode)
    {
        CaptionBlockMetrics block = CaptionMetrics.Block(mode, 28, 1.5, Padding);
        double lines = (block.SourceSlots * block.SourceLineHeight) + (block.TranslationSlots * block.TranslationLineHeight);

        Assert.Equal((2 * Padding.Vertical) + lines, block.Height);
    }

    [Fact]
    public void Line_height_reserves_room_for_stacked_vietnamese_marks_and_the_outline_even_for_tight_fonts()
    {
        double tight = CaptionMetrics.LineHeight(28, lineSpacingEm: 1.0);
        double reserved = CaptionMetrics.LineHeight(28, CaptionMetrics.MinLineSpacingEm);

        Assert.Equal(reserved, tight);
        Assert.True(tight >= (28 * CaptionMetrics.MinLineSpacingEm) + (2 * CaptionMetrics.OutlineThickness(28)));
    }

    [Theory]
    [InlineData(960, 28, 0.5)]
    [InlineData(960, 28, 0.56)]
    [InlineData(1400, 40, 0.6)]
    [InlineData(480, 16, 0.55)]
    public void Cells_per_line_fill_the_text_width_with_cells_of_the_measured_size(double width, double size, double cellEm)
    {
        int cells = CaptionMetrics.CellsPerLine(width, Padding, size, cellEm);

        double textWidth = width - (2 * Padding.Horizontal) - (2 * CaptionMetrics.OutlineThickness(size));
        double cell = size * cellEm;
        Assert.True(cells * cell <= textWidth + 1e-9, $"{cells} cells overflow {textWidth}");
        Assert.True((cells + 1) * cell > textWidth, $"{cells} cells leave room for another");
    }

    [Fact]
    public void Default_overlay_holds_a_sensible_number_of_cells()
    {
        int cells = CaptionMetrics.CellsPerLine(960, Padding, 28, CaptionMetrics.DefaultCellEm);

        Assert.InRange(cells, 50, 60);
    }

    [Fact]
    public void Wider_overlay_or_smaller_font_never_gives_fewer_cells()
    {
        int previous = 0;
        for (double width = 200; width <= 4000; width += 37)
        {
            int cells = CaptionMetrics.CellsPerLine(width, Padding, 28, 0.56);
            Assert.True(cells >= previous);
            previous = cells;
        }

        Assert.True(CaptionMetrics.CellsPerLine(960, Padding, 20, 0.56) > CaptionMetrics.CellsPerLine(960, Padding, 40, 0.56));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(10)]
    [InlineData(double.NaN)]
    public void Degenerate_widths_still_give_the_controller_minimum(double width) =>
        Assert.Equal(CaptionMetrics.MinCellsPerLine, CaptionMetrics.CellsPerLine(width, Padding, 28, 0.56));

    [Theory]
    [InlineData(double.NaN, 0.56)]
    [InlineData(0, 0.56)]
    [InlineData(0.3, 0.5)]
    [InlineData(0.62, 0.62)]
    [InlineData(1.7, 1.0)]
    public void Cell_width_is_never_narrower_than_half_a_wide_glyph(double measured, double expected) =>
        Assert.Equal(expected, CaptionMetrics.CellEm(measured), 6);

    [Theory]
    [InlineData(CaptionMode.Source, 28, 22.4)]
    [InlineData(CaptionMode.Translation, 28, 28)]
    [InlineData(CaptionMode.Dual, 28, 28)]
    public void Cells_are_measured_with_the_largest_font_the_mode_shows(CaptionMode mode, double size, double expected) =>
        Assert.Equal(expected, CaptionMetrics.CellFontSize(mode, size), 6);

    [Theory]
    [InlineData(true, 0.72, true)]
    [InlineData(false, 0.72, false)]
    [InlineData(false, 0.70, false)]
    [InlineData(false, 0.6999, true)]
    [InlineData(false, 0.0, true)]
    [InlineData(true, 0.0, true)]
    public void Outline_is_forced_on_whenever_the_plate_is_below_seventy_percent(bool outline, double plate, bool expected)
    {
        Assert.Equal(expected, CaptionMetrics.IsOutlineDrawn(outline, plate));
        Assert.Equal(expected, new CaptionSettings { VisualStyle = CaptionVisualStyle.Custom, Outline = outline, PlateOpacity = plate }.EffectiveOutline);
    }

    [Theory]
    [InlineData(double.NaN, 0.72)]
    [InlineData(-1, 0)]
    [InlineData(2, 0.80)]
    [InlineData(0.95, 0.80)]
    [InlineData(0.5, 0.5)]
    public void Plate_opacity_is_clamped(double raw, double expected) =>
        Assert.Equal(expected, CaptionMetrics.ClampPlateOpacity(raw));

    [Fact]
    public void Background_mode_none_forces_outline_and_shadow_and_zeroes_plate_opacity()
    {
        Assert.True(CaptionMetrics.IsOutlineDrawn(false, 0.80, OverlayBackgroundMode.None));
        Assert.True(CaptionMetrics.IsDropShadowDrawn(false, OverlayBackgroundMode.None));
        Assert.Equal(0.0, CaptionMetrics.EffectivePlateOpacity(OverlayBackgroundMode.None, 0.72));
        Assert.Equal(1.0, CaptionMetrics.EffectivePlateOpacity(OverlayBackgroundMode.FrostedGlass, 0.30));
        Assert.Equal(0.65, CaptionMetrics.EffectivePlateOpacity(OverlayBackgroundMode.TranslucentDark, 0.65));
    }

    [Fact]
    public void Height_depends_only_on_mode_and_font_size()
    {
        foreach (CaptionMode mode in Enum.GetValues<CaptionMode>())
        {
            for (double size = SettingsLimits.MinFontSize; size <= SettingsLimits.MaxFontSize; size += 0.5)
            {
                CaptionBlockMetrics a = CaptionMetrics.Block(mode, size, 1.3, Padding);
                CaptionBlockMetrics b = CaptionMetrics.Block(mode, size, 1.3, Padding);
                Assert.Equal(a, b);
                Assert.True(a.Height > 0);
            }
        }
    }

    [Fact]
    public void Bundled_font_line_spacings_produce_identical_constant_block_height()
    {
        // Measured OpenType hhea line spacings: Inter 1.210, Be Vietnam Pro 1.265, Segoe UI 1.330, Nunito Sans 1.364.
        double[] fontLineSpacings = [1.210, 1.265, 1.330, 1.364];

        foreach (CaptionMode mode in Enum.GetValues<CaptionMode>())
        {
            for (double size = SettingsLimits.MinFontSize; size <= SettingsLimits.MaxFontSize; size += 4)
            {
                CaptionBlockMetrics baseline = CaptionMetrics.Block(mode, size, CaptionMetrics.NormalizeLineSpacingEm(fontLineSpacings[0]), Padding);
                foreach (double spacing in fontLineSpacings)
                {
                    double normalized = CaptionMetrics.NormalizeLineSpacingEm(spacing);
                    Assert.Equal(CaptionMetrics.MinLineSpacingEm, normalized);

                    CaptionBlockMetrics block = CaptionMetrics.Block(mode, size, normalized, Padding);
                    Assert.Equal(baseline, block);
                    Assert.True(
                        CaptionMetrics.LineHeight(size, normalized) >= (size * spacing) + (2 * CaptionMetrics.OutlineThickness(size)),
                        $"Line height at size {size} must clear native glyph height ({spacing} em) + 2x outline.");
                }
            }
        }
    }
}
