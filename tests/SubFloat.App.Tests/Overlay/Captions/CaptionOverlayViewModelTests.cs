using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using SubFloat.App.Features.Overlay.Captions;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Overlay.Captions;

public sealed class CaptionOverlayViewModelTests
{
    private static readonly string[] Words =
    [
        "xin", "chào", "các", "bạn", "hôm", "nay", "chúng", "ta", "sẽ", "nói", "về", "thời", "tiết", "Nghiêng",
        "the", "weather", "today", "is", "sunny", "with", "a", "light", "breeze", "extraordinarily", "東京", "서울",
    ];

    [Fact]
    public void Stale_or_repeated_snapshots_are_ignored()
    {
        var vm = NewViewModel();
        vm.AttachPresenter();

        Assert.NotEqual(CaptionChanges.None, vm.ApplySnapshot(Snapshot(5, CaptionMode.Dual, source: ["newer"])));
        Assert.Equal(CaptionChanges.None, vm.ApplySnapshot(Snapshot(5, CaptionMode.Dual, source: ["same seq"])));
        Assert.Equal(CaptionChanges.None, vm.ApplySnapshot(Snapshot(3, CaptionMode.Dual, source: ["older"])));

        Assert.Equal("newer", vm.SourceLine(0).Text);
    }

    [Fact]
    public void A_new_presenter_restarts_the_sequence_and_clears_the_lines_instantly()
    {
        var vm = NewViewModel();
        vm.AttachPresenter();
        vm.ApplySnapshot(Snapshot(40, CaptionMode.Dual, source: ["old session"]));

        vm.DetachPresenter(CaptionMode.Dual);
        Assert.True(vm.SourceLine(0).IsEmpty);
        Assert.Equal(CaptionMotionKind.None, vm.SourceMotion(0));
        Assert.False(vm.IsPlateVisible);

        vm.AttachPresenter();
        Assert.NotEqual(CaptionChanges.None, vm.ApplySnapshot(Snapshot(0, CaptionMode.Dual, source: ["new session"])));
        Assert.Equal("new session", vm.SourceLine(0).Text);
    }

    [Theory]
    [InlineData(CaptionMode.Source)]
    [InlineData(CaptionMode.Translation)]
    [InlineData(CaptionMode.Dual)]
    public void Slots_follow_the_snapshot_mode(CaptionMode mode)
    {
        var vm = NewViewModel();
        vm.AttachPresenter();
        vm.ApplySnapshot(Snapshot(1, mode, source: mode == CaptionMode.Translation ? [] : ["src"], translation: mode == CaptionMode.Source ? [] : ["dịch"]));

        Assert.Equal(mode, vm.Mode);
        Assert.Equal(mode != CaptionMode.Translation, !vm.SourceLine(0).IsEmpty);
        Assert.Equal(mode != CaptionMode.Source, !vm.TranslationLine(0).IsEmpty);
        Assert.Equal(CaptionMetrics.SlotCounts(mode), (vm.Block.SourceSlots, vm.Block.TranslationSlots));
    }

    [Fact]
    public void Appending_words_to_a_shown_line_plans_word_append_with_prefix_offset()
    {
        var vm = NewViewModel();
        vm.AttachPresenter();
        vm.ApplySnapshot(Snapshot(1, CaptionMode.Dual, source: ["xin"], sourceTransition: CaptionTrackTransition.LineAdded));
        Assert.Equal(CaptionMotionKind.Enter, vm.SourceMotion(0));

        CaptionChanges changes = vm.ApplySnapshot(Snapshot(2, CaptionMode.Dual, source: ["xin chào"], sourceTransition: CaptionTrackTransition.Updated));

        Assert.True(changes.HasFlag(CaptionChanges.Lines));
        Assert.Equal("xin chào", vm.SourceLine(0).Text);
        Assert.Equal(CaptionMotionKind.WordAppend, vm.SourceMotion(0));
        Assert.Equal("xin".Length, vm.SourceAppendFrom(0));
        Assert.Equal(CaptionMotionKind.None, vm.PlateMotion);
    }

