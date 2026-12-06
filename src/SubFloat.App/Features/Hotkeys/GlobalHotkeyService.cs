using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SubFloat.Core.Hotkeys;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.Hotkeys;

/// <summary>Manages global Windows hotkeys, conflict reporting, rebinding, and clean release on exit.</summary>
public interface IGlobalHotkeyService : IDisposable
{
    /// <summary>Raised outside internal locks when a registered hotkey is pressed.</summary>
    event Action<HotkeyAction>? ActionTriggered;

    /// <summary>Raised outside internal locks whenever registration status changes.</summary>
    event Action<HotkeyRegistrationSnapshot>? SnapshotChanged;

    HotkeyRegistrationSnapshot Snapshot { get; }

    /// <summary>Applies all bindings from <paramref name="settings"/>, unregistering removed/changed bindings first.</summary>
    HotkeyRegistrationSnapshot ApplySettings(HotkeySettings settings);

    /// <summary>Rebinds one <paramref name="action"/> to <paramref name="gesture"/> (or unbinds when empty).</summary>
    HotkeyRegistrationSnapshot Rebind(HotkeyAction action, HotkeyGesture gesture);

    /// <summary>Releases every currently registered hotkey.</summary>
    void UnregisterAll();
}

/// <summary>
/// Registers SubFloat's four global hotkeys (SPEC §4.8) through <see cref="IHotkeyBackend"/> with
/// <see cref="HotkeyWin32Constants.ModNoRepeat"/>, tracks conflicts with an actionable fix, and releases every hotkey
/// on <see cref="UnregisterAll"/> or <see cref="Dispose"/>. Zero polling timers; fixed 4-slot state.
/// </summary>
public sealed class GlobalHotkeyService : IGlobalHotkeyService
{
    // Win32 RegisterHotKey application id range is 0x0000..0xBFFF.
    private const int BaseHotkeyId = 0x1000;

    private static readonly HotkeyAction[] CanonicalActions =
    [
        HotkeyAction.ShowHideCaptions,
        HotkeyAction.ToggleLock,
        HotkeyAction.CycleMode,
        HotkeyAction.PauseResume,
    ];

    private readonly IHotkeyBackend backend;
    private readonly bool ownsBackend;
    private readonly ILogger logger;
    private readonly Lock gate = new();

    private readonly HotkeyRegistrationEntry[] entries = new HotkeyRegistrationEntry[CanonicalActions.Length];
    private readonly bool[] registeredIds = new bool[CanonicalActions.Length];
    private HotkeyRegistrationSnapshot snapshot = HotkeyRegistrationSnapshot.Empty;
    private long version;
    private bool disposed;

    public GlobalHotkeyService(
        IHotkeyBackend backend,
        bool ownsBackend = false,
        ILogger<GlobalHotkeyService>? logger = null)
    {
        this.backend = backend ?? throw new ArgumentNullException(nameof(backend));
        this.ownsBackend = ownsBackend;
        this.logger = logger ?? NullLogger<GlobalHotkeyService>.Instance;

        for (int i = 0; i < CanonicalActions.Length; i++)
        {
            entries[i] = new HotkeyRegistrationEntry(
                CanonicalActions[i],
                HotkeyGesture.Empty,
                string.Empty,
                HotkeyRegistrationStatus.Unbound,
                HotkeyFixAction.None);
        }

        this.backend.HotkeyPressed += OnBackendHotkeyPressed;
    }

    public event Action<HotkeyAction>? ActionTriggered;

    public event Action<HotkeyRegistrationSnapshot>? SnapshotChanged;

    public HotkeyRegistrationSnapshot Snapshot
    {
        get
        {
            lock (gate)
            {
                return snapshot;
            }
        }
    }

    public static int GetHotkeyId(HotkeyAction action) => BaseHotkeyId + (int)action;

    public static bool TryGetAction(int hotkeyId, out HotkeyAction action)
    {
        int offset = hotkeyId - BaseHotkeyId;
        if (offset >= 0 && offset < CanonicalActions.Length)
        {
            action = CanonicalActions[offset];
            return true;
        }

        action = default;
        return false;
    }

    public HotkeyRegistrationSnapshot ApplySettings(HotkeySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        HotkeyRegistrationSnapshot? published;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);

            string[] rawInputs =
            [
                (settings.ShowHideCaptions ?? string.Empty).Trim(),
                (settings.ToggleLock ?? string.Empty).Trim(),
                (settings.CycleMode ?? string.Empty).Trim(),
                (settings.PauseResume ?? string.Empty).Trim(),
            ];

            HotkeyGesture[] parsedGestures = new HotkeyGesture[CanonicalActions.Length];
            HotkeyParseError[] parseErrors = new HotkeyParseError[CanonicalActions.Length];
            bool[] isDuplicate = new bool[CanonicalActions.Length];
            HotkeyAction?[] duplicateOwner = new HotkeyAction?[CanonicalActions.Length];

