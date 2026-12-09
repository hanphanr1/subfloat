using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SubFloat.App.Features.Hotkeys;
using SubFloat.App.Features.Shell;
using SubFloat.Core.Hotkeys;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using HotkeySettingsModel = SubFloat.Core.Settings.HotkeySettings;

namespace SubFloat.App.Features.HotkeyPreferences;

/// <summary>Outcome of attempting to assign or clear a shortcut on the Hotkeys page.</summary>
public enum HotkeyAssignOutcome
{
    None = 0,
    Pending,
    Cancelled,
    Assigned,
    Cleared,
    RejectedDuplicate,
    RejectedInvalid,
    ConflictTaken,
    RegistrationFailed,
}

/// <summary>Represents one global hotkey action row with live registration status, capture state, and conflict recovery.</summary>
public sealed partial class HotkeyRowViewModel(HotkeyAction action, HotkeyGesture defaultGesture) : ObservableObject
{
    public HotkeyAction Action { get; } = action;

    public HotkeyGesture DefaultGesture { get; } = defaultGesture;

    public HotkeyGesture ConfiguredGesture { get; internal set; }

    public string ConfiguredRawGesture { get; internal set; } = string.Empty;

    public HotkeyRegistrationEntry? LastEntry { get; internal set; }

    internal InlineValidationError? InlineError { get; set; }

    [ObservableProperty]
    private string _actionName = string.Empty;

    [ObservableProperty]
    private string _actionDescription = string.Empty;

    [ObservableProperty]
    private string _gestureDisplay = string.Empty;

    [ObservableProperty]
    private bool _isRecording;

    [ObservableProperty]
    private HotkeyModifiers _heldModifiers;

    [ObservableProperty]
    private bool _canClear;

    [ObservableProperty]
    private bool _isRequestedActive;

    [ObservableProperty]
    private bool _isUnbound;

    [ObservableProperty]
    private bool _hasConflict;

    [ObservableProperty]
    private string _statusBadgeText = string.Empty;

    [ObservableProperty]
    private string _conflictMessage = string.Empty;

    [ObservableProperty]
    private bool _hasRestoredGesture;

    [ObservableProperty]
    private string _restoredGestureNotice = string.Empty;

    [ObservableProperty]
    private string _actionButtonLabel = string.Empty;

    [ObservableProperty]
    private string _clearButtonLabel = string.Empty;
}

internal enum InlineValidationKind
{
    Duplicate,
    RequiresModifier,
    Reserved,
    UnsupportedKey,
}

internal sealed record InlineValidationError(
    InlineValidationKind Kind,
    string AttemptedGesture,
    HotkeyAction? ConflictingAction = null);

/// <summary>
/// View model for the Hotkeys settings page (LC-35): displays all 4 global shortcuts (SPEC §4.8), suspends global OS
/// hotkeys while recording so in-use combos reach the capture field instead of firing actions, rejects duplicates
/// before modifying settings, binds via <see cref="IGlobalHotkeyService.Rebind"/> BEFORE persisting so OS-rejected
/// combos never overwrite a working shortcut, and restores global hotkeys on every exit path including
/// <see cref="Dispose"/>. Enforces monotonic version guards on <see cref="HotkeyRegistrationSnapshot.Version"/>,
/// <see cref="SettingsSnapshot.Version"/>, and <see cref="CultureChangedEventArgs.Version"/>.
/// </summary>
public sealed partial class HotkeySettingsViewModel : ObservableObject, IDisposable
{
    public const string ResourceArea = "Hotkeys";

    private static readonly HotkeyAction[] CanonicalActions =
    [
        HotkeyAction.ShowHideCaptions,
        HotkeyAction.ToggleLock,
        HotkeyAction.CycleMode,
        HotkeyAction.PauseResume,
    ];

    private readonly IShellController _controller;
    private readonly IGlobalHotkeyService _hotkeyService;
    private readonly Localizer _localizer;
    private readonly IUiDispatcher _dispatcher;
    private readonly Lock _syncGate = new();
    private readonly SemaphoreSlim _operationGate = new(1, 1);

    private long _appliedCultureVersion;
    private long _appliedSettingsVersion;
    private long _appliedHotkeyVersion;
    private int _inFlightWriteCount;
    private SettingsSnapshot? _deferredExternalSnapshot;
    private bool _hotkeysSuspended;
    private bool _disposed;

    public HotkeySettingsViewModel(
        IShellController controller,
        IGlobalHotkeyService hotkeyService,
        Localizer localizer,
        IUiDispatcher dispatcher)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _hotkeyService = hotkeyService ?? throw new ArgumentNullException(nameof(hotkeyService));
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

        Rows = [];
        for (int i = 0; i < CanonicalActions.Length; i++)
        {
            HotkeyAction action = CanonicalActions[i];
            Rows.Add(new HotkeyRowViewModel(action, HotkeyDefaults.GetDefault(action)));
        }

        ToggleCaptureCommand = new RelayCommand<HotkeyAction>(ToggleCapture);
        ClearHotkeyCommand = new AsyncRelayCommand<HotkeyAction>(ClearHotkeyAsync);
        RestoreDefaultsCommand = new AsyncRelayCommand(RestoreDefaultsAsync);
        RetryRegistrationCommand = new AsyncRelayCommand(RetryRegistrationAsync);

