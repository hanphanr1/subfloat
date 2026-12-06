using System.Globalization;
using System.Reflection;
using SubFloat.App.Features.Controller;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Controller;

/// <summary>Every state, issue and fix has calm vi + en copy; the copy follows culture changes in version order.</summary>
public sealed class StateCopyTests
{
    public static TheoryData<string> Cultures => new() { "vi", "en" };

    [Theory]
    [MemberData(nameof(Cultures))]
    public void Every_status_issue_and_fix_has_copy(string culture)
    {
        var localizer = new Localizer();
        localizer.SetCulture(culture);

        foreach (AppStatus status in Enum.GetValues<AppStatus>())
        {
            Assert.False(string.IsNullOrWhiteSpace(localizer[StateCopy.Area, StateCopy.StatusKey(status)]), $"{culture} {status}");
        }

        foreach (AppIssueCode code in Enum.GetValues<AppIssueCode>())
        {
            Assert.False(string.IsNullOrWhiteSpace(localizer[StateCopy.Area, StateCopy.TitleKey(code)]), $"{culture} {code} title");
            Assert.False(string.IsNullOrWhiteSpace(localizer[StateCopy.Area, StateCopy.DetailKey(code)]), $"{culture} {code} detail");
            Assert.False(string.IsNullOrWhiteSpace(localizer[StateCopy.Area, StateCopy.FixKey(AppIssue.FixFor(code))]), $"{culture} {code} fix");
        }

        foreach (AppFixAction fix in Enum.GetValues<AppFixAction>())
        {
            Assert.False(string.IsNullOrWhiteSpace(localizer[StateCopy.Area, StateCopy.FixKey(fix)]), $"{culture} {fix}");
        }
    }

    [Fact]
    public void Every_error_renders_a_title_detail_and_fix_in_both_languages_and_they_differ()
    {
        var vi = new Localizer();
        var en = new Localizer();
        en.SetCulture("en");

        foreach (AppIssueCode code in Enum.GetValues<AppIssueCode>())
        {
            AppState state = State(AppStatus.Error) with { Issue = AppIssue.For(code) };
            StateText viText = StateCopy.Render(state, vi);
            StateText enText = StateCopy.Render(state, en);

            Assert.NotNull(viText.IssueTitle);
            Assert.NotNull(viText.IssueDetail);
            Assert.NotNull(viText.FixLabel);
            Assert.Equal(viText.IssueTitle, viText.Pill);
            Assert.NotEqual(viText.IssueTitle, enText.IssueTitle);
            Assert.NotEqual(viText.FixLabel, enText.FixLabel);
        }
    }

    [Fact]
    public void Unreadable_wave_file_copy_is_plain_in_both_languages()
    {
        AppState state = State(AppStatus.Error) with { Issue = AppIssue.For(AppIssueCode.FileUnreadable) };
        var localizer = new Localizer();

        StateText vi = StateCopy.Render(state, localizer);
        localizer.SetCulture("en");
        StateText en = StateCopy.Render(state, localizer);

        Assert.Equal("Không đọc được tệp âm thanh", vi.IssueTitle);
        Assert.Equal("Chọn nguồn âm thanh", vi.FixLabel);
        Assert.Equal("Can't read the audio file", en.IssueTitle);
        Assert.Equal("Choose audio source", en.FixLabel);
    }

    [Fact]
    public void Pills_follow_the_spec_wording()
    {
        var localizer = new Localizer();

        Assert.Equal("Đang nạp mô hình…", StateCopy.Render(State(AppStatus.Loading), localizer).Pill);
        Assert.Equal("Đang nghe…", StateCopy.Render(State(AppStatus.Silence), localizer).Pill);
        Assert.Equal("Đã tạm dừng", StateCopy.Render(State(AppStatus.Paused), localizer).Pill);
        Assert.Equal("Đang nghe", StateCopy.Render(State(AppStatus.Listening), localizer).Status);
        Assert.Null(StateCopy.Render(State(AppStatus.Listening), localizer).Pill);
    }

    [Fact]
    public void Translation_badge_renders_with_its_reason_and_fix()
    {
        var localizer = new Localizer();
        localizer.SetCulture("en");
        AppState state = State(AppStatus.Listening) with { TranslationIssue = AppIssue.For(AppIssueCode.TranslationModelMissing, "opus-mt-en-vi") };

        StateText text = StateCopy.Render(state, localizer);

        Assert.Equal("Original only", text.Badge);
        Assert.Equal("Download model", text.BadgeFixLabel);
        Assert.NotNull(text.BadgeDetail);
        Assert.Null(text.IssueTitle);
    }