            // Parse all 4 configured strings and identify duplicates (first canonical action wins).
            for (int i = 0; i < CanonicalActions.Length; i++)
            {
                if (rawInputs[i].Length == 0)
                {
                    parsedGestures[i] = HotkeyGesture.Empty;
                    parseErrors[i] = HotkeyParseError.None;
                    continue;
                }

                if (HotkeyGesture.TryParse(rawInputs[i], out HotkeyGesture gesture, out HotkeyParseError parseError))
                {
                    parsedGestures[i] = gesture;
                    parseErrors[i] = HotkeyParseError.None;

                    for (int prev = 0; prev < i; prev++)
                    {
                        if (!isDuplicate[prev] && !parsedGestures[prev].IsEmpty && parsedGestures[prev] == gesture)
                        {
                            isDuplicate[i] = true;
                            duplicateOwner[i] = CanonicalActions[prev];
                            break;
                        }
                    }
                }
                else
                {
                    parsedGestures[i] = HotkeyGesture.Empty;
                    parseErrors[i] = parseError;
                }
            }

            // Pass 1: unregister any currently active slot whose target gesture changed, became empty/invalid/duplicate.
            for (int i = 0; i < CanonicalActions.Length; i++)
            {
                bool keepExisting = registeredIds[i]
                    && !isDuplicate[i]
                    && parseErrors[i] == HotkeyParseError.None
                    && !parsedGestures[i].IsEmpty
                    && entries[i].Status == HotkeyRegistrationStatus.Registered
                    && entries[i].Gesture == parsedGestures[i];

                if (registeredIds[i] && !keepExisting)
                {
                    UnregisterSlotLocked(i);
                }
            }

            // Pass 2: register or record status for every slot.
            for (int i = 0; i < CanonicalActions.Length; i++)
            {
                HotkeyAction action = CanonicalActions[i];
                string raw = rawInputs[i];

                if (raw.Length == 0)
                {
                    entries[i] = new HotkeyRegistrationEntry(action, HotkeyGesture.Empty, string.Empty, HotkeyRegistrationStatus.Unbound, HotkeyFixAction.None);
                    continue;
                }

                if (parseErrors[i] != HotkeyParseError.None)
                {
                    entries[i] = new HotkeyRegistrationEntry(
                        action,
                        HotkeyGesture.Empty,
                        raw,
                        HotkeyRegistrationStatus.InvalidGesture,
                        HotkeyFixAction.ChangeHotkey,
                        ParseError: parseErrors[i]);
                    continue;
                }

                if (isDuplicate[i])
                {
                    entries[i] = new HotkeyRegistrationEntry(
                        action,
                        parsedGestures[i],
                        parsedGestures[i].ToString(),
                        HotkeyRegistrationStatus.ConflictDuplicate,
                        HotkeyFixAction.ChangeHotkey,
                        ConflictingAction: duplicateOwner[i]);
                    continue;
                }

                if (registeredIds[i] && entries[i].Status == HotkeyRegistrationStatus.Registered && entries[i].Gesture == parsedGestures[i])
                {
                    continue;
                }

                entries[i] = RegisterSlotLocked(i, action, parsedGestures[i]);
            }

