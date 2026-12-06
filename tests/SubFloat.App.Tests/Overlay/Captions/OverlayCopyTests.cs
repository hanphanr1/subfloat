using SubFloat.App.Features.Overlay.Captions;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Localization;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Translation.Scheduling;
using Xunit;

namespace SubFloat.App.Tests.Overlay.Captions;

public sealed class OverlayCopyTests
{
    public static TheoryData<string> AllKeys()
    {
        var data = new TheoryData<string>();
        foreach (string key in OverlayCopy.AllKeys)
        {
            data.Add(key);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(AllKeys))]
    public void Every_overlay_key_has_distinct_vietnamese_and_english_copy(string key)
    {
        var localizer = new Localizer();
        string vi = localizer[OverlayCopy.Area, key];
        localizer.SetCulture("en");
        string en = localizer[OverlayCopy.Area, key];

        Assert.False(string.IsNullOrWhiteSpace(vi), $"{key} vi");
        Assert.False(string.IsNullOrWhiteSpace(en), $"{key} en");
        Assert.NotEqual(en, vi);
    }

    [Fact]
    public void Vietnamese_is_the_default_and_matches_the_design_contract()
    {
        var localizer = new Localizer();

        Assert.Equal("Kéo để di chuyển", localizer[OverlayCopy.Area, OverlayCopy.DragHint]);
        Assert.Equal("Khóa vị trí", localizer[OverlayCopy.Area, OverlayCopy.LockButton]);
        Assert.Equal("Đang nạp mô hình…", localizer[OverlayCopy.Area, OverlayCopy.PillKey(CaptionPillKind.LoadingModel, null)]);
        Assert.Equal("Đang nghe…", localizer[OverlayCopy.Area, OverlayCopy.PillKey(CaptionPillKind.Listening, null)]);
        Assert.Equal("Đã tạm dừng", localizer[OverlayCopy.Area, OverlayCopy.PillKey(CaptionPillKind.Paused, null)]);
    }

    [Fact]
    public void English_copy_matches_the_design_contract()
    {
        var localizer = new Localizer();
        localizer.SetCulture("en");

        Assert.Equal("Drag to move", localizer[OverlayCopy.Area, OverlayCopy.DragHint]);
        Assert.Equal("Lock position", localizer[OverlayCopy.Area, OverlayCopy.LockButton]);
        Assert.Equal("Loading model…", localizer[OverlayCopy.Area, OverlayCopy.PillKey(CaptionPillKind.LoadingModel, null)]);
    }

    [Fact]
    public void Every_pipeline_error_has_its_own_pill_reason()
    {
        foreach (CaptionPipelineError error in Enum.GetValues<CaptionPipelineError>())
        {
            if (error == CaptionPipelineError.None)
            {
                continue;
            }

            string key = OverlayCopy.PillKey(CaptionPillKind.Error, error.ToString());
            Assert.Contains(key, OverlayCopy.AllKeys);
            Assert.NotEqual(OverlayCopy.ErrorGeneric, key);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("SomethingNew")]
    [InlineData("None")]
    public void Unknown_error_reasons_fall_back_to_the_generic_pill(string? reason) =>
        Assert.Equal(OverlayCopy.ErrorGeneric, OverlayCopy.PillKey(CaptionPillKind.Error, reason));

    [Fact]
    public void Translation_unavailable_uses_the_badge_for_every_reason()
    {
        foreach (TranslationUnavailableReason reason in Enum.GetValues<TranslationUnavailableReason>())
        {
            Assert.Equal(OverlayCopy.BadgeSourceOnly, OverlayCopy.PillKey(CaptionPillKind.TranslationUnavailable, reason.ToString()));
        }
    }

    [Fact]
    public void A_hidden_pill_has_no_key() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => OverlayCopy.PillKey(CaptionPillKind.None, null));
}
