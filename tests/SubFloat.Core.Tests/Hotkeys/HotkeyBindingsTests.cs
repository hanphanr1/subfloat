using System.Collections.Immutable;
using SubFloat.Core.Hotkeys;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Hotkeys;

public sealed class HotkeyBindingsTests
{
    [Fact]
    public void Default_set_matches_spec_and_AppSettings_and_has_no_duplicates()
    {
        var settings = new HotkeySettings();

        Assert.Equal(settings.ShowHideCaptions, HotkeyDefaults.ShowHideCaptions.ToString());
        Assert.Equal(settings.ToggleLock, HotkeyDefaults.ToggleLock.ToString());
        Assert.Equal(settings.CycleMode, HotkeyDefaults.CycleMode.ToString());
        Assert.Equal(settings.PauseResume, HotkeyDefaults.PauseResume.ToString());

        Assert.Equal("Ctrl+Alt+C", HotkeyDefaults.GetDefault(HotkeyAction.ShowHideCaptions).ToString());
        Assert.Equal("Ctrl+Alt+L", HotkeyDefaults.GetDefault(HotkeyAction.ToggleLock).ToString());
        Assert.Equal("Ctrl+Alt+M", HotkeyDefaults.GetDefault(HotkeyAction.CycleMode).ToString());
        Assert.Equal("Ctrl+Alt+P", HotkeyDefaults.GetDefault(HotkeyAction.PauseResume).ToString());

        Assert.Equal(4, HotkeyDefaults.All.Length);
        Assert.False(HotkeyBindings.HasDuplicates(HotkeyDefaults.All.AsSpan()));
        Assert.Empty(HotkeyBindings.FindDuplicates(HotkeyDefaults.All.AsSpan()));
    }

    [Fact]
    public void GetDefault_rejects_undefined_action()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => HotkeyDefaults.GetDefault((HotkeyAction)999));
    }

    [Fact]
    public void FindDuplicates_detects_shared_gestures_across_actions()
    {
        HotkeyGesture shared = HotkeyGesture.Parse("Ctrl+Alt+C");
        HotkeyGesture other = HotkeyGesture.Parse("Ctrl+Alt+P");

        HotkeyBinding[] bindings =
        [
            new(HotkeyAction.ShowHideCaptions, shared),
            new(HotkeyAction.ToggleLock, shared),
            new(HotkeyAction.CycleMode, HotkeyGesture.Parse("Alt+Ctrl+c")),
            new(HotkeyAction.PauseResume, other),
        ];

        Assert.True(HotkeyBindings.HasDuplicates(bindings));
        ImmutableArray<HotkeyDuplicate> duplicates = HotkeyBindings.FindDuplicates(bindings);

        HotkeyDuplicate duplicate = Assert.Single(duplicates);
        Assert.Equal(shared, duplicate.Gesture);
        Assert.Equal(
            [HotkeyAction.ShowHideCaptions, HotkeyAction.ToggleLock, HotkeyAction.CycleMode],
            duplicate.Actions);
    }

    [Fact]
    public void FindDuplicates_reports_multiple_distinct_duplicate_groups_in_order()
    {
        HotkeyGesture first = HotkeyGesture.Parse("Ctrl+Alt+C");
        HotkeyGesture second = HotkeyGesture.Parse("Ctrl+Alt+P");

        HotkeyBinding[] bindings =
        [
            new(HotkeyAction.ShowHideCaptions, first),
            new(HotkeyAction.ToggleLock, second),
            new(HotkeyAction.CycleMode, first),
            new(HotkeyAction.PauseResume, second),
        ];

        ImmutableArray<HotkeyDuplicate> duplicates = HotkeyBindings.FindDuplicates((IEnumerable<HotkeyBinding>)bindings);
        Assert.Equal(2, duplicates.Length);
        Assert.Equal(first, duplicates[0].Gesture);
        Assert.Equal([HotkeyAction.ShowHideCaptions, HotkeyAction.CycleMode], duplicates[0].Actions);
        Assert.Equal(second, duplicates[1].Gesture);
        Assert.Equal([HotkeyAction.ToggleLock, HotkeyAction.PauseResume], duplicates[1].Actions);
    }

    [Fact]
    public void Unbound_empty_gestures_are_not_reported_as_duplicates()
    {
        HotkeyBinding[] bindings =
        [
            new(HotkeyAction.ShowHideCaptions, HotkeyGesture.Empty),
            new(HotkeyAction.ToggleLock, HotkeyGesture.Empty),
            new(HotkeyAction.CycleMode, HotkeyGesture.Empty),
            new(HotkeyAction.PauseResume, HotkeyDefaults.PauseResume),
        ];

        Assert.False(HotkeyBindings.HasDuplicates(bindings));
        Assert.Empty(HotkeyBindings.FindDuplicates(bindings));
    }

    [Fact]
    public void HasDuplicates_allocates_zero_bytes_after_warmup()
    {
        ReadOnlySpan<HotkeyBinding> bindings = HotkeyDefaults.All.AsSpan();
        bool any = false;

        // Warm up well past tiered JIT promotion before measuring.
        for (int i = 0; i < 1_000; i++)
        {
            any |= HotkeyBindings.HasDuplicates(bindings);
        }

        const int rounds = 5;
        long minAllocated = long.MaxValue;
        for (int round = 0; round < rounds; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 2_000; i++)
            {
                any |= HotkeyBindings.HasDuplicates(bindings);
            }

            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (allocated < minAllocated)
            {
                minAllocated = allocated;
            }
        }

        Assert.False(any);
        Assert.Equal(0, minAllocated);
    }
}