            published = PublishLocked();
        }

        NotifySnapshot(published);
        return published;
    }

    public HotkeyRegistrationSnapshot Rebind(HotkeyAction action, HotkeyGesture gesture)
    {
        int slot = SlotIndex(action);
        HotkeyRegistrationSnapshot? published;

        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);

            if (!gesture.IsEmpty
                && registeredIds[slot]
                && entries[slot].Status == HotkeyRegistrationStatus.Registered
                && entries[slot].Gesture == gesture)
            {
                return snapshot;
            }

            if (gesture.IsEmpty && !registeredIds[slot] && entries[slot].Status == HotkeyRegistrationStatus.Unbound)
            {
                return snapshot;
            }

            // Unregister previous binding for this action before trying the new gesture.
            if (registeredIds[slot])
            {
                UnregisterSlotLocked(slot);
            }

            if (gesture.IsEmpty)
            {
                entries[slot] = new HotkeyRegistrationEntry(
                    action,
                    HotkeyGesture.Empty,
                    string.Empty,
                    HotkeyRegistrationStatus.Unbound,
                    HotkeyFixAction.None);
            }
            else if (TryFindOtherActionWithGestureLocked(slot, gesture, out HotkeyAction owner))
            {
                entries[slot] = new HotkeyRegistrationEntry(
                    action,
                    gesture,
                    gesture.ToString(),
                    HotkeyRegistrationStatus.ConflictDuplicate,
                    HotkeyFixAction.ChangeHotkey,
                    ConflictingAction: owner);
            }
            else
            {
                entries[slot] = RegisterSlotLocked(slot, action, gesture);
            }

            published = PublishLocked();
        }

        NotifySnapshot(published);
        return published;
    }

    public void UnregisterAll()
    {
        HotkeyRegistrationSnapshot? published = null;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            bool changed = false;
            for (int i = 0; i < CanonicalActions.Length; i++)
            {
                if (registeredIds[i])
                {
                    UnregisterSlotLocked(i);
                    changed = true;
                }

                if (entries[i].Status != HotkeyRegistrationStatus.Unbound || !entries[i].Gesture.IsEmpty)
                {
                    entries[i] = new HotkeyRegistrationEntry(
                        CanonicalActions[i],
                        HotkeyGesture.Empty,
                        string.Empty,
                        HotkeyRegistrationStatus.Unbound,
                        HotkeyFixAction.None);
                    changed = true;
                }
            }

            if (changed)
            {
                published = PublishLocked();
            }
        }

        if (published is not null)
        {
            NotifySnapshot(published);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            backend.HotkeyPressed -= OnBackendHotkeyPressed;

            for (int i = 0; i < CanonicalActions.Length; i++)
            {
                if (registeredIds[i])
                {
                    UnregisterSlotLocked(i);
                }
            }
        }

        if (ownsBackend)
        {
            try
            {
                backend.Dispose();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Hotkey backend disposal failed.");
            }
        }
    }

    private void OnBackendHotkeyPressed(int hotkeyId)
    {
        HotkeyAction action;
        lock (gate)
        {
            if (disposed || !TryGetAction(hotkeyId, out action))
            {
                return;
            }

            int slot = SlotIndex(action);
            if (!registeredIds[slot])
            {
                return;
            }
        }

        try
        {
            ActionTriggered?.Invoke(action);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Hotkey handler failed for {Action}.", action);
        }
    }

    private HotkeyRegistrationEntry RegisterSlotLocked(int slot, HotkeyAction action, HotkeyGesture gesture)
    {
        if (!VirtualKeyMapper.TryToVirtualKey(gesture.Key, out uint vk))
        {
            return new HotkeyRegistrationEntry(
                action,
                gesture,
                gesture.ToString(),
                HotkeyRegistrationStatus.InvalidGesture,
                HotkeyFixAction.ChangeHotkey,
                ParseError: HotkeyParseError.UnknownToken);
        }

        uint winModifiers = VirtualKeyMapper.ToWin32Modifiers(gesture.Modifiers);
        int id = GetHotkeyId(action);

        if (backend.TryRegister(id, winModifiers, vk, out int errorCode))
        {
            registeredIds[slot] = true;
            return new HotkeyRegistrationEntry(
                action,
                gesture,
                gesture.ToString(),
                HotkeyRegistrationStatus.Registered,
                HotkeyFixAction.None);
        }

        HotkeyRegistrationStatus status = errorCode == HotkeyWin32Constants.ErrorHotkeyAlreadyRegistered
            ? HotkeyRegistrationStatus.ConflictTaken
            : HotkeyRegistrationStatus.RegistrationFailed;

        logger.LogWarning(
            "Global hotkey registration failed for {Action} ({Gesture}): {Status} (Win32 {ErrorCode}).",
            action,
            gesture,
            status,
            errorCode);

        return new HotkeyRegistrationEntry(
            action,
            gesture,
            gesture.ToString(),
            status,
            HotkeyFixAction.ChangeHotkey,
            Win32ErrorCode: errorCode);
    }

    private void UnregisterSlotLocked(int slot)
    {
        int id = GetHotkeyId(CanonicalActions[slot]);
        registeredIds[slot] = false;
        try
        {
            backend.Unregister(id);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to unregister hotkey id {HotkeyId}.", id);
        }
    }

    private bool TryFindOtherActionWithGestureLocked(int excludeSlot, HotkeyGesture gesture, out HotkeyAction owner)
    {
        for (int i = 0; i < CanonicalActions.Length; i++)
        {
            if (i == excludeSlot)
            {
                continue;
            }

            if (entries[i].Status == HotkeyRegistrationStatus.Registered && entries[i].Gesture == gesture)
            {
                owner = CanonicalActions[i];
                return true;
            }
        }

        owner = default;
        return false;
    }

    private HotkeyRegistrationSnapshot PublishLocked()
    {
        version++;
        snapshot = new HotkeyRegistrationSnapshot(version, [.. entries]);
        return snapshot;
    }

    private void NotifySnapshot(HotkeyRegistrationSnapshot next)
    {
        try
        {
            SnapshotChanged?.Invoke(next);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Hotkey snapshot subscriber failed.");
        }
    }

    private static int SlotIndex(HotkeyAction action)
    {
        int index = (int)action;
        if (index < 0 || index >= CanonicalActions.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(action), action, "Undefined hotkey action.");
        }

        return index;
    }
}