    [Fact]
    public void Silence_auto_hide_hides_plate_first_then_fades_captions_and_speech_wakes_immediately()
    {
        var vm = NewViewModel();
        vm.AttachPresenter();
        vm.ApplySnapshot(Snapshot(1, CaptionMode.Dual, source: ["hello"], sourceTransition: CaptionTrackTransition.LineAdded));
        Assert.True(vm.IsPlateVisible);
        Assert.True(vm.AreCaptionsVisible);

        CaptionChanges plateHide = vm.ApplySilenceAutoHide(SilenceAutoHideStage.PlateHidden);
        Assert.True(plateHide.HasFlag(CaptionChanges.Plate));
        Assert.False(vm.IsPlateVisible);
        Assert.Equal(CaptionMotionKind.PlateHide, vm.PlateMotion);
        Assert.True(vm.AreCaptionsVisible);

        CaptionChanges captionsHide = vm.ApplySilenceAutoHide(SilenceAutoHideStage.Hidden);
        Assert.True(captionsHide.HasFlag(CaptionChanges.Silence));
        Assert.False(vm.AreCaptionsVisible);
        Assert.Equal(CaptionMotionKind.SilenceHide, vm.CaptionsVisibilityMotion);

        CaptionChanges wake = vm.ApplySnapshot(Snapshot(2, CaptionMode.Dual, source: ["hello again"], sourceTransition: CaptionTrackTransition.Updated));
        Assert.True(wake.HasFlag(CaptionChanges.Silence));
        Assert.True(wake.HasFlag(CaptionChanges.Plate));
        Assert.True(vm.AreCaptionsVisible);
        Assert.True(vm.IsPlateVisible);
        Assert.Equal(CaptionMotionKind.SilenceWake, vm.CaptionsVisibilityMotion);
    }

    [Fact]
    public void The_plate_fades_in_with_the_first_text_and_out_after_expiry()
    {
        var vm = NewViewModel();
        vm.AttachPresenter();

        vm.ApplySnapshot(Snapshot(1, CaptionMode.Dual, source: ["hi"], sourceTransition: CaptionTrackTransition.LineAdded));
        Assert.True(vm.IsPlateVisible);
        Assert.Equal(CaptionMotionKind.PlateShow, vm.PlateMotion);

        vm.ApplySnapshot(Snapshot(2, CaptionMode.Dual, source: [], sourceTransition: CaptionTrackTransition.Expired));
        Assert.False(vm.IsPlateVisible);
        Assert.Equal(CaptionMotionKind.PlateHide, vm.PlateMotion);
        Assert.Equal(CaptionMotionKind.Expire, vm.SourceMotion(0));
    }

    [Fact]
    public void A_mode_switch_from_the_hotkey_changes_the_plate_instantly()
    {
        var vm = NewViewModel();
        vm.AttachPresenter();
        vm.ApplySnapshot(Snapshot(1, CaptionMode.Translation, translation: []));

        vm.ApplySnapshot(Snapshot(2, CaptionMode.Source, source: ["only source"], sourceTransition: CaptionTrackTransition.ModeChanged, translationTransition: CaptionTrackTransition.ModeChanged));

        Assert.True(vm.IsPlateVisible);
        Assert.Equal(CaptionMotionKind.None, vm.PlateMotion);
        Assert.Equal(CaptionMotionKind.None, vm.SourceMotion(0));
    }

    [Fact]
    public void Pill_copy_follows_the_ui_language_and_ignores_out_of_order_culture_events()
    {
        var localizer = new Localizer();
        var vm = new CaptionOverlayViewModel(localizer);
        vm.AttachPresenter();
        vm.ApplySnapshot(Snapshot(1, CaptionMode.Dual, pill: new CaptionPillState(CaptionPillKind.Paused, true)));
        Assert.Equal("Đã tạm dừng", vm.PillText);
        Assert.Equal("Kéo để di chuyển", vm.DragHintText);
        Assert.Equal(CaptionMotionKind.PillShow, vm.PillMotion);

        localizer.SetCulture("en");
        Assert.True(vm.ApplyCulture(new CultureChangedEventArgs(CultureInfo.GetCultureInfo("en"), 2)).HasFlag(CaptionChanges.Text));
        Assert.Equal("Paused", vm.PillText);
        Assert.Equal("Drag to move", vm.DragHintText);
        Assert.Equal("Lock position", vm.LockButtonText);
        Assert.Equal(CaptionMotionKind.None, vm.PillMotion);

        Assert.Equal(CaptionChanges.None, vm.ApplyCulture(new CultureChangedEventArgs(CultureInfo.GetCultureInfo("vi"), 1)));
        Assert.Equal("Paused", vm.PillText);
    }

