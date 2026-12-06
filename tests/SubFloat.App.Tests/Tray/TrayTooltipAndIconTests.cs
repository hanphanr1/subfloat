using SubFloat.App.Design;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Hotkeys;
using SubFloat.App.Features.Tray;
using SubFloat.Core.Hotkeys;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Tray;

public sealed class TrayTooltipAndIconTests
{
    [Theory]
    [InlineData(AppStatus.Off, false, false, TrayIconKind.Idle)]
    [InlineData(AppStatus.SetupRequired, false, false, TrayIconKind.Idle)]
    [InlineData(AppStatus.Silence, false, false, TrayIconKind.Idle)]
    [InlineData(AppStatus.Listening, false, false, TrayIconKind.Listening)]
    [InlineData(AppStatus.Paused, false, false, TrayIconKind.Paused)]
    [InlineData(AppStatus.Loading, false, false, TrayIconKind.Loading)]
    [InlineData(AppStatus.Downloading, false, false, TrayIconKind.Loading)]
    [InlineData(AppStatus.Slow, false, false, TrayIconKind.Warning)]
    [InlineData(AppStatus.Error, false, false, TrayIconKind.Error)]
    [InlineData(AppStatus.Listening, true, false, TrayIconKind.Warning)]
    [InlineData(AppStatus.Silence, true, false, TrayIconKind.Warning)]
    [InlineData(AppStatus.Off, false, true, TrayIconKind.Warning)]
    [InlineData(AppStatus.Listening, false, true, TrayIconKind.Listening)]
    [InlineData(AppStatus.Error, true, true, TrayIconKind.Error)]
    public void Icon_resolver_maps_every_state_to_distinct_geometry_and_taskbar_variant(
        AppStatus status,
        bool hasTranslationIssue,
        bool hasHotkeyConflict,
        TrayIconKind expected)
    {
        var state = new AppState(
            1,
            status,
            status == AppStatus.Error ? AppIssue.For(AppIssueCode.AudioDeviceLost) : null,
            hasTranslationIssue ? AppIssue.For(AppIssueCode.EndpointUnreachable) : null,
            null,
            CaptionMode.Dual,
            OverlayVisible: true,
            OverlayLocked: true);

        TrayIconKind kind = TrayIconResolver.ResolveKind(state, hasHotkeyConflict);
        Assert.Equal(expected, kind);

        string darkKey = TrayIconResolver.ResolveResourceKey(state, hasHotkeyConflict, lightTaskbar: false);
        string lightKey = TrayIconResolver.ResolveResourceKey(state, hasHotkeyConflict, lightTaskbar: true);

        Assert.Equal(TrayIconCatalog.GetResourceKey(expected, lightTaskbar: false), darkKey);
        Assert.Equal(TrayIconCatalog.GetResourceKey(expected, lightTaskbar: true), lightKey);
        Assert.NotEqual(darkKey, lightKey);
    }

    [Fact]
    public void Tooltip_shows_remote_indicator_when_non_loopback_endpoint_is_active_and_omits_it_otherwise()
    {
        var localizer = new Localizer();
        var state = new AppState(1, AppStatus.Listening, null, null, null, CaptionMode.Dual, true, true);
        StateText viText = StateCopy.Render(state, localizer);

        string localOnlyVi = TrayTooltipFormatter.Format(viText, HotkeyRegistrationSnapshot.Empty, remoteEndpointActive: false, localizer);
        Assert.Equal("SubFloat — Đang nghe", localOnlyVi);
        Assert.DoesNotContain("Văn bản được gửi ra khỏi thiết bị này", localOnlyVi, StringComparison.Ordinal);

        string remoteVi = TrayTooltipFormatter.Format(viText, HotkeyRegistrationSnapshot.Empty, remoteEndpointActive: true, localizer);
        Assert.Contains("SubFloat — Đang nghe", remoteVi, StringComparison.Ordinal);
        Assert.Contains("Văn bản được gửi ra khỏi thiết bị này", remoteVi, StringComparison.Ordinal);
        Assert.True(remoteVi.Length <= TrayTooltipFormatter.MaxTooltipLength);

        localizer.SetCulture("en");
        StateText enText = StateCopy.Render(state, localizer);

        string localOnlyEn = TrayTooltipFormatter.Format(enText, HotkeyRegistrationSnapshot.Empty, remoteEndpointActive: false, localizer);
        Assert.Equal("SubFloat — Listening", localOnlyEn);
        Assert.DoesNotContain("Text leaves this device", localOnlyEn, StringComparison.Ordinal);

        string remoteEn = TrayTooltipFormatter.Format(enText, HotkeyRegistrationSnapshot.Empty, remoteEndpointActive: true, localizer);
        Assert.Contains("SubFloat — Listening", remoteEn, StringComparison.Ordinal);
        Assert.Contains("Text leaves this device", remoteEn, StringComparison.Ordinal);
        Assert.True(remoteEn.Length <= TrayTooltipFormatter.MaxTooltipLength);
    }