        _appliedSettingsVersion = _controller.SettingsVersion;
        HotkeyRegistrationSnapshot initialHotkeys = _hotkeyService.Snapshot;
        _appliedHotkeyVersion = initialHotkeys.Version;

        ApplySettingsToRows(_controller.CurrentSettings.Hotkeys);
        ApplySnapshotToRows(initialHotkeys);
        RefreshLocalizedText();

        _localizer.CultureChanged += OnLocalizerCultureChanged;
        _controller.SettingsChanged += OnControllerSettingsChanged;
        _hotkeyService.SnapshotChanged += OnHotkeySnapshotChanged;
    }

    public ObservableCollection<HotkeyRowViewModel> Rows { get; }

    public IRelayCommand<HotkeyAction> ToggleCaptureCommand { get; }

    public IAsyncRelayCommand<HotkeyAction> ClearHotkeyCommand { get; }

    public IAsyncRelayCommand RestoreDefaultsCommand { get; }

    public IAsyncRelayCommand RetryRegistrationCommand { get; }

    public long AppliedHotkeyVersion
    {
        get
        {
            lock (_syncGate)
            {
                return _appliedHotkeyVersion;
            }
        }
    }

    public HotkeyAction? RecordingAction
    {
        get
        {
            for (int i = 0; i < Rows.Count; i++)
            {
                if (Rows[i].IsRecording)
                {
                    return Rows[i].Action;
                }
            }

            return null;
        }
    }

    [ObservableProperty]
    private bool _hasAnyConflict;

    [ObservableProperty]
    private string _conflictSummaryText = string.Empty;

    [ObservableProperty]
    private string _conflictDetailText = string.Empty;

    [ObservableProperty]
    private bool _hasConflictDetail;

    [ObservableProperty]
    private string _retryRegistrationLabel = string.Empty;

    [ObservableProperty]
    private bool _canRestoreDefaults;

    [ObservableProperty]
    private string _pageHeading = string.Empty;

    [ObservableProperty]
    private string _pageSubtitle = string.Empty;

    [ObservableProperty]
    private string _shortcutsSectionHeading = string.Empty;

    [ObservableProperty]
    private string _captureHint = string.Empty;

    [ObservableProperty]
    private string _restoreDefaultsLabel = string.Empty;

    public HotkeyRowViewModel GetRow(HotkeyAction action)
    {
        int index = (int)action;
        if (index < 0 || index >= Rows.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(action), action, "Unknown hotkey action.");
        }

        return Rows[index];
    }

    public async Task LoadAsync()
    {
        if (_disposed)
        {
            return;
        }

        SettingsSnapshot snapshot;
        try
        {
            snapshot = await _controller.GetSettingsSnapshotAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            return;
        }

        HotkeyRegistrationSnapshot hotkeySnap = _hotkeyService.Snapshot;

        _dispatcher.InvokeAsync(() =>
        {
            lock (_syncGate)
            {
                if (_disposed)
                {
                    return;
                }

                if (snapshot.Version >= _appliedSettingsVersion && _inFlightWriteCount == 0)
                {
                    _appliedSettingsVersion = Math.Max(_appliedSettingsVersion, snapshot.Version);
                    ApplySettingsToRows(snapshot.Settings.Hotkeys);
                }

                if (!_hotkeysSuspended && hotkeySnap.Version >= _appliedHotkeyVersion)
                {
                    _appliedHotkeyVersion = hotkeySnap.Version;
                    ApplySnapshotToRows(hotkeySnap);
                }
            }

            RefreshRowPresentation();
        });
    }

    public void ToggleCapture(HotkeyAction action)
    {
        if (_disposed)
        {
            return;
        }

        HotkeyRowViewModel row = GetRow(action);
        if (row.IsRecording)
        {
            CancelCapture();
        }
        else
        {
            BeginCapture(action);
        }
    }

    public void BeginCapture(HotkeyAction action)
    {
        bool shouldSuspend = false;
        lock (_syncGate)
        {
            if (_disposed)
            {
                return;
            }

            if (!_hotkeysSuspended)
            {
                _hotkeysSuspended = true;
                shouldSuspend = true;
            }
        }

        if (shouldSuspend)
        {
            // Suspend OS global hotkeys while recording so pressing an in-use combo reaches HotkeyCaptureControl
            // instead of firing the app action via WM_HOTKEY (MAJOR-2).
            try
            {
                _hotkeyService.UnregisterAll();
            }
            catch (ObjectDisposedException)
            {
                lock (_syncGate)
                {
                    _hotkeysSuspended = false;
                }

                return;
            }
        }

        for (int i = 0; i < Rows.Count; i++)
        {
            HotkeyRowViewModel row = Rows[i];
            bool target = row.Action == action;
            row.IsRecording = target;
            row.HeldModifiers = HotkeyModifiers.None;
            if (target)
            {
                row.InlineError = null;
            }
        }

        RefreshRowPresentation();
    }

    public void CancelCapture()
    {
        if (_disposed)
        {
            return;
        }

        bool changed = false;
        for (int i = 0; i < Rows.Count; i++)
        {
            if (Rows[i].IsRecording || Rows[i].HeldModifiers != HotkeyModifiers.None)
            {
                Rows[i].IsRecording = false;
                Rows[i].HeldModifiers = HotkeyModifiers.None;
                changed = true;
            }
        }

        HotkeyRegistrationSnapshot? resumed = ResumeHotkeysIfSuspended();
        if (resumed is not null)
        {
            ApplyHotkeySnapshot(resumed);
        }

        if (changed || resumed is not null)
        {
            RefreshRowPresentation();
        }
    }

    public void UpdateHeldModifiers(HotkeyAction action, HotkeyModifiers modifiers)
    {
        if (_disposed)
        {
            return;
        }

        HotkeyRowViewModel row = GetRow(action);
        if (!row.IsRecording)
        {
            return;
        }

        row.HeldModifiers = modifiers;
        UpdateRowGestureDisplay(row);
    }

    public async Task<HotkeyAssignOutcome> HandleCapturedKeyAsync(
        HotkeyAction action,
        HotkeyModifiers modifiers,
        HotkeyKey key,
        bool isModifierKey)
    {
        if (_disposed)
        {
            return HotkeyAssignOutcome.None;
        }

        HotkeyRowViewModel row = GetRow(action);
        HotkeyCaptureResult evaluation = HotkeyCaptureEvaluator.Evaluate(modifiers, key, isModifierKey);

        switch (evaluation.Outcome)
        {
            case HotkeyCaptureOutcome.None:
                row.HeldModifiers = HotkeyModifiers.None;
                UpdateRowGestureDisplay(row);
                return HotkeyAssignOutcome.Pending;

            case HotkeyCaptureOutcome.PendingModifiersOnly:
                row.HeldModifiers = evaluation.Modifiers;
                UpdateRowGestureDisplay(row);
                return HotkeyAssignOutcome.Pending;

            case HotkeyCaptureOutcome.Cancelled:
            case HotkeyCaptureOutcome.ExitFocus:
                CancelCapture();
                return HotkeyAssignOutcome.Cancelled;

            case HotkeyCaptureOutcome.Cleared:
                return await ClearHotkeyAsync(action).ConfigureAwait(false);

            case HotkeyCaptureOutcome.RejectedRequiresModifier:
                EndRecordingWithInlineError(row, new InlineValidationError(
                    InlineValidationKind.RequiresModifier,
                    evaluation.RawAttemptedText ?? string.Empty));
                return HotkeyAssignOutcome.RejectedInvalid;

            case HotkeyCaptureOutcome.RejectedReserved:
                EndRecordingWithInlineError(row, new InlineValidationError(
                    InlineValidationKind.Reserved,
                    evaluation.RawAttemptedText ?? string.Empty));
                return HotkeyAssignOutcome.RejectedInvalid;

            case HotkeyCaptureOutcome.RejectedUnsupportedKey:
                EndRecordingWithInlineError(row, new InlineValidationError(
                    InlineValidationKind.UnsupportedKey,
                    evaluation.RawAttemptedText ?? string.Empty));
                return HotkeyAssignOutcome.RejectedInvalid;

            case HotkeyCaptureOutcome.Captured:
                return await AssignGestureAsync(action, evaluation.Gesture).ConfigureAwait(false);

            default:
                return HotkeyAssignOutcome.None;
        }
    }

    public async Task<HotkeyAssignOutcome> AssignGestureAsync(HotkeyAction action, HotkeyGesture gesture)
    {
        if (_disposed)
        {
            return HotkeyAssignOutcome.None;
        }

        if (gesture.IsEmpty)
        {
            return await ClearHotkeyAsync(action).ConfigureAwait(false);
        }

        await _operationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return HotkeyAssignOutcome.None;
            }

            HotkeyRowViewModel row = GetRow(action);
            ClearRecordingFlagsOnUi();

            // Reject duplicates against any other configured or active action BEFORE modifying OS hotkeys or settings.
            if (TryFindDuplicateOwner(action, gesture, out HotkeyAction owner))
            {
                HotkeyRegistrationSnapshot? resumedDup = ResumeHotkeysIfSuspended();
                if (resumedDup is not null)
                {
                    ApplyHotkeySnapshot(resumedDup);
                }

                SetInlineErrorOnUi(row, new InlineValidationError(InlineValidationKind.Duplicate, gesture.ToString(), owner));
                return HotkeyAssignOutcome.RejectedDuplicate;
            }

            // If hotkeys were suspended for capture, restore the previous working bindings first so Rebind can both
            // validate OS availability and populate RestoredGesture if the new combo is taken (MAJOR-2 + MAJOR-3).
            _ = ResumeHotkeysIfSuspended();

            HotkeyRegistrationSnapshot snap;
            try
            {
                snap = _hotkeyService.Rebind(action, gesture);
            }
            catch (ObjectDisposedException)
            {
                return HotkeyAssignOutcome.None;
            }

            HotkeyRegistrationEntry entry = snap.GetEntry(action);

            // MAJOR-3: Persist the new gesture ONLY when OS registration succeeded. On conflict or failure, keep the
            // working shortcut in settings so a restart never loses it, while surfacing the conflict + RestoredGesture.
            if (entry.Status == HotkeyRegistrationStatus.Registered)
            {
                string canonical = gesture.ToString();
                bool saved = await PersistHotkeySettingsAsync(
                    s => SetSettingsGesture(s.Hotkeys, action, canonical)).ConfigureAwait(false);

                if (saved)
                {
                    row.ConfiguredGesture = gesture;
                    row.ConfiguredRawGesture = canonical;
                    row.InlineError = null;

                    // If a capture begin/cancel raced with this in-flight save, ResumeHotkeysIfSuspended re-applied
                    // pre-save settings. Reconcile OS registrations whenever capture is not currently active.
                    bool suspended;
                    lock (_syncGate)
                    {
                        suspended = _hotkeysSuspended || _disposed;
                    }

                    if (!suspended)
                    {
                        HotkeyRegistrationEntry liveEntry = _hotkeyService.Snapshot.GetEntry(action);
                        if (!liveEntry.IsRegistered || liveEntry.Gesture != gesture)
                        {
                            HotkeyRegistrationSnapshot? reconciled = TryApplyHotkeySettings(_controller.CurrentSettings.Hotkeys);
                            if (reconciled is not null)
                            {
                                snap = reconciled;
                            }
                        }
                    }
                }
                else if (!_disposed)
                {
                    // Persistence failed unexpectedly: keep OS registrations aligned with persisted settings.
                    HotkeyRegistrationSnapshot? rolledBack = TryApplyHotkeySettings(_controller.CurrentSettings.Hotkeys);
                    if (rolledBack is not null)
                    {
                        snap = rolledBack;
                    }

                    await ResyncFromControllerSafeAsync().ConfigureAwait(false);
                }
            }

            ApplyHotkeySnapshot(snap);
            SyncSettingsAndRefreshOnUi(_controller.CurrentSettings.Hotkeys);

            return entry.Status switch
            {
                HotkeyRegistrationStatus.Registered => HotkeyAssignOutcome.Assigned,
                HotkeyRegistrationStatus.ConflictTaken => HotkeyAssignOutcome.ConflictTaken,
                HotkeyRegistrationStatus.ConflictDuplicate => HotkeyAssignOutcome.RejectedDuplicate,
                HotkeyRegistrationStatus.InvalidGesture => HotkeyAssignOutcome.RejectedInvalid,
                HotkeyRegistrationStatus.RegistrationFailed => HotkeyAssignOutcome.RegistrationFailed,
                _ => HotkeyAssignOutcome.None,
            };
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public async Task<HotkeyAssignOutcome> ClearHotkeyAsync(HotkeyAction action)
    {
        if (_disposed)
        {
            return HotkeyAssignOutcome.None;
        }

        await _operationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return HotkeyAssignOutcome.None;
            }

            HotkeyRowViewModel row = GetRow(action);
            ClearRecordingFlagsOnUi();
            row.InlineError = null;

            bool wasSuspended = ConsumeSuspendedFlag();

            bool saved = await PersistHotkeySettingsAsync(
                s => SetSettingsGesture(s.Hotkeys, action, string.Empty)).ConfigureAwait(false);

            HotkeyRegistrationSnapshot? snap;
            if (saved)
            {
                row.ConfiguredGesture = HotkeyGesture.Empty;
                row.ConfiguredRawGesture = string.Empty;
                snap = wasSuspended
                    ? TryApplyHotkeySettings(_controller.CurrentSettings.Hotkeys)
                    : TryRebind(action, HotkeyGesture.Empty);
            }
            else
            {
                snap = wasSuspended ? TryApplyHotkeySettings(_controller.CurrentSettings.Hotkeys) : null;
                if (!_disposed)
                {
                    await ResyncFromControllerSafeAsync().ConfigureAwait(false);
                }
            }

            if (snap is not null)
            {
                ApplyHotkeySnapshot(snap);
            }

            SyncSettingsAndRefreshOnUi(_controller.CurrentSettings.Hotkeys);
            return saved ? HotkeyAssignOutcome.Cleared : HotkeyAssignOutcome.None;
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public async Task RestoreDefaultsAsync()
    {
        if (_disposed)
        {
            return;
        }

        await _operationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            ClearRecordingFlagsOnUi();
            _ = ConsumeSuspendedFlag();
            for (int i = 0; i < Rows.Count; i++)
            {
                Rows[i].InlineError = null;
            }

            var defaults = new HotkeySettingsModel();
            bool saved = await PersistHotkeySettingsAsync(s =>
            {
                s.Hotkeys.ShowHideCaptions = defaults.ShowHideCaptions;
                s.Hotkeys.ToggleLock = defaults.ToggleLock;
                s.Hotkeys.CycleMode = defaults.CycleMode;
                s.Hotkeys.PauseResume = defaults.PauseResume;
            }).ConfigureAwait(false);

            HotkeySettingsModel target = saved ? defaults : _controller.CurrentSettings.Hotkeys;
            HotkeyRegistrationSnapshot? snap = TryApplyHotkeySettings(target);

            if (saved)
            {
                ApplySettingsToRows(defaults);
            }
            else if (!_disposed)
            {
                await ResyncFromControllerSafeAsync().ConfigureAwait(false);
            }

            if (snap is not null)
            {
                ApplyHotkeySnapshot(snap);
            }

            SyncSettingsAndRefreshOnUi(target);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    /// <summary>
    /// Re-attempts global hotkey registration for the currently saved shortcuts (for example after the user closes a
    /// conflicting app or another SubFloat window). Explicit user action only; never polls.
    /// </summary>
    public async Task RetryRegistrationAsync()
    {
        if (_disposed)
        {
            return;
        }

        await _operationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            ClearRecordingFlagsOnUi();
            _ = ConsumeSuspendedFlag();
            for (int i = 0; i < Rows.Count; i++)
            {
                Rows[i].InlineError = null;
            }

            HotkeySettingsModel current = _controller.CurrentSettings.Hotkeys;
            HotkeyRegistrationSnapshot? snap = TryApplyHotkeySettings(current);
            if (snap is not null)
            {
                ApplyHotkeySnapshot(snap);
            }

            SyncSettingsAndRefreshOnUi(current);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    /// <summary>
    /// Applies a hotkey registration snapshot with strict monotonic <see cref="HotkeyRegistrationSnapshot.Version"/>
    /// guarding (LC-33 r3 NIT-3) so stale out-of-order deliveries never overwrite newer status.
    /// While capture is temporarily suspending global hotkeys, the transient Unbound snapshot advances the version
    /// without clearing non-recording rows' visual badges.
    /// </summary>
    public void ApplyHotkeySnapshot(HotkeyRegistrationSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_syncGate)
        {
            if (_disposed || snapshot.Version <= _appliedHotkeyVersion)
            {
                return;
            }

            _appliedHotkeyVersion = snapshot.Version;
            if (_hotkeysSuspended)
            {
                return;
            }
        }

        _dispatcher.InvokeAsync(() =>
        {
            lock (_syncGate)
            {
                if (_disposed || _hotkeysSuspended || snapshot.Version < _appliedHotkeyVersion)
                {
                    return;
                }
            }

            ApplySnapshotToRows(snapshot);
            RefreshRowPresentation();
        });
    }

    /// <summary>Applies culture changes with strict monotonic <see cref="CultureChangedEventArgs.Version"/> checking.</summary>
    public void ApplyCultureChanged(CultureChangedEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        lock (_syncGate)
        {
            if (_disposed || e.Version <= _appliedCultureVersion)
            {
                return;
            }

            _appliedCultureVersion = e.Version;
        }

        _dispatcher.InvokeAsync(() =>
        {
            lock (_syncGate)
            {
                if (_disposed || e.Version < _appliedCultureVersion)
                {
                    return;
                }
            }

            RefreshLocalizedText();
        });
    }

    public void Dispose()
    {
        bool shouldRestore;
        lock (_syncGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _deferredExternalSnapshot = null;
            shouldRestore = _hotkeysSuspended;
            _hotkeysSuspended = false;
        }

        _localizer.CultureChanged -= OnLocalizerCultureChanged;
        _controller.SettingsChanged -= OnControllerSettingsChanged;
        _hotkeyService.SnapshotChanged -= OnHotkeySnapshotChanged;

        if (shouldRestore)
        {
            // Guarantee global hotkeys never stay unregistered when the page is closed or navigated away mid-capture.
            _ = TryApplyHotkeySettings(_controller.CurrentSettings.Hotkeys);
        }
    }

    private void EndRecordingWithInlineError(HotkeyRowViewModel row, InlineValidationError error)
    {
        row.IsRecording = false;
        row.HeldModifiers = HotkeyModifiers.None;

        HotkeyRegistrationSnapshot? resumed = ResumeHotkeysIfSuspended();
        if (resumed is not null)
        {
            ApplyHotkeySnapshot(resumed);
        }

        SetInlineErrorOnUi(row, error);
    }

    private void ClearRecordingFlagsOnUi()
    {
        _dispatcher.InvokeAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            for (int i = 0; i < Rows.Count; i++)
            {
                Rows[i].IsRecording = false;
                Rows[i].HeldModifiers = HotkeyModifiers.None;
            }
        });
    }

    private void SetInlineErrorOnUi(HotkeyRowViewModel row, InlineValidationError error)
    {
        _dispatcher.InvokeAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            row.IsRecording = false;
            row.HeldModifiers = HotkeyModifiers.None;
            row.InlineError = error;
            RefreshRowPresentation();
        });
    }

    private bool ConsumeSuspendedFlag()
    {
        lock (_syncGate)
        {
            bool was = _hotkeysSuspended;
            _hotkeysSuspended = false;
            return was;
        }
    }

    private HotkeyRegistrationSnapshot? ResumeHotkeysIfSuspended()
    {
        if (!ConsumeSuspendedFlag())
        {
            return null;
        }

        return TryApplyHotkeySettings(_controller.CurrentSettings.Hotkeys);
    }

    private HotkeyRegistrationSnapshot? TryApplyHotkeySettings(HotkeySettingsModel settings)
    {
        try
        {
            return _hotkeyService.ApplySettings(settings);
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    private HotkeyRegistrationSnapshot? TryRebind(HotkeyAction action, HotkeyGesture gesture)
    {
        try
        {
            return _hotkeyService.Rebind(action, gesture);
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    private async Task<bool> PersistHotkeySettingsAsync(Action<AppSettings> edit)
    {
        lock (_syncGate)
        {
            if (_disposed)
            {
                return false;
            }

            _inFlightWriteCount++;
        }

        bool succeeded = false;
        try
        {
            await _controller.UpdateSettingsAsync(edit).ConfigureAwait(false);
            lock (_syncGate)
            {
                _appliedSettingsVersion = Math.Max(_appliedSettingsVersion, _controller.SettingsVersion);
            }

            succeeded = true;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or OperationCanceledException)
        {
            // Expected during shutdown or superseded stop.
        }
        catch (Exception)
        {
            // Handled via caller resync; never escape to dispatcher crash handler.
        }
        finally
        {
            SettingsSnapshot? deferred = null;
            lock (_syncGate)
            {
                _inFlightWriteCount = Math.Max(0, _inFlightWriteCount - 1);
                if (_inFlightWriteCount == 0 && !_disposed && _deferredExternalSnapshot is not null)
                {
                    deferred = _deferredExternalSnapshot;
                    _deferredExternalSnapshot = null;
                }
            }

            if (deferred is not null)
            {
                ReconcileDeferredSnapshot(deferred);
            }
        }

        return succeeded;
    }

    private void ReconcileDeferredSnapshot(SettingsSnapshot deferred)
    {
        long latestVersion = Math.Max(deferred.Version, _controller.SettingsVersion);
        AppSettings latestSettings = _controller.SettingsVersion >= deferred.Version
            ? _controller.CurrentSettings
            : deferred.Settings;

        lock (_syncGate)
        {
            if (_disposed || _inFlightWriteCount > 0)
            {
                return;
            }

            _appliedSettingsVersion = Math.Max(_appliedSettingsVersion, latestVersion);
        }

        _dispatcher.InvokeAsync(() =>
        {
            lock (_syncGate)
            {
                if (_disposed || _inFlightWriteCount > 0 || latestVersion < _appliedSettingsVersion)
                {
                    return;
                }
            }

            ApplySettingsToRows(latestSettings.Hotkeys);
            RefreshRowPresentation();
        });
    }

    private async Task ResyncFromControllerSafeAsync()
    {
        try
        {
            SettingsSnapshot snapshot = await _controller.GetSettingsSnapshotAsync().ConfigureAwait(false);
            _dispatcher.InvokeAsync(() =>
            {
                lock (_syncGate)
                {
                    if (_disposed || _inFlightWriteCount > 0 || snapshot.Version < _appliedSettingsVersion)
                    {
                        return;
                    }

                    _appliedSettingsVersion = Math.Max(_appliedSettingsVersion, snapshot.Version);
                }

                ApplySettingsToRows(snapshot.Settings.Hotkeys);
                RefreshRowPresentation();
            });
        }
        catch (Exception)
        {
            // Controller disposed during teardown.
        }
    }

    private bool TryFindDuplicateOwner(HotkeyAction targetAction, HotkeyGesture candidate, out HotkeyAction owner)
    {
        for (int i = 0; i < Rows.Count; i++)
        {
            HotkeyRowViewModel other = Rows[i];
            if (other.Action == targetAction)
            {
                continue;
            }

            if (!other.ConfiguredGesture.IsEmpty && other.ConfiguredGesture == candidate)
            {
                owner = other.Action;
                return true;
            }

            if (other.LastEntry is { Status: HotkeyRegistrationStatus.Registered } reg && reg.Gesture == candidate)
            {
                owner = other.Action;
                return true;
            }

            if (other.LastEntry?.RestoredGesture is { IsEmpty: false } restored && restored == candidate)
            {
                owner = other.Action;
                return true;
            }
        }

        owner = default;
        return false;
    }

    private void ApplySettingsToRows(HotkeySettingsModel settings)
    {
        for (int i = 0; i < Rows.Count; i++)
        {
            HotkeyRowViewModel row = Rows[i];
            string raw = GetSettingsGesture(settings, row.Action).Trim();
            row.ConfiguredRawGesture = raw;
            row.ConfiguredGesture = HotkeyGesture.TryParse(raw, out HotkeyGesture parsed)
                ? parsed
                : HotkeyGesture.Empty;
        }
    }

    private void ApplySnapshotToRows(HotkeyRegistrationSnapshot snapshot)
    {
        for (int i = 0; i < Rows.Count; i++)
        {
            HotkeyRowViewModel row = Rows[i];
            row.LastEntry = snapshot.GetEntry(row.Action);
            if (row.LastEntry.Status == HotkeyRegistrationStatus.Registered || row.LastEntry.HasConflict)
            {
                // OS registration update supersedes stale transient inline error for this row.
                row.InlineError = null;
            }
        }
    }

    private void RefreshLocalizedText()
    {
        PageHeading = _localizer[ResourceArea, "Page_Heading"];
        PageSubtitle = _localizer[ResourceArea, "Page_Subtitle"];
        ShortcutsSectionHeading = _localizer[ResourceArea, "Section_Shortcuts"];
        CaptureHint = _localizer[ResourceArea, "Capture_Hint"];
        RestoreDefaultsLabel = _localizer[ResourceArea, "Button_RestoreDefaults"];
        RetryRegistrationLabel = _localizer[ResourceArea, "Button_RetryRegistration"];

        for (int i = 0; i < Rows.Count; i++)
        {
            HotkeyRowViewModel row = Rows[i];
            row.ActionName = FormatActionName(row.Action);
            row.ActionDescription = _localizer[ResourceArea, $"Action_{row.Action}_Desc"];
            row.ClearButtonLabel = _localizer[ResourceArea, "Button_Clear"];
        }

        RefreshRowPresentation();
    }

    private void SyncSettingsAndRefreshOnUi(HotkeySettingsModel settings)
    {
        _dispatcher.InvokeAsync(() =>
        {
            if (!_disposed)
            {
                ApplySettingsToRows(settings);
                RefreshRowPresentation();
            }
        });
    }

    private void RefreshRowPresentation()
    {
        int conflictCount = 0;
        bool hasTakenConflict = false;
        var conflictedItems = new List<string>(Rows.Count);
        bool allDefaults = true;

        for (int i = 0; i < Rows.Count; i++)
        {
            HotkeyRowViewModel row = Rows[i];
            HotkeyRegistrationEntry? entry = row.LastEntry;

            UpdateRowGestureDisplay(row);
            row.ActionButtonLabel = _localizer[ResourceArea, row.IsRecording ? "Button_Cancel" : "Button_Change"];
            row.CanClear = !string.IsNullOrEmpty(row.ConfiguredRawGesture) || !row.ConfiguredGesture.IsEmpty;

            if (row.ConfiguredGesture != row.DefaultGesture)
            {
                allDefaults = false;
            }

            if (row.InlineError is { } inlineError)
            {
                row.IsRequestedActive = false;
                row.IsUnbound = false;
                row.HasConflict = true;
                row.StatusBadgeText = _localizer[ResourceArea, "Status_Conflict"];
                row.ConflictMessage = FormatInlineError(inlineError);
                row.HasRestoredGesture = !row.ConfiguredGesture.IsEmpty && entry is { IsRegistered: true };
                row.RestoredGestureNotice = row.HasRestoredGesture
                    ? _localizer.Format(ResourceArea, "RestoredActiveNotice", row.ConfiguredGesture.ToString())
                    : string.Empty;
                conflictCount++;
                conflictedItems.Add(FormatConflictItem(row.ActionName, inlineError.AttemptedGesture));
                continue;
            }

            // LC-33 r3 NIT-5: Use Status == Registered strictly for "requested shortcut works", and surface
            // entry.RestoredGesture separately when a previous working shortcut remains active after a conflict.
            if (entry is not null && entry.HasConflict)
            {
                row.IsRequestedActive = false;
                row.IsUnbound = false;
                row.HasConflict = true;
                row.StatusBadgeText = _localizer[ResourceArea, "Status_Conflict"];
                row.ConflictMessage = FormatRegistrationConflict(entry);
                row.HasRestoredGesture = entry.RestoredGesture is { IsEmpty: false };
                row.RestoredGestureNotice = entry.RestoredGesture is { IsEmpty: false } restored
                    ? _localizer.Format(ResourceArea, "RestoredActiveNotice", restored.ToString())
                    : string.Empty;
                conflictCount++;
                hasTakenConflict |= entry.Status == HotkeyRegistrationStatus.ConflictTaken;
                conflictedItems.Add(FormatConflictItem(row.ActionName, entry.DisplayGesture));
            }
            else if (entry is { Status: HotkeyRegistrationStatus.Registered })
            {
                row.IsRequestedActive = true;
                row.IsUnbound = false;
                row.HasConflict = false;
                row.StatusBadgeText = _localizer[ResourceArea, "Status_Registered"];
                row.ConflictMessage = string.Empty;
                row.HasRestoredGesture = false;
                row.RestoredGestureNotice = string.Empty;
            }
            else
            {
                row.IsRequestedActive = false;
                row.IsUnbound = true;
                row.HasConflict = false;
                row.StatusBadgeText = _localizer[ResourceArea, "Status_Unbound"];
                row.ConflictMessage = string.Empty;
                row.HasRestoredGesture = false;
                row.RestoredGestureNotice = string.Empty;
            }
        }

        HasAnyConflict = conflictCount > 0;
        ConflictSummaryText = conflictCount switch
        {
            0 => string.Empty,
            1 => _localizer[ResourceArea, "ConflictBanner_Single"],
            _ => _localizer.Format(ResourceArea, "ConflictBanner_Multiple", conflictCount),
        };
        ConflictDetailText = conflictedItems.Count == 0
            ? string.Empty
            : _localizer.Format(
                ResourceArea,
                hasTakenConflict ? "ConflictBanner_TakenDetail" : "ConflictBanner_GeneralDetail",
                string.Join(", ", conflictedItems));
        HasConflictDetail = ConflictDetailText.Length > 0;
        CanRestoreDefaults = !allDefaults || HasAnyConflict;
    }

    private static string FormatConflictItem(string actionName, string gesture) =>
        string.IsNullOrWhiteSpace(gesture) ? actionName : $"{actionName} ({gesture})";

    private void UpdateRowGestureDisplay(HotkeyRowViewModel row)
    {
        if (row.IsRecording)
        {
            if (row.HeldModifiers != HotkeyModifiers.None)
            {
                string mods = HotkeyCaptureEvaluator.FormatModifiersPreview(row.HeldModifiers);
                row.GestureDisplay = _localizer.Format(ResourceArea, "Capture_ModifiersHeld", mods);
            }
            else
            {
                row.GestureDisplay = _localizer[ResourceArea, "Capture_PressKeys"];
            }

            return;
        }

        if (!row.ConfiguredGesture.IsEmpty)
        {
            row.GestureDisplay = row.ConfiguredGesture.ToString();
            return;
        }

        if (!string.IsNullOrWhiteSpace(row.ConfiguredRawGesture))
        {
            row.GestureDisplay = row.ConfiguredRawGesture;
            return;
        }

        row.GestureDisplay = _localizer[ResourceArea, "Capture_NotSet"];
    }

    private string FormatActionName(HotkeyAction action) =>
        _localizer[ResourceArea, $"Action_{action}_Name"];

    private string FormatInlineError(InlineValidationError error) => error.Kind switch
    {
        InlineValidationKind.Duplicate => _localizer.Format(
            ResourceArea,
            "Error_Duplicate",
            error.AttemptedGesture,
            error.ConflictingAction is { } other ? FormatActionName(other) : string.Empty),
        InlineValidationKind.RequiresModifier => _localizer[ResourceArea, "Error_RequiresModifier"],
        InlineValidationKind.Reserved => _localizer.Format(ResourceArea, "Error_Reserved", error.AttemptedGesture),
        _ => _localizer[ResourceArea, "Error_UnsupportedKey"],
    };

    private string FormatRegistrationConflict(HotkeyRegistrationEntry entry)
    {
        string gestureText = entry.DisplayGesture;
        return entry.Status switch
        {
            HotkeyRegistrationStatus.ConflictTaken => _localizer.Format(ResourceArea, "Conflict_Taken", gestureText),
            HotkeyRegistrationStatus.ConflictDuplicate => _localizer.Format(
                ResourceArea,
                "Conflict_Duplicate",
                gestureText,
                entry.ConflictingAction is { } other ? FormatActionName(other) : string.Empty),
            HotkeyRegistrationStatus.InvalidGesture => _localizer.Format(ResourceArea, "Conflict_Invalid", gestureText),
            HotkeyRegistrationStatus.RegistrationFailed => _localizer.Format(ResourceArea, "Conflict_Failed", gestureText),
            _ => string.Empty,
        };
    }

    private static string GetSettingsGesture(HotkeySettingsModel settings, HotkeyAction action) => action switch
    {
        HotkeyAction.ShowHideCaptions => settings.ShowHideCaptions ?? string.Empty,
        HotkeyAction.ToggleLock => settings.ToggleLock ?? string.Empty,
        HotkeyAction.CycleMode => settings.CycleMode ?? string.Empty,
        HotkeyAction.PauseResume => settings.PauseResume ?? string.Empty,
        _ => string.Empty,
    };

    private static void SetSettingsGesture(HotkeySettingsModel settings, HotkeyAction action, string value)
    {
        switch (action)
        {
            case HotkeyAction.ShowHideCaptions:
                settings.ShowHideCaptions = value;
                break;
            case HotkeyAction.ToggleLock:
                settings.ToggleLock = value;
                break;
            case HotkeyAction.CycleMode:
                settings.CycleMode = value;
                break;
            case HotkeyAction.PauseResume:
                settings.PauseResume = value;
                break;
        }
    }

    private void OnLocalizerCultureChanged(object? sender, CultureChangedEventArgs e) =>
        ApplyCultureChanged(e);

    private void OnHotkeySnapshotChanged(HotkeyRegistrationSnapshot snapshot) =>
        ApplyHotkeySnapshot(snapshot);

    private void OnControllerSettingsChanged(SettingsSnapshot snapshot)
    {
        lock (_syncGate)
        {
            if (_disposed || snapshot.Version <= _appliedSettingsVersion)
            {
                return;
            }

            if (_inFlightWriteCount > 0)
            {
                if (_deferredExternalSnapshot is null || snapshot.Version > _deferredExternalSnapshot.Version)
                {
                    _deferredExternalSnapshot = snapshot;
                }

                return;
            }

            _appliedSettingsVersion = snapshot.Version;
        }

        _dispatcher.InvokeAsync(() =>
        {
            lock (_syncGate)
            {
                if (_disposed || snapshot.Version < _appliedSettingsVersion || _inFlightWriteCount > 0)
                {
                    return;
                }
            }

            ApplySettingsToRows(snapshot.Settings.Hotkeys);
            RefreshRowPresentation();
        });
    }
}
