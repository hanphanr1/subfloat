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

    /// <summary>
    /// Rebinds one <paramref name="action"/> to <paramref name="gesture"/> (or unbinds when empty).
    /// If OS registration fails because <paramref name="gesture"/> is already taken, the previously working binding
    /// for <paramref name="action"/> is restored so the user does not lose their existing shortcut while the conflict
    /// is reported (see <see cref="HotkeyRegistrationEntry.RestoredGesture"/>).
    /// </summary>
    HotkeyRegistrationSnapshot Rebind(HotkeyAction action, HotkeyGesture gesture);

    /// <summary>Releases every currently registered hotkey.</summary>
    void UnregisterAll();
}

/// <summary>
/// Registers SubFloat's four global hotkeys (SPEC §4.8) through <see cref="IHotkeyBackend"/> with
/// <see cref="HotkeyWin32Constants.ModNoRepeat"/>, tracks conflicts with an actionable fix, and releases every hotkey
/// on <see cref="UnregisterAll"/> or <see cref="Dispose"/>. Zero polling timers; fixed 4-slot state.
/// </summary>
/// <remarks>
/// Threading &amp; deadlock prevention: mutations (<see cref="ApplySettings"/>, <see cref="Rebind"/>,
/// <see cref="UnregisterAll"/>, <see cref="Dispose"/>) serialize on <c>operationGate</c>, while <c>stateGate</c>
/// protects only fast in-memory reads/writes (<c>snapshot</c>, <c>registeredMask</c>, <c>disposed</c>) and is NEVER
/// held across any <see cref="IHotkeyBackend"/> call or event callback. <see cref="OnBackendHotkeyPressed"/> acquires
/// only <c>stateGate</c>, so a background mutation marshalling via <c>Dispatcher.Invoke</c> to the UI thread can
/// never deadlock with a concurrent <c>WM_HOTKEY</c> message on the UI thread.
/// </remarks>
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

    // Serializes backend mutations against each other. NEVER acquired by OnBackendHotkeyPressed or Snapshot.
    private readonly Lock operationGate = new();

    // Fast leaf lock protecting only snapshot, registeredMask, and disposed. NEVER held across backend calls.
    private readonly Lock stateGate = new();

    // Owned exclusively under operationGate.
    private readonly HotkeyRegistrationEntry[] entries = new HotkeyRegistrationEntry[CanonicalActions.Length];
    private readonly HotkeyGesture[] activeGestures = new HotkeyGesture[CanonicalActions.Length];
    private readonly bool[] registeredIds = new bool[CanonicalActions.Length];

    // Protected by stateGate.
    private HotkeyRegistrationSnapshot snapshot = HotkeyRegistrationSnapshot.Empty;
    private int registeredMask;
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
            lock (stateGate)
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

        HotkeyRegistrationSnapshot published;
        lock (operationGate)
        {
            ThrowIfDisposed();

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

            // Pass 1: unregister any currently active slot whose target gesture changed or became empty/invalid/duplicate.
            for (int i = 0; i < CanonicalActions.Length; i++)
            {
                bool keepExisting = registeredIds[i]
                    && !isDuplicate[i]
                    && parseErrors[i] == HotkeyParseError.None
                    && !parsedGestures[i].IsEmpty
                    && activeGestures[i] == parsedGestures[i];

                if (registeredIds[i] && !keepExisting)
                {
                    UnregisterSlotUnderOperationLock(i);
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

                if (registeredIds[i] && activeGestures[i] == parsedGestures[i])
                {
                    entries[i] = new HotkeyRegistrationEntry(
                        action,
                        parsedGestures[i],
                        parsedGestures[i].ToString(),
                        HotkeyRegistrationStatus.Registered,
                        HotkeyFixAction.None);
                    continue;
                }

                entries[i] = RegisterSlotUnderOperationLock(i, action, parsedGestures[i]);
            }

            published = PublishState();
        }

        NotifySnapshot(published);
        return published;
    }

    public HotkeyRegistrationSnapshot Rebind(HotkeyAction action, HotkeyGesture gesture)
    {
        int slot = SlotIndex(action);
        HotkeyRegistrationSnapshot published;

        lock (operationGate)
        {
            ThrowIfDisposed();

            if (!gesture.IsEmpty
                && registeredIds[slot]
                && entries[slot].Status == HotkeyRegistrationStatus.Registered
                && activeGestures[slot] == gesture)
            {
                return Snapshot;
            }

            if (gesture.IsEmpty && !registeredIds[slot] && entries[slot].Status == HotkeyRegistrationStatus.Unbound)
            {
                return Snapshot;
            }

            // If rebinding back to a previously restored working binding, promote directly without OS churn.
            if (!gesture.IsEmpty && registeredIds[slot] && activeGestures[slot] == gesture)
            {
                entries[slot] = new HotkeyRegistrationEntry(
                    action,
                    gesture,
                    gesture.ToString(),
                    HotkeyRegistrationStatus.Registered,
                    HotkeyFixAction.None);
                published = PublishState();
                goto Publish;
            }

            HotkeyGesture previousActive = registeredIds[slot] ? activeGestures[slot] : HotkeyGesture.Empty;

            if (registeredIds[slot])
            {
                UnregisterSlotUnderOperationLock(slot);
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
            else if (TryFindOtherActionWithGestureUnderOperationLock(slot, gesture, out HotkeyAction owner))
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
                HotkeyRegistrationEntry attempted = RegisterSlotUnderOperationLock(slot, action, gesture);
                if (attempted.Status is HotkeyRegistrationStatus.ConflictTaken or HotkeyRegistrationStatus.RegistrationFailed
                    && !previousActive.IsEmpty)
                {
                    // Roll back: restore the previous working binding in the OS so the user keeps a live hotkey
                    // while the conflict state for the requested gesture is surfaced with its fix action.
                    if (TryRegisterGestureUnderOperationLock(slot, previousActive, out _))
                    {
                        attempted = attempted with { RestoredGesture = previousActive };
                    }
                }

                entries[slot] = attempted;
            }

            published = PublishState();
        }

    Publish:
        NotifySnapshot(published);
        return published;
    }

    public void UnregisterAll()
    {
        HotkeyRegistrationSnapshot? published = null;
        lock (operationGate)
        {
            if (IsDisposed())
            {
                return;
            }

            bool changed = false;
            for (int i = 0; i < CanonicalActions.Length; i++)
            {
                if (registeredIds[i])
                {
                    UnregisterSlotUnderOperationLock(i);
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
                published = PublishState();
            }
        }

        if (published is not null)
        {
            NotifySnapshot(published);
        }
    }

    public void Dispose()
    {
        lock (operationGate)
        {
            lock (stateGate)
            {
                if (disposed)
                {
                    return;
                }

                disposed = true;
                registeredMask = 0;
            }

            backend.HotkeyPressed -= OnBackendHotkeyPressed;

            for (int i = 0; i < CanonicalActions.Length; i++)
            {
                if (registeredIds[i])
                {
                    UnregisterSlotUnderOperationLock(i);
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
        lock (stateGate)
        {
            if (disposed || !TryGetAction(hotkeyId, out action))
            {
                return;
            }

            int slot = SlotIndex(action);
            if ((registeredMask & (1 << slot)) == 0)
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

    private HotkeyRegistrationEntry RegisterSlotUnderOperationLock(int slot, HotkeyAction action, HotkeyGesture gesture)
    {
        if (!VirtualKeyMapper.TryToVirtualKey(gesture.Key, out _))
        {
            return new HotkeyRegistrationEntry(
                action,
                gesture,
                gesture.ToString(),
                HotkeyRegistrationStatus.InvalidGesture,
                HotkeyFixAction.ChangeHotkey,
                ParseError: HotkeyParseError.UnknownToken);
        }

        if (TryRegisterGestureUnderOperationLock(slot, gesture, out int errorCode))
        {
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

    private bool TryRegisterGestureUnderOperationLock(int slot, HotkeyGesture gesture, out int errorCode)
    {
        if (!VirtualKeyMapper.TryToVirtualKey(gesture.Key, out uint vk))
        {
            errorCode = 0;
            return false;
        }

        uint winModifiers = VirtualKeyMapper.ToWin32Modifiers(gesture.Modifiers);
        int id = GetHotkeyId(CanonicalActions[slot]);

        // Backend call runs strictly outside stateGate so UI-thread WM_HOTKEY presses can never deadlock.
        if (backend.TryRegister(id, winModifiers, vk, out errorCode))
        {
            registeredIds[slot] = true;
            activeGestures[slot] = gesture;
            lock (stateGate)
            {
                if (!disposed)
                {
                    registeredMask |= 1 << slot;
                }
            }

            return true;
        }

        return false;
    }

    private void UnregisterSlotUnderOperationLock(int slot)
    {
        int id = GetHotkeyId(CanonicalActions[slot]);
        registeredIds[slot] = false;
        activeGestures[slot] = HotkeyGesture.Empty;
        lock (stateGate)
        {
            registeredMask &= ~(1 << slot);
        }

        try
        {
            backend.Unregister(id);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to unregister hotkey id {HotkeyId}.", id);
        }
    }

    private bool TryFindOtherActionWithGestureUnderOperationLock(int excludeSlot, HotkeyGesture gesture, out HotkeyAction owner)
    {
        for (int i = 0; i < CanonicalActions.Length; i++)
        {
            if (i == excludeSlot)
            {
                continue;
            }

            if (registeredIds[i] && activeGestures[i] == gesture)
            {
                owner = CanonicalActions[i];
                return true;
            }
        }

        owner = default;
        return false;
    }

    private HotkeyRegistrationSnapshot PublishState()
    {
        lock (stateGate)
        {
            version++;
            snapshot = new HotkeyRegistrationSnapshot(version, [.. entries]);
            return snapshot;
        }
    }

    private bool IsDisposed()
    {
        lock (stateGate)
        {
            return disposed;
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(IsDisposed(), this);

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