    [Fact]
    public void Culture_changes_apply_in_version_order_and_stale_ones_are_ignored()
    {
        var localizer = new Localizer();
        using var copy = new LocalizedAppState(localizer);
        copy.Apply(State(AppStatus.Paused) with { Version = 1 });
        Assert.Equal("Đã tạm dừng", copy.Text.Status);

        localizer.SetCulture("en");
        Assert.Equal("Paused", copy.Text.Status);
        Assert.Equal(1, copy.AppliedCultureVersion);

        // Out of order: version 3 (vi) arrives before version 2 (en); the late version 2 must not win.
        localizer.SetCulture("vi");
        localizer.SetCulture("en");
        localizer.SetCulture("vi");
        Assert.Equal(4, copy.AppliedCultureVersion);
        copy.OnCultureChanged(localizer, new CultureChangedEventArgs(CultureInfo.GetCultureInfo("en"), 2));
        Assert.Equal(4, copy.AppliedCultureVersion);
        Assert.Equal("Đã tạm dừng", copy.Text.Status);
    }

    [Fact]
    public void Stale_app_states_are_ignored()
    {
        var localizer = new Localizer();
        using var copy = new LocalizedAppState(localizer);
        List<StateText> raised = [];
        copy.Changed += raised.Add;

        copy.Apply(State(AppStatus.Listening) with { Version = 5 });
        copy.Apply(State(AppStatus.Loading) with { Version = 4 });
        copy.Apply(State(AppStatus.Loading) with { Version = 5 });

        Assert.Equal("Đang nghe", copy.Text.Status);
        Assert.Single(raised);
    }

    [Fact]
    public void Stale_and_repeated_culture_versions_raise_nothing()
    {
        var localizer = new Localizer();
        using var copy = new LocalizedAppState(localizer);
        localizer.SetCulture("en");
        localizer.SetCulture("vi");
        Assert.Equal(2, copy.AppliedCultureVersion);
        List<StateText> raised = [];
        copy.Changed += raised.Add;

        copy.OnCultureChanged(localizer, new CultureChangedEventArgs(CultureInfo.GetCultureInfo("en"), 1));
        copy.OnCultureChanged(localizer, new CultureChangedEventArgs(CultureInfo.GetCultureInfo("en"), 2));

        Assert.Empty(raised);
        Assert.Equal(2, copy.AppliedCultureVersion);
        Assert.Equal("Phụ đề đang tắt", copy.Text.Status);
    }

    [Fact]
    public async Task Picks_up_the_controller_state_current_at_construction()
    {
        await using var rig = new ControllerRig(modelsReady: false);
        await rig.Controller.InitializeAsync().WaitAsync(ControllerRig.Bound, TestContext.Current.CancellationToken);

        using var copy = new LocalizedAppState(new Localizer(), rig.Controller);

        Assert.Equal("Cần cài đặt", copy.Text.Status);
    }

    [Fact]
    public async Task Follows_the_controller()
    {
        await using var rig = new ControllerRig(modelsReady: false);
        var localizer = new Localizer();
        using var copy = new LocalizedAppState(localizer, rig.Controller);

        await rig.Controller.InitializeAsync().WaitAsync(ControllerRig.Bound, TestContext.Current.CancellationToken);

        Assert.Equal("Cần cài đặt", copy.Text.Status);
        Assert.Equal("Bắt đầu cài đặt", copy.Text.FixLabel);
    }

    [Fact]
    public void State_payloads_carry_ids_and_numbers_only()
    {
        // No transcript can reach a state or log: the only free strings are catalog model ids.
        string[] stringProperties = [.. new[] { typeof(AppState), typeof(AppIssue), typeof(DownloadStatus) }
            .SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            .Where(p => p.PropertyType == typeof(string))
            .Select(p => $"{p.DeclaringType!.Name}.{p.Name}")];

        Assert.Equal(["AppIssue.ModelId", "DownloadStatus.ModelId"], stringProperties.Order().ToArray());
    }

    private static AppState State(AppStatus status) =>
        new(0, status, null, null, null, CaptionMode.Dual, OverlayVisible: true, OverlayLocked: true);
}
