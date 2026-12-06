using System.Collections.Immutable;
using SubFloat.Core.Hotkeys;
using SubFloat.Core.Localization;

namespace SubFloat.App.Features.Hotkeys;

/// <summary>Live registration status for one <see cref="HotkeyAction"/>.</summary>
public enum HotkeyRegistrationStatus
{
    /// <summary>No shortcut configured for this action.</summary>
    Unbound,

    /// <summary>Actively registered with Windows.</summary>
    Registered,

    /// <summary>Another application already registered this combination (<c>ERROR_HOTKEY_ALREADY_REGISTERED</c>).</summary>
    ConflictTaken,

    /// <summary>Another SubFloat action is already configured with the same combination.</summary>
    ConflictDuplicate,

    /// <summary>The configured string could not be parsed or is an OS-reserved combination.</summary>
    InvalidGesture,

    /// <summary>Windows rejected registration with another error code.</summary>
    RegistrationFailed,
}

/// <summary>Primary fix for a hotkey registration conflict (SPEC §5.3).</summary>
public enum HotkeyFixAction
{
    None,
    ChangeHotkey,
}

/// <summary>
/// Registration result for a single <see cref="HotkeyAction"/>.
/// When <see cref="IGlobalHotkeyService.Rebind"/> fails (taken, duplicate, invalid, or backend error),
/// <see cref="RestoredGesture"/> holds the previous working binding that was kept active in the OS.
/// </summary>
public sealed record HotkeyRegistrationEntry(
    HotkeyAction Action,
    HotkeyGesture Gesture,
    string RawGesture,
    HotkeyRegistrationStatus Status,
    HotkeyFixAction Fix,
    HotkeyAction? ConflictingAction = null,
    HotkeyParseError ParseError = HotkeyParseError.None,
    int Win32ErrorCode = 0,
    HotkeyGesture? RestoredGesture = null)
{
    /// <summary>True when this action currently has an active OS hotkey registration (either requested or restored).</summary>
    public bool IsRegistered => Status == HotkeyRegistrationStatus.Registered || RestoredGesture is { IsEmpty: false };

    public bool HasConflict => Status is HotkeyRegistrationStatus.ConflictTaken
        or HotkeyRegistrationStatus.ConflictDuplicate
        or HotkeyRegistrationStatus.InvalidGesture
        or HotkeyRegistrationStatus.RegistrationFailed;

    /// <summary>Canonical formatted gesture, or the trimmed raw text when parsing failed.</summary>
    public string DisplayGesture => !Gesture.IsEmpty ? Gesture.ToString() : RawGesture;
}

/// <summary>Immutable snapshot of all global hotkey registrations with monotonic <see cref="Version"/>.</summary>
public sealed record HotkeyRegistrationSnapshot(
    long Version,
    ImmutableArray<HotkeyRegistrationEntry> Entries)
{
    public static HotkeyRegistrationSnapshot Empty { get; } = new(
        0,
        [
            new(HotkeyAction.ShowHideCaptions, HotkeyGesture.Empty, string.Empty, HotkeyRegistrationStatus.Unbound, HotkeyFixAction.None),
            new(HotkeyAction.ToggleLock, HotkeyGesture.Empty, string.Empty, HotkeyRegistrationStatus.Unbound, HotkeyFixAction.None),
            new(HotkeyAction.CycleMode, HotkeyGesture.Empty, string.Empty, HotkeyRegistrationStatus.Unbound, HotkeyFixAction.None),
            new(HotkeyAction.PauseResume, HotkeyGesture.Empty, string.Empty, HotkeyRegistrationStatus.Unbound, HotkeyFixAction.None),
        ]);

    public bool HasConflicts
    {
        get
        {
            for (int i = 0; i < Entries.Length; i++)
            {
                if (Entries[i].HasConflict)
                {
                    return true;
                }
            }

            return false;
        }
    }

    public ImmutableArray<HotkeyRegistrationEntry> Conflicts
    {
        get
        {
            var builder = ImmutableArray.CreateBuilder<HotkeyRegistrationEntry>();
            for (int i = 0; i < Entries.Length; i++)
            {
                if (Entries[i].HasConflict)
                {
                    builder.Add(Entries[i]);
                }
            }

            return builder.ToImmutable();
        }
    }

    public HotkeyRegistrationEntry GetEntry(HotkeyAction action)
    {
        for (int i = 0; i < Entries.Length; i++)
        {
            if (Entries[i].Action == action)
            {
                return Entries[i];
            }
        }

        throw new ArgumentOutOfRangeException(nameof(action), action, "Unknown hotkey action.");
    }
}

/// <summary>Localized conflict, action and fix copy from the <c>Tray</c> resource area.</summary>
public static class HotkeyCopy
{
    public const string Area = "Tray";

    public static string FormatActionName(HotkeyAction action, Localizer localizer)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        return localizer[Area, "Hotkey_Action_" + action];
    }

    public static string FormatConflict(HotkeyRegistrationEntry entry, Localizer localizer)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(localizer);

        string gestureText = entry.DisplayGesture;
        return entry.Status switch
        {
            HotkeyRegistrationStatus.ConflictTaken => localizer.Format(Area, "Hotkey_Conflict_Taken", gestureText),
            HotkeyRegistrationStatus.ConflictDuplicate => localizer.Format(
                Area,
                "Hotkey_Conflict_Duplicate",
                gestureText,
                entry.ConflictingAction is { } other ? FormatActionName(other, localizer) : string.Empty),
            HotkeyRegistrationStatus.InvalidGesture => localizer.Format(Area, "Hotkey_Conflict_Invalid", gestureText),
            HotkeyRegistrationStatus.RegistrationFailed => localizer.Format(Area, "Hotkey_Conflict_Failed", gestureText),
            _ => string.Empty,
        };
    }

    public static string FormatFix(HotkeyFixAction fix, Localizer localizer)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        return fix == HotkeyFixAction.ChangeHotkey
            ? localizer[Area, "Hotkey_Fix_Change"]
            : string.Empty;
    }
}