    [Theory]
    [InlineData("SourceUnreadable", "Không đọc được nguồn âm thanh")]
    [InlineData(null, "Phụ đề đã dừng")]
    public void An_error_pill_shows_the_short_reason(string? reason, string expected)
    {
        var vm = NewViewModel();
        vm.AttachPresenter();
        vm.ApplySnapshot(Snapshot(1, CaptionMode.Dual, pill: new CaptionPillState(CaptionPillKind.Error, true, reason)));

        Assert.True(vm.IsPillVisible);
        Assert.Equal(CaptionPillKind.Error, vm.PillKind);
        Assert.Equal(expected, vm.PillText);
    }

    [Fact]
    public void Translation_unavailable_shows_a_badge_beside_the_captions_not_a_pill()
    {
        var vm = NewViewModel();
        vm.AttachPresenter();
        vm.ApplySnapshot(Snapshot(
            1,
            CaptionMode.Dual,
            source: ["only the source"],
            pill: new CaptionPillState(CaptionPillKind.TranslationUnavailable, true, "Timeout")));

        Assert.True(vm.IsBadgeVisible);
        Assert.Equal("Chỉ phụ đề gốc", vm.BadgeText);
        Assert.False(vm.IsPillVisible);
        Assert.True(vm.IsPlateVisible);
    }

    [Fact]
    public void A_hidden_overlay_snapshot_shows_nothing()
    {
        var vm = NewViewModel();
        vm.AttachPresenter();
        vm.ApplySnapshot(Snapshot(1, CaptionMode.Dual, source: ["x"], pill: new CaptionPillState(CaptionPillKind.Paused, true), visible: false));

        Assert.False(vm.IsPillVisible);
        Assert.False(vm.IsPlateVisible);
        Assert.True(vm.SourceLine(0).IsEmpty);
    }

    [Fact]
    public void Without_a_presenter_the_app_state_drives_the_pill()
    {
        var vm = NewViewModel();

        vm.ApplyAppPill(CaptionMode.Translation, CaptionPillKind.LoadingModel, text: null);
        Assert.True(vm.IsPillVisible);
        Assert.Equal("Đang nạp mô hình…", vm.PillText);
        Assert.Equal(CaptionMode.Translation, vm.Mode);

        vm.ApplyAppPill(CaptionMode.Translation, CaptionPillKind.Error, "Không nạp được mô hình");
        Assert.Equal("Không nạp được mô hình", vm.PillText);

        vm.ApplyAppPill(CaptionMode.Translation, CaptionPillKind.None, null);
        Assert.False(vm.IsPillVisible);
        Assert.Equal(CaptionMotionKind.PillHide, vm.PillMotion);
    }

    [Fact]
    public void The_app_pill_is_ignored_while_a_presenter_drives_the_overlay()
    {
        var vm = NewViewModel();
        vm.AttachPresenter();
        vm.ApplySnapshot(Snapshot(1, CaptionMode.Dual, pill: new CaptionPillState(CaptionPillKind.Paused, true)));

        vm.ApplyAppPill(CaptionMode.Dual, CaptionPillKind.LoadingModel, null);

        Assert.Equal(CaptionPillKind.Paused, vm.PillKind);
    }

    [Fact]
    public void Settings_apply_with_the_forced_outline_and_clamped_ranges()
    {
        var vm = NewViewModel();

        CaptionChanges changes = vm.ApplySettings(new CaptionSettings
        {
            VisualStyle = CaptionVisualStyle.Custom,
            FontSize = 200,
            PlateOpacity = 0.5,
            Outline = false,
            FontFamily = CaptionSettings.DefaultFontFamily,
        });

        Assert.True(changes.HasFlag(CaptionChanges.Layout));
        Assert.Equal(64, vm.FontSize);
        Assert.Equal(0.5, vm.PlateOpacity);
        Assert.True(vm.IsOutlineDrawn);
        Assert.Equal(CaptionChanges.None, vm.ApplySettings(new CaptionSettings
        {
            VisualStyle = CaptionVisualStyle.Custom,
            FontSize = 200,
            PlateOpacity = 0.5,
            Outline = false,
        }));

        CaptionChanges style = vm.ApplySettings(new CaptionSettings
        {
            VisualStyle = CaptionVisualStyle.Custom,
            FontSize = 200,
            PlateOpacity = 0.9,
            Outline = false,
        });
        Assert.Equal(0.80, vm.PlateOpacity);
        Assert.False(vm.IsOutlineDrawn);
        Assert.False(style.HasFlag(CaptionChanges.Layout));
        Assert.True(style.HasFlag(CaptionChanges.Style));
    }