    [Fact]
    public void Tooltip_stays_within_windows_127_char_limit_across_all_states_conflicts_and_remote_indicator()
    {
        var localizer = new Localizer();
        var singleConflict = new HotkeyRegistrationSnapshot(
            1,
            [
                new(HotkeyAction.ShowHideCaptions, HotkeyDefaults.ShowHideCaptions, "Ctrl+Alt+C", HotkeyRegistrationStatus.ConflictTaken, HotkeyFixAction.ChangeHotkey, Win32ErrorCode: 1409),
                new(HotkeyAction.ToggleLock, HotkeyDefaults.ToggleLock, "Ctrl+Alt+L", HotkeyRegistrationStatus.Registered, HotkeyFixAction.None),
                new(HotkeyAction.CycleMode, HotkeyDefaults.CycleMode, "Ctrl+Alt+M", HotkeyRegistrationStatus.Registered, HotkeyFixAction.None),
                new(HotkeyAction.PauseResume, HotkeyDefaults.PauseResume, "Ctrl+Alt+P", HotkeyRegistrationStatus.Registered, HotkeyFixAction.None),
            ]);

        var multiConflict = new HotkeyRegistrationSnapshot(
            2,
            [
                new(HotkeyAction.ShowHideCaptions, HotkeyDefaults.ShowHideCaptions, "Ctrl+Alt+C", HotkeyRegistrationStatus.ConflictTaken, HotkeyFixAction.ChangeHotkey, Win32ErrorCode: 1409),
                new(HotkeyAction.ToggleLock, HotkeyDefaults.ToggleLock, "Ctrl+Alt+L", HotkeyRegistrationStatus.ConflictTaken, HotkeyFixAction.ChangeHotkey, Win32ErrorCode: 1409),
                new(HotkeyAction.CycleMode, HotkeyDefaults.CycleMode, "Ctrl+Alt+M", HotkeyRegistrationStatus.Registered, HotkeyFixAction.None),
                new(HotkeyAction.PauseResume, HotkeyDefaults.PauseResume, "Ctrl+Alt+P", HotkeyRegistrationStatus.Registered, HotkeyFixAction.None),
            ]);

        foreach (string culture in new[] { "vi", "en" })
        {
            localizer.SetCulture(culture);
            string expectedRemote = localizer["Tray", "Tooltip_RemoteIndicator"];

            foreach (AppStatus status in Enum.GetValues<AppStatus>())
            {
                var state = new AppState(1, status, null, null, null, CaptionMode.Dual, true, true);
                StateText text = StateCopy.Render(state, localizer);

                foreach (HotkeyRegistrationSnapshot hotkeys in new[] { HotkeyRegistrationSnapshot.Empty, singleConflict, multiConflict })
                {
                    foreach (bool remote in new[] { false, true })
                    {
                        string tooltip = TrayTooltipFormatter.Format(text, hotkeys, remote, localizer);
                        Assert.False(string.IsNullOrWhiteSpace(tooltip));
                        Assert.True(
                            tooltip.Length <= TrayTooltipFormatter.MaxTooltipLength,
                            $"Tooltip exceeded {TrayTooltipFormatter.MaxTooltipLength} chars ({tooltip.Length}): '{tooltip}'");

                        if (remote)
                        {
                            // Remote indicator (AC11) must never be truncated away.
                            Assert.Contains(expectedRemote, tooltip, StringComparison.Ordinal);
                        }
                    }
                }
            }
        }
    }

