using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace SubFloat.Core.Hotkeys;

/// <summary>Associates a <see cref="HotkeyAction"/> with its configured <see cref="HotkeyGesture"/> (or <see cref="HotkeyGesture.Empty"/> if unbound).</summary>
public readonly record struct HotkeyBinding(HotkeyAction Action, HotkeyGesture Gesture);

/// <summary>
/// Reports two or more actions bound to the same non-empty <see cref="HotkeyGesture"/>.
/// Note: <see cref="ImmutableArray{T}"/> uses reference equality for its underlying array, so default record equality
/// compares <see cref="Actions"/> by backing-array identity rather than element-wise sequence equality.
/// </summary>
public readonly record struct HotkeyDuplicate(HotkeyGesture Gesture, ImmutableArray<HotkeyAction> Actions);

/// <summary>Default global hotkey set defined by SPEC §4.8.</summary>
public static class HotkeyDefaults
{
    public static HotkeyGesture ShowHideCaptions { get; } = new(HotkeyModifiers.Control | HotkeyModifiers.Alt, HotkeyKey.C);

    public static HotkeyGesture ToggleLock { get; } = new(HotkeyModifiers.Control | HotkeyModifiers.Alt, HotkeyKey.L);

    public static HotkeyGesture CycleMode { get; } = new(HotkeyModifiers.Control | HotkeyModifiers.Alt, HotkeyKey.M);

    public static HotkeyGesture PauseResume { get; } = new(HotkeyModifiers.Control | HotkeyModifiers.Alt, HotkeyKey.P);

    public static ImmutableArray<HotkeyBinding> All { get; } =
    [
        new(HotkeyAction.ShowHideCaptions, ShowHideCaptions),
        new(HotkeyAction.ToggleLock, ToggleLock),
        new(HotkeyAction.CycleMode, CycleMode),
        new(HotkeyAction.PauseResume, PauseResume),
    ];

    public static HotkeyGesture GetDefault(HotkeyAction action) => action switch
    {
        HotkeyAction.ShowHideCaptions => ShowHideCaptions,
        HotkeyAction.ToggleLock => ToggleLock,
        HotkeyAction.CycleMode => CycleMode,
        HotkeyAction.PauseResume => PauseResume,
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, "Undefined hotkey action."),
    };
}

/// <summary>Duplicate-gesture detection across a set of <see cref="HotkeyBinding"/> entries.</summary>
public static class HotkeyBindings
{
    /// <summary>
    /// Returns <see langword="true"/> if two or more entries share the same non-empty <see cref="HotkeyGesture"/>.
    /// Unbound (<see cref="HotkeyGesture.IsEmpty"/>) entries are ignored. Zero heap allocations.
    /// </summary>
    public static bool HasDuplicates(ReadOnlySpan<HotkeyBinding> bindings)
    {
        for (int i = 0; i < bindings.Length; i++)
        {
            HotkeyGesture candidate = bindings[i].Gesture;
            if (candidate.IsEmpty)
            {
                continue;
            }

            for (int j = i + 1; j < bindings.Length; j++)
            {
                if (bindings[j].Gesture == candidate)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Finds all duplicate non-empty gestures in <paramref name="bindings"/>, preserving first-seen gesture and action order.
    /// Unbound (<see cref="HotkeyGesture.IsEmpty"/>) entries are ignored.
    /// </summary>
    public static ImmutableArray<HotkeyDuplicate> FindDuplicates(ReadOnlySpan<HotkeyBinding> bindings)
    {
        if (!HasDuplicates(bindings))
        {
            return [];
        }

        var duplicates = ImmutableArray.CreateBuilder<HotkeyDuplicate>();
        for (int i = 0; i < bindings.Length; i++)
        {
            HotkeyGesture candidate = bindings[i].Gesture;
            if (candidate.IsEmpty || AlreadySeen(bindings, i, candidate))
            {
                continue;
            }

            int matchCount = 1;
            for (int j = i + 1; j < bindings.Length; j++)
            {
                if (bindings[j].Gesture == candidate)
                {
                    matchCount++;
                }
            }

            if (matchCount < 2)
            {
                continue;
            }

            var actions = ImmutableArray.CreateBuilder<HotkeyAction>(matchCount);
            actions.Add(bindings[i].Action);
            for (int j = i + 1; j < bindings.Length; j++)
            {
                if (bindings[j].Gesture == candidate)
                {
                    actions.Add(bindings[j].Action);
                }
            }

            duplicates.Add(new HotkeyDuplicate(candidate, actions.MoveToImmutable()));
        }

        return duplicates.ToImmutable();
    }

    /// <summary>
    /// Finds all duplicate non-empty gestures in <paramref name="bindings"/>, preserving first-seen gesture and action order.
    /// </summary>
    public static ImmutableArray<HotkeyDuplicate> FindDuplicates(IEnumerable<HotkeyBinding> bindings)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        if (bindings is HotkeyBinding[] array)
        {
            return FindDuplicates(array.AsSpan());
        }

        if (bindings is ImmutableArray<HotkeyBinding> immutable)
        {
            return FindDuplicates(immutable.AsSpan());
        }

        List<HotkeyBinding> list = [.. bindings];
        return FindDuplicates(CollectionsMarshal.AsSpan(list));
    }

    private static bool AlreadySeen(ReadOnlySpan<HotkeyBinding> bindings, int limitExclusive, HotkeyGesture candidate)
    {
        for (int k = 0; k < limitExclusive; k++)
        {
            if (bindings[k].Gesture == candidate)
            {
                return true;
            }
        }

        return false;
    }
}