    [Fact]
    public void Cells_per_line_come_from_the_width_the_font_and_the_mode()
    {
        var vm = NewViewModel();
        vm.ApplySettings(new CaptionSettings { FontSize = 28 });

        vm.ApplyAppPill(CaptionMode.Dual, CaptionPillKind.None, null);
        int dual = vm.CellsPerLine(960, 0.56);
        vm.ApplyAppPill(CaptionMode.Source, CaptionPillKind.None, null);
        int source = vm.CellsPerLine(960, 0.56);

        Assert.Equal(CaptionMetrics.CellsPerLine(960, CaptionPlatePadding.Default, 28, 0.56), dual);
        Assert.Equal(CaptionMetrics.CellsPerLine(960, CaptionPlatePadding.Default, 22.4, 0.56), source);
    }

    [Theory]
    [InlineData(CaptionMode.Source)]
    [InlineData(CaptionMode.Translation)]
    [InlineData(CaptionMode.Dual)]
    public void Block_size_is_identical_before_and_after_200_caption_updates(CaptionMode mode)
    {
        var clock = new CaptionTestClock();
        int cells = CaptionMetrics.CellsPerLine(960, CaptionPlatePadding.Default, 28, CaptionMetrics.DefaultCellEm);
        using var presenter = new CaptionPresenter(new CaptionPresenterOptions { Mode = mode, CellsPerLine = cells }, clock);
        var vm = NewViewModel();
        vm.ApplySettings(new CaptionSettings { FontSize = 28 });
        vm.AttachPresenter();
        presenter.SnapshotChanged += (_, s) => vm.ApplySnapshot(s);
        vm.ApplySnapshot(presenter.CurrentSnapshot);
        CaptionBlockMetrics before = vm.Block;

        var random = new Random(31);
        long segment = 1;
        var committed = new StringBuilder();
        for (int update = 0; update < 200; update++)
        {
            string word = Words[random.Next(Words.Length)];
            int roll = random.Next(10);
            if (roll < 6)
            {
                committed.Append(word).Append(' ');
                presenter.UpdatePartial(new CaptionPartialUpdate(segment, committed.ToString().TrimEnd(), Words[random.Next(Words.Length)], "en"));
            }
            else if (roll < 8)
            {
                presenter.ApplyFinal(new CaptionFinalUpdate(segment, (committed + word).Trim(), TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));
                presenter.UpdateTranslation(new CaptionTranslationUpdate(segment, "bản dịch " + word + " " + segment, IsFinal: true));
                committed.Clear();
                segment++;
            }
            else
            {
                clock.Advance(TimeSpan.FromMilliseconds(random.Next(100, 3_000)));
            }

            CaptionPresentationSnapshot snapshot = presenter.CurrentSnapshot;
            Assert.Equal(before, vm.Block);
            Assert.Equal(snapshot.SourceLines.Length, vm.Block.SourceSlots);
            Assert.Equal(snapshot.TranslationLines.Length, vm.Block.TranslationSlots);
            for (int slot = 0; slot < CaptionMetrics.LinesPerTrack; slot++)
            {
                Assert.InRange(vm.SourceLine(slot).CellWidth, 0, cells);
                Assert.InRange(vm.TranslationLine(slot).CellWidth, 0, cells);
            }
        }

        Assert.Equal(before, vm.Block);
        Assert.Equal(before.Height, CaptionMetrics.Block(mode, 28, CaptionMetrics.MinLineSpacingEm, CaptionPlatePadding.Default).Height);
    }