    [Fact]
    public void Tooltip_truncation_never_splits_utf16_surrogate_pairs_and_passes_fixed_seed_fuzz()
    {
        var localizer = new Localizer();
        localizer.SetCulture("en");

        // Place a CJK Extension B supplementary character (surrogate pair) right across the 127-char truncation edge.
        // Prefix "SubFloat — " is 11 chars; 11 + 114 = 125, so char 125 is high surrogate and char 126 is low surrogate.
        string boundaryStatus = new string('a', 114) + "\U00020000" + "tail";
        string truncated = TrayTooltipFormatter.Format(
            new StateText(boundaryStatus, null, null, null, null, null, null, null),
            HotkeyRegistrationSnapshot.Empty,
            remoteEndpointActive: false,
            localizer);

        Assert.InRange(truncated.Length, 1, TrayTooltipFormatter.MaxTooltipLength);
        AssertNoUnpairedSurrogates(truncated);

        // Fixed-seed fuzz across both cultures (P04).
        var rng = new Random(33);
        HotkeyRegistrationStatus[] statuses = Enum.GetValues<HotkeyRegistrationStatus>();
        foreach (string culture in new[] { "vi", "en" })
        {
            localizer.SetCulture(culture);
            string indicator = localizer["Tray", "Tooltip_RemoteIndicator"];
            for (int i = 0; i < 500; i++)
            {
                string status = new string('x', rng.Next(0, 260));
                var entries = new HotkeyRegistrationEntry[4];
                for (int a = 0; a < 4; a++)
                {
                    HotkeyRegistrationStatus st = statuses[rng.Next(statuses.Length)];
                    entries[a] = new HotkeyRegistrationEntry(
                        (HotkeyAction)a,
                        HotkeyGesture.Empty,
                        new string('K', rng.Next(0, 60)),
                        st,
                        st is HotkeyRegistrationStatus.Registered or HotkeyRegistrationStatus.Unbound ? HotkeyFixAction.None : HotkeyFixAction.ChangeHotkey,
                        ConflictingAction: st == HotkeyRegistrationStatus.ConflictDuplicate ? (HotkeyAction)((a + 1) % 4) : null);
                }

                var hk = new HotkeyRegistrationSnapshot(1, [.. entries]);
                var stateText = new StateText(status, null, null, null, null, null, null, null);

                string remoteTip = TrayTooltipFormatter.Format(stateText, hk, remoteEndpointActive: true, localizer);
                Assert.InRange(remoteTip.Length, 1, TrayTooltipFormatter.MaxTooltipLength);
                Assert.EndsWith(indicator, remoteTip, StringComparison.Ordinal);
                AssertNoUnpairedSurrogates(remoteTip);

                string localTip = TrayTooltipFormatter.Format(stateText, hk, remoteEndpointActive: false, localizer);
                Assert.InRange(localTip.Length, 1, TrayTooltipFormatter.MaxTooltipLength);
                Assert.DoesNotContain(indicator, localTip, StringComparison.Ordinal);
                AssertNoUnpairedSurrogates(localTip);
            }
        }
    }

    private static void AssertNoUnpairedSurrogates(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]))
            {
                Assert.True(i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]), $"Unpaired high surrogate at index {i}.");
                i++;
            }
            else
            {
                Assert.False(char.IsLowSurrogate(value[i]), $"Unpaired low surrogate at index {i}.");
            }
        }
    }
}
