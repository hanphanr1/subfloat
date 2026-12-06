using SubFloat.App.Features.Overlay.Windowing;
using Xunit;

namespace SubFloat.App.Tests.Overlay.Windowing;

/// <summary>AC10 / SPEC §5.2: the overlay's extended window styles, as pure flag maths.</summary>
public sealed class OverlayExtendedStylesTests
{
    private const long Layered = 0x0008_0000;
    private const long ToolWindow = 0x0000_0080;
    private const long NoActivate = 0x0800_0000;
    private const long Transparent = 0x0000_0020;
    private const long AppWindow = 0x0004_0000;
    private const long Topmost = 0x0000_0008;

    [Fact]
    public void Win32_constants_match_the_platform_values()
    {
        Assert.Equal(Layered, OverlayExtendedStyles.Layered);
        Assert.Equal(ToolWindow, OverlayExtendedStyles.ToolWindow);
        Assert.Equal(NoActivate, OverlayExtendedStyles.NoActivate);
        Assert.Equal(Transparent, OverlayExtendedStyles.Transparent);
        Assert.Equal(AppWindow, OverlayExtendedStyles.AppWindow);
        Assert.Equal(Topmost, OverlayExtendedStyles.Topmost);
    }

    [Fact]
    public void Unlocked_is_exactly_layered_toolwindow_noactivate()
    {
        Assert.Equal(Layered | ToolWindow | NoActivate, OverlayExtendedStyles.Expected(locked: false));
    }

    [Fact]
    public void Locked_adds_transparent_and_nothing_else()
    {
        Assert.Equal(Layered | ToolWindow | NoActivate | Transparent, OverlayExtendedStyles.Expected(locked: true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Apply_sets_the_managed_bits_exactly_and_keeps_unrelated_bits(bool locked)
    {
        const long unrelated = Topmost | 0x0000_0100; // WS_EX_TOPMOST | WS_EX_WINDOWEDGE
        long current = unrelated | AppWindow | (locked ? 0 : Transparent);

        long applied = OverlayExtendedStyles.Apply(current, locked);

        Assert.Equal(unrelated | OverlayExtendedStyles.Expected(locked), applied);
        Assert.True(OverlayExtendedStyles.IsExact(applied, locked));
        Assert.Equal(0, applied & AppWindow);
    }

    [Fact]
    public void IsExact_rejects_a_missing_or_extra_managed_bit()
    {
        long locked = OverlayExtendedStyles.Expected(locked: true);
        long unlocked = OverlayExtendedStyles.Expected(locked: false);

        Assert.False(OverlayExtendedStyles.IsExact(unlocked, locked: true));
        Assert.False(OverlayExtendedStyles.IsExact(locked, locked: false));
        Assert.False(OverlayExtendedStyles.IsExact(unlocked & ~NoActivate, locked: false));
        Assert.False(OverlayExtendedStyles.IsExact(unlocked | AppWindow, locked: false));
        Assert.True(OverlayExtendedStyles.IsExact(unlocked | Topmost, locked: false));
    }

    [Fact]
    public void Lock_toggling_round_trips_to_identical_styles()
    {
        long start = OverlayExtendedStyles.Apply(Topmost, locked: true);

        long unlocked = OverlayExtendedStyles.Apply(start, locked: false);
        long relocked = OverlayExtendedStyles.Apply(unlocked, locked: true);

        Assert.Equal(start, relocked);
        Assert.Equal(start & ~Transparent, unlocked);
    }

    [Fact]
    public void Apply_works_on_the_high_bits_of_a_64_bit_style_value()
    {
        long current = unchecked((long)0xFFFF_FFFF_0000_0000);

        long applied = OverlayExtendedStyles.Apply(current, locked: false);

        Assert.Equal(current | OverlayExtendedStyles.Expected(locked: false), applied);
    }
}