    [Fact]
    public void Switching_to_and_from_cinematic_bold_raises_layout_change_while_same_weight_presets_do_not()
    {
        CaptionOverlayViewModel vm = NewViewModel();
        vm.ApplySettings(new CaptionSettings { VisualStyle = CaptionVisualStyle.Minimal });

        CaptionChanges sameWeight = vm.ApplySettings(new CaptionSettings { VisualStyle = CaptionVisualStyle.FrostedGlassPro });
        Assert.True((sameWeight & CaptionChanges.Style) != 0);
        Assert.Equal(CaptionChanges.None, sameWeight & CaptionChanges.Layout);

        CaptionChanges toBold = vm.ApplySettings(new CaptionSettings { VisualStyle = CaptionVisualStyle.Cinematic });
        Assert.True((toBold & CaptionChanges.Layout) != 0);
        Assert.True((toBold & CaptionChanges.Style) != 0);

        CaptionChanges fromBold = vm.ApplySettings(new CaptionSettings { VisualStyle = CaptionVisualStyle.Minimal });
        Assert.True((fromBold & CaptionChanges.Layout) != 0);
        Assert.True((fromBold & CaptionChanges.Style) != 0);

        // Normalized line-spacing inputs keep Block.Height identical across Inter / Be Vietnam Pro / Nunito Sans.
        vm.SetLayoutInputs(1.210, CaptionPlatePadding.Default);
        double interHeight = vm.Block.Height;
        vm.SetLayoutInputs(1.265, CaptionPlatePadding.Default);
        double beVietnamHeight = vm.Block.Height;
        vm.SetLayoutInputs(1.364, CaptionPlatePadding.Default);
        double nunitoHeight = vm.Block.Height;
        Assert.Equal(interHeight, beVietnamHeight);
        Assert.Equal(interHeight, nunitoHeight);
    }

    /// <summary>Plate and auto-hide tests exercise Custom. A fresh view model is Minimal and never shows a plate.</summary>
    private static CaptionOverlayViewModel NewViewModel()
    {
        var vm = new CaptionOverlayViewModel(new Localizer());
        vm.ApplySettings(new CaptionSettings { VisualStyle = CaptionVisualStyle.Custom });
        return vm;
    }

    [Fact]
    public void A_fresh_minimal_overlay_never_shows_a_plate()
    {
        var vm = new CaptionOverlayViewModel(new Localizer());
        Assert.Equal(CaptionVisualStyle.Minimal, vm.VisualStyle);
        Assert.False(vm.IsPlateVisible);

        vm.AttachPresenter();
        vm.ApplySnapshot(Snapshot(
            1,
            CaptionMode.Dual,
            source: ["hello"],
            translation: ["xin chào"],
            sourceTransition: CaptionTrackTransition.LineAdded));

        Assert.Equal(OverlayBackgroundMode.None, vm.EffectiveBackgroundMode);
        Assert.Equal(0.0, vm.EffectivePlateOpacity);
        Assert.False(vm.IsPlateVisible);
    }

    internal static CaptionPresentationSnapshot Snapshot(
        long sequence,
        CaptionMode mode,
        string[]? source = null,
        string[]? translation = null,
        CaptionPillState pill = default,
        CaptionTrackTransition sourceTransition = CaptionTrackTransition.Updated,
        CaptionTrackTransition translationTransition = CaptionTrackTransition.Updated,
        bool visible = true) =>
        new(
            mode == CaptionMode.Translation ? [] : Lines(source ?? [], 100),
            mode == CaptionMode.Source ? [] : Lines(translation ?? [], 200),
            mode,
            pill,
            visible,
            IsSameLanguageActive: false,
            sourceTransition,
            translationTransition,
            SourceScrollDelta: 0,
            TranslationScrollDelta: 0,
            sequence,
            ExpiresAtUtc: null);

    private static ImmutableArray<CaptionLine> Lines(string[] texts, long firstId)
    {
        var lines = new CaptionLine[CaptionMetrics.LinesPerTrack];
        for (int i = 0; i < lines.Length; i++)
        {
            lines[i] = i < texts.Length ? CaptionMotionTests.Line(firstId + i, texts[i], tailFrom: -1) : CaptionLine.Empty;
        }

        return [.. lines];
    }
}
