using SubFloat.App.Features.Overlay.Windowing;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Overlay.Windowing;

/// <summary>
/// SPEC §5.2: presets, position remembered per monitor id, and the fallback to bottom-centre of the primary monitor
/// when the remembered monitor is gone.
/// </summary>
public sealed class OverlayPlacementStoreTests
{
    // Primary 1080p at 100 %, secondary 4K at 150 % to the left (negative coordinates), taskbar at the bottom.
    private static readonly OverlayMonitor Primary = new(
        @"\\.\DISPLAY1", new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), 96, IsPrimary: true);

    private static readonly OverlayMonitor Secondary = new(
        @"\\.\DISPLAY2", new PixelRect(-3840, 0, 3840, 2160), new PixelRect(-3840, 0, 3840, 2100), 144, IsPrimary: false);

    private static readonly OverlayMonitor[] Both = [Secondary, Primary];

    [Fact]
    public void Defaults_place_the_overlay_bottom_centre_of_the_primary_monitor()
    {
        var store = new OverlayPlacementStore(new OverlaySettings());

        OverlayPlacementResult result = store.Resolve(Both, widthDips: 960, heightDips: 120);

        int margin = OverlayPresets.EdgeMarginPixels(96);
        Assert.Same(Primary, result.Monitor);
        Assert.False(result.FellBack);
        Assert.Equal(new PixelRect(480, 1040 - margin - 120, 960, 120), result.Rect);
    }

    [Fact]
    public void Window_is_sized_to_the_caption_block_in_the_target_monitor_dpi_not_the_screen()
    {
        var settings = new OverlaySettings { MonitorId = Secondary.Id };
        var store = new OverlayPlacementStore(settings);

        OverlayPlacementResult result = store.Resolve(Both, widthDips: 960, heightDips: 120);

        Assert.Same(Secondary, result.Monitor);
        Assert.Equal(1440, result.Rect.Width);
        Assert.Equal(180, result.Rect.Height);
        Assert.True(result.Rect.Width < Secondary.WorkArea.Width);
        Assert.True(result.Rect.Height < Secondary.WorkArea.Height);
    }

    [Fact]
    public void Caption_block_wider_than_the_work_area_is_capped_to_it()
    {
        var store = new OverlayPlacementStore(new OverlaySettings());

        OverlayPlacementResult result = store.Resolve([Primary], widthDips: 5000, heightDips: 5000);

        Assert.Equal(Primary.WorkArea, result.Rect);
    }

    [Theory]
    [InlineData(OverlayPreset.BottomCenter, 480, 1040 - 48 - 100)]
    [InlineData(OverlayPreset.BottomLeft, 48, 1040 - 48 - 100)]
    [InlineData(OverlayPreset.BottomRight, 1920 - 48 - 960, 1040 - 48 - 100)]
    [InlineData(OverlayPreset.TopCenter, 480, 48)]
    [InlineData(OverlayPreset.TopLeft, 48, 48)]
    [InlineData(OverlayPreset.TopRight, 1920 - 48 - 960, 48)]
    [InlineData(OverlayPreset.Center, 480, 470)]
    public void Presets_are_the_non_drag_placement_path(OverlayPreset preset, int left, int top)
    {
        Assert.Equal(48, OverlayPresets.EdgeMarginPixels(96));

        PixelRect rect = OverlayPresets.Place(preset, Primary.WorkArea, width: 960, height: 100, margin: 48);

        Assert.Equal(new PixelRect(left, top, 960, 100), rect);
    }

    [Fact]
    public void Preset_margin_scales_with_dpi()
    {
        Assert.Equal(72, OverlayPresets.EdgeMarginPixels(144));
    }

    [Fact]
    public void Custom_preset_without_a_saved_position_places_like_bottom_centre()
    {
        PixelRect custom = OverlayPresets.Place(OverlayPreset.Custom, Primary.WorkArea, 960, 100, 48);

        Assert.Equal(OverlayPresets.Place(OverlayPreset.BottomCenter, Primary.WorkArea, 960, 100, 48), custom);
    }

    [Fact]
    public void Choosing_a_preset_overrides_the_dragged_position_but_keeps_it_stored()
    {
        var settings = new OverlaySettings();
        var store = new OverlayPlacementStore(settings);
        store.Save(Primary, new PixelRect(100, 100, 960, 120));

        store.SetPreset(OverlayPreset.TopRight);
        OverlayPlacementResult result = store.Resolve(Both, 960, 120);

        Assert.Equal(OverlayPreset.TopRight, settings.Preset);
        Assert.True(settings.Placements.ContainsKey(Primary.Id));
        Assert.Equal(OverlayPresets.Place(OverlayPreset.TopRight, Primary.WorkArea, 960, 120, 48), result.Rect);
    }

    [Fact]
    public void Saved_position_is_restored_per_monitor_id()
    {
        var settings = new OverlaySettings();
        var store = new OverlayPlacementStore(settings);
        var onPrimary = new PixelRect(200, 300, 960, 120);
        var onSecondary = new PixelRect(-3000, 1500, 1440, 180);

        store.Save(Primary, onPrimary);
        store.Save(Secondary, onSecondary);

        Assert.Equal(OverlayPreset.Custom, settings.Preset);
        Assert.Equal(Secondary.Id, settings.MonitorId);
        Assert.Equal(2, settings.Placements.Count);
        Assert.Equal(onSecondary, store.Resolve(Both, 960, 120).Rect);

        settings.MonitorId = Primary.Id;
        Assert.Equal(onPrimary, store.Resolve(Both, 960, 120).Rect);
    }

    [Fact]
    public void Saved_position_is_stored_as_the_centre_fraction_of_the_work_area()
    {
        var settings = new OverlaySettings();
        var store = new OverlayPlacementStore(settings);

        store.Save(Primary, new PixelRect(480, 800, 960, 120));

        OverlayPlacement placement = settings.Placements[Primary.Id];
        Assert.Equal(0.5, placement.X, precision: 10);
        Assert.Equal(860.0 / 1040.0, placement.Y, precision: 10);
    }

    [Fact]
    public void Saved_position_survives_a_settings_round_trip_through_json()
    {
        var settings = new AppSettings();
        new OverlayPlacementStore(settings.Overlay).Save(Secondary, new PixelRect(-2500, 900, 1440, 180));

        AppSettings reloaded = SettingsJson.Deserialize(SettingsJson.Serialize(settings));
        OverlayPlacementResult result = new OverlayPlacementStore(reloaded.Overlay).Resolve(Both, 960, 120);

        Assert.Same(Secondary, result.Monitor);
        Assert.Equal(new PixelRect(-2500, 900, 1440, 180), result.Rect);
    }

    [Fact]
    public void Monitor_ids_match_regardless_of_letter_case()
    {
        var settings = new OverlaySettings();
        var store = new OverlayPlacementStore(settings);
        store.Save(Secondary, new PixelRect(-3000, 1500, 1440, 180));
        settings.MonitorId = Secondary.Id.ToLowerInvariant();

        OverlayPlacementResult result = store.Resolve(Both, 960, 120);

        Assert.Same(Secondary, result.Monitor);
        Assert.Equal(new PixelRect(-3000, 1500, 1440, 180), result.Rect);
    }

    [Fact]
    public void Missing_monitor_falls_back_to_bottom_centre_of_the_primary_monitor()
    {
        var settings = new OverlaySettings();
        var store = new OverlayPlacementStore(settings);
        store.Save(Primary, new PixelRect(100, 100, 960, 120));
        store.Save(Secondary, new PixelRect(-3000, 1500, 1440, 180));

        OverlayPlacementResult result = store.Resolve([Primary], 960, 120);

        Assert.True(result.FellBack);
        Assert.Same(Primary, result.Monitor);
        Assert.Equal(OverlayPresets.Place(OverlayPreset.BottomCenter, Primary.WorkArea, 960, 120, 48), result.Rect);
    }

    [Theory]
    [InlineData(OverlayPreset.TopCenter)]
    [InlineData(OverlayPreset.TopLeft)]
    [InlineData(OverlayPreset.BottomRight)]
    [InlineData(OverlayPreset.Center)]
    public void A_preset_chosen_while_the_remembered_monitor_is_gone_applies_on_the_fallback_monitor(OverlayPreset preset)
    {
        var settings = new OverlaySettings();
        var store = new OverlayPlacementStore(settings);
        store.Save(Secondary, new PixelRect(-3000, 1500, 1440, 180));

        store.SetPreset(preset);
        OverlayPlacementResult result = store.Resolve([Primary], 960, 120);

        Assert.True(result.FellBack);
        Assert.Same(Primary, result.Monitor);
        Assert.Equal(OverlayPresets.Place(preset, Primary.WorkArea, 960, 120, 48), result.Rect);
        Assert.Equal(Secondary.Id, settings.MonitorId);
    }

    [Fact]
    public void Top_centre_after_unplugging_the_dragged_to_monitor_goes_to_the_top()
    {
        var store = new OverlayPlacementStore(new OverlaySettings());
        store.Save(Secondary, new PixelRect(-3000, 1500, 1440, 180));

        store.SetPreset(OverlayPreset.TopCenter);

        Assert.Equal(48, store.Resolve([Primary], 960, 120).Rect.Top);
    }

    [Fact]
    public void A_null_saved_position_falls_back_to_bottom_centre_instead_of_throwing()
    {
        var settings = new OverlaySettings { MonitorId = Primary.Id, Preset = OverlayPreset.Custom };
        settings.Placements[Primary.Id] = null!;
        var store = new OverlayPlacementStore(settings);

        OverlayPlacementResult result = store.Resolve(Both, 960, 120);

        Assert.False(result.FellBack);
        Assert.Equal(OverlayPresets.Place(OverlayPreset.BottomCenter, Primary.WorkArea, 960, 120, 48), result.Rect);
    }

    [Fact]
    public void Fallback_does_not_forget_the_missing_monitor_so_it_restores_when_it_returns()
    {
        var settings = new OverlaySettings();
        var store = new OverlayPlacementStore(settings);
        store.Save(Secondary, new PixelRect(-3000, 1500, 1440, 180));

        _ = store.Resolve([Primary], 960, 120);
        OverlayPlacementResult back = store.Resolve(Both, 960, 120);

        Assert.Equal(Secondary.Id, settings.MonitorId);
        Assert.False(back.FellBack);
        Assert.Equal(new PixelRect(-3000, 1500, 1440, 180), back.Rect);
    }

    [Fact]
    public void Restored_position_is_clamped_into_a_work_area_that_shrank()
    {
        var settings = new OverlaySettings();
        var store = new OverlayPlacementStore(settings);
        store.Save(Primary, new PixelRect(960, 920, 960, 120)); // right/bottom edges touching the 1920x1040 work area
        var smaller = Primary with { WorkArea = new PixelRect(0, 0, 1280, 680) };

        PixelRect rect = store.Resolve([smaller], 960, 120).Rect;

        Assert.True(rect.Left >= 0 && rect.Right <= 1280, rect.ToString());
        Assert.True(rect.Top >= 0 && rect.Bottom <= 680, rect.ToString());
    }

    [Fact]
    public void Without_a_primary_flag_the_first_monitor_is_used()
    {
        var a = Secondary;
        var b = Primary with { IsPrimary = false };

        OverlayPlacementResult result = new OverlayPlacementStore(new OverlaySettings()).Resolve([a, b], 960, 120);

        Assert.Same(a, result.Monitor);
    }

    [Fact]
    public void Resolving_with_no_monitors_or_bad_sizes_is_rejected()
    {
        var store = new OverlayPlacementStore(new OverlaySettings());

        Assert.Throws<ArgumentException>(() => store.Resolve([], 960, 120));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.Resolve(Both, double.NaN, 120));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.Resolve(Both, 960, -1));
    }

    [Fact]
    public void Monitor_lookup_prefers_the_monitor_containing_the_point_then_the_nearest()
    {
        Assert.Same(Secondary, OverlayMonitors.FromPoint(Both, -10, 500));
        Assert.Same(Primary, OverlayMonitors.FromPoint(Both, 10, 500));
        Assert.Same(Primary, OverlayMonitors.FromPoint(Both, 2500, 500)); // off-screen right: nearest is primary
        Assert.Same(Secondary, OverlayMonitors.FromPoint(Both, -5000, 3000)); // off-screen bottom-left
    }

    [Fact]
    public void Primary_lookup_and_id_lookup()
    {
        Assert.Same(Primary, OverlayMonitors.Primary(Both));
        Assert.Same(Secondary, OverlayMonitors.FindById(Both, @"\\.\display2"));
        Assert.Null(OverlayMonitors.FindById(Both, @"\\.\DISPLAY9"));
        Assert.Null(OverlayMonitors.FindById(Both, null));
    }
}
