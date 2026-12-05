using System.Collections.Immutable;
using System.Runtime.InteropServices;
using SubFloat.Core.Settings;

namespace SubFloat.Core.Captions.Presentation;

/// <summary>
/// Stateful, thread-safe caption presenter coordinating source/translation layout, mode slot reservation,
/// minimum display holding (1.2 s), text-length expiry (<c>clamp(2.5 s, chars × 60 ms, 7 s)</c>),
/// same-language source-only skip, late-translation history-only routing, and overlay status pills.
/// </summary>
/// <remarks>
/// <para>
/// Memory bounds: tracks at most <see cref="MaxTrackedSegments"/> (32) recent segments in a fixed-size circular
/// array and delegates line layout to two bounded <see cref="CaptionLineLayouter"/> instances (2 lines each).
/// No unbounded queues or transcript histories are retained in memory.
/// </para>
/// <para>
/// CPU / Timers: uses a single one-shot <see cref="ITimer"/> obtained from the injected <see cref="TimeProvider"/>.
/// The timer is disarmed (<see cref="Timeout.InfiniteTimeSpan"/>) whenever idle (0% idle CPU); no real-clock reads
/// or polling loops exist.
/// </para>
/// <para>
/// Thread safety: state transitions are serialised under an internal <see cref="Lock"/> and
/// <see cref="SnapshotChanged"/> is always invoked outside the lock.
/// </para>
/// </remarks>
public sealed class CaptionPresenter : IDisposable
{
    /// <summary>Maximum number of recent segments retained for visibility and translation attachment.</summary>
    public const int MaxTrackedSegments = 32;

    private readonly Lock _gate = new();
    private readonly CaptionPresenterOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly CaptionLineLayouter _sourceLayouter;
    private readonly CaptionLineLayouter _translationLayouter;
    private readonly ITimer _timer;
    private readonly TrackedSegment[] _segments = new TrackedSegment[MaxTrackedSegments];
    private readonly DateTimeOffset[] _sourceSlotShownAt;
    private readonly DateTimeOffset[] _translationSlotShownAt;

    private int _segmentCount;
    private int _segmentHead;
    private long _highestTranslatedSegmentId;

    private CaptionMode _mode;
    private int _cellsPerLine;
    private string _targetLanguage;
    private CaptionOverlayStatus _status = CaptionOverlayStatus.Listening;
    private string? _statusReasonCode;
    private bool _isSameLanguageActive;

    private ImmutableArray<CaptionLine> _displayedSourceLines;
    private ImmutableArray<CaptionLine> _displayedTranslationLines;
    private long _displayedSourceTopLineId;
    private long _displayedTranslationTopLineId;

    private bool _pendingSourceScroll;
    private DateTimeOffset _sourceScrollReadyAtUtc;
    private bool _pendingTranslationScroll;
    private DateTimeOffset _translationScrollReadyAtUtc;
    private bool _pendingSoftClear;
    private DateTimeOffset _softClearReadyAtUtc;
    private DateTimeOffset? _expiresAtUtc;
    private DateTimeOffset? _silencePillEndsAtUtc;
    private bool _silencePillActive;

    private long _sequenceNumber;
    private CaptionPresentationSnapshot _currentSnapshot;
    private bool _disposed;

    public CaptionPresenter(CaptionPresenterOptions? options = null, TimeProvider? timeProvider = null)
    {
        _options = options ?? new CaptionPresenterOptions();
        _options.Validate();

        _timeProvider = timeProvider ?? TimeProvider.System;
        _mode = _options.Mode;
        _cellsPerLine = _options.CellsPerLine;
        _targetLanguage = string.IsNullOrWhiteSpace(_options.TargetLanguage) ? "vi" : _options.TargetLanguage.Trim();

        _sourceLayouter = new CaptionLineLayouter(_cellsPerLine, _options.MaxLinesPerLanguage);
        _translationLayouter = new CaptionLineLayouter(_cellsPerLine, _options.MaxLinesPerLanguage);
        _displayedSourceLines = _sourceLayouter.CurrentLines;
        _displayedTranslationLines = _translationLayouter.CurrentLines;
        _displayedSourceTopLineId = _sourceLayouter.VisibleTopLineId;
        _displayedTranslationTopLineId = _translationLayouter.VisibleTopLineId;
        _sourceSlotShownAt = new DateTimeOffset[_options.MaxLinesPerLanguage];
        _translationSlotShownAt = new DateTimeOffset[_options.MaxLinesPerLanguage];

        _currentSnapshot = BuildSnapshotLocked(
            CaptionTrackTransition.None,
            CaptionTrackTransition.None,
            sourceScrollDelta: 0,
            translationScrollDelta: 0);

        _timer = _timeProvider.CreateTimer(
            static state => ((CaptionPresenter)state!).OnTimerElapsed(),
            this,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);
    }

    /// <summary>Raised outside internal locks whenever the immutable presentation snapshot changes.</summary>
    public event EventHandler<CaptionPresentationSnapshot>? SnapshotChanged;

    public CaptionPresentationSnapshot CurrentSnapshot
    {
        get
        {
            lock (_gate)
            {
                return _currentSnapshot;
            }
        }
    }

    public CaptionMode Mode
    {
        get
        {
            lock (_gate)
            {
                return _mode;
            }
        }
    }

    public int CellsPerLine
    {
        get
        {
            lock (_gate)
            {
                return _cellsPerLine;
            }
        }
    }

    public string TargetLanguage
    {
        get
        {
            lock (_gate)
            {
                return _targetLanguage;
            }
        }
    }

    public CaptionOverlayStatus Status
    {
        get
        {
            lock (_gate)
            {
                return _status;
            }
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="sourceLanguage"/> and <paramref name="targetLanguage"/>
    /// resolve to the same primary language subtag (case-insensitive). Unknown or <c>auto</c> languages return <see langword="false"/>.
    /// </summary>
    public static bool AreSameLanguage(string? sourceLanguage, string? targetLanguage)
    {
        ReadOnlySpan<char> source = ExtractPrimarySubtag(sourceLanguage);
        ReadOnlySpan<char> target = ExtractPrimarySubtag(targetLanguage);
        if (source.IsEmpty || target.IsEmpty || source.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return source.Equals(target, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Applies a streaming partial source hypothesis update.</summary>
    public CaptionSourceUpdateResult UpdatePartial(CaptionPartialUpdate update)
    {
        CaptionPresentationSnapshot? changedSnapshot = null;
        CaptionPresentationSnapshot current;
        bool requiresTranslation;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            DateTimeOffset now = _timeProvider.GetUtcNow();
            ProcessDueDeadlinesLocked(now, out _);

            bool sameLang = AreSameLanguage(update.Language, _targetLanguage);
            requiresTranslation = !sameLang;

            CaptionLayoutResult layout = _sourceLayouter.ApplyPartial(
                update.SegmentId,
                update.CommittedText,
                update.TailText,
                update.Language);

            if (!layout.TextChanged)
            {
                UpsertSegmentLocked(
                    update.SegmentId,
                    update.CommittedText,
                    update.TailText,
                    update.Language,
                    isFinal: false,
                    sameLang,
                    lastVisibleLineId: layout.TipLineId);
                current = _currentSnapshot;
            }
            else
            {
                _pendingSoftClear = false;
                _silencePillActive = false;
                _silencePillEndsAtUtc = null;
                _isSameLanguageActive = sameLang;

                UpsertSegmentLocked(
                    update.SegmentId,
                    update.CommittedText,
                    update.TailText,
                    update.Language,
                    isFinal: false,
                    sameLang,
                    lastVisibleLineId: layout.TipLineId);

                ApplySourceLayoutResultLocked(layout, now, out CaptionTrackTransition transition, out int scrollDelta, out bool displayChanged);

                if (displayChanged)
                {
                    CaptionTrackTransition translationTransition = ClearStaleTranslationIfAllSourceSameLanguageLocked();
                    ResetExpiryLocked(now);
                    current = PublishSnapshotLocked(transition, translationTransition, scrollDelta, 0);
                    changedSnapshot = current;
                }
                else
                {
                    current = _currentSnapshot;
                }

                ArmTimerLocked(now);
            }
        }

        if (changedSnapshot is not null)
        {
            RaiseSnapshotChanged(changedSnapshot);
        }

        return new CaptionSourceUpdateResult(current, requiresTranslation);
    }

    /// <summary>Applies a finalized source segment.</summary>
    public CaptionSourceUpdateResult ApplyFinal(CaptionFinalUpdate update)
    {
        CaptionPresentationSnapshot? changedSnapshot = null;
        CaptionPresentationSnapshot current;
        bool requiresTranslation;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            DateTimeOffset now = _timeProvider.GetUtcNow();
            ProcessDueDeadlinesLocked(now, out _);

            bool sameLang = AreSameLanguage(update.Language, _targetLanguage);
            requiresTranslation = !sameLang && !string.IsNullOrWhiteSpace(update.Text);

            CaptionLayoutResult layout = _sourceLayouter.ApplyFinal(update.SegmentId, update.Text, update.Language);

            UpsertSegmentLocked(
                update.SegmentId,
                update.Text,
                string.Empty,
                update.Language,
                isFinal: true,
                sameLang,
                lastVisibleLineId: layout.TipLineId);

            if (!layout.TextChanged)
            {
                if (_isSameLanguageActive != sameLang)
                {
                    _isSameLanguageActive = sameLang;
                    current = PublishSnapshotLocked(CaptionTrackTransition.Updated, CaptionTrackTransition.None, 0, 0);
                    changedSnapshot = current;
                }
                else
                {
                    current = _currentSnapshot;
                }
            }
            else
            {
                _pendingSoftClear = false;
                _silencePillActive = false;
                _silencePillEndsAtUtc = null;
                _isSameLanguageActive = sameLang;

                ApplySourceLayoutResultLocked(layout, now, out CaptionTrackTransition transition, out int scrollDelta, out bool displayChanged);

                if (displayChanged)
                {
                    CaptionTrackTransition translationTransition = ClearStaleTranslationIfAllSourceSameLanguageLocked();
                    ResetExpiryLocked(now);
                    current = PublishSnapshotLocked(transition, translationTransition, scrollDelta, 0);
                    changedSnapshot = current;
                }
                else
                {
                    current = _currentSnapshot;
                }

                ArmTimerLocked(now);
            }
        }

        if (changedSnapshot is not null)
        {
            RaiseSnapshotChanged(changedSnapshot);
        }

        return new CaptionSourceUpdateResult(current, requiresTranslation);
    }

    /// <summary>
    /// Applies a partial or final translation update for <see cref="CaptionTranslationUpdate.SegmentId"/>.
    /// Translations whose source segment has scrolled away or expired are routed to history only.
    /// </summary>
    public CaptionTranslationResult UpdateTranslation(CaptionTranslationUpdate update)
    {
        CaptionPresentationSnapshot? changedSnapshot = null;
        CaptionPresentationSnapshot current;
        CaptionTranslationDisposition disposition;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            DateTimeOffset now = _timeProvider.GetUtcNow();
            ProcessDueDeadlinesLocked(now, out _);

            int index = FindSegmentIndexLocked(update.SegmentId);
            if (index < 0 || !IsSegmentCurrentlyVisibleLocked(ref _segments[index]))
            {
                return new CaptionTranslationResult(_currentSnapshot, CaptionTranslationDisposition.HistoryOnly);
            }

            ref TrackedSegment segment = ref _segments[index];
            if (segment.IsSameLanguageSkip || update.State == CaptionTranslationState.SkippedSameLanguage)
            {
                segment.TranslationState = CaptionTranslationState.SkippedSameLanguage;
                return new CaptionTranslationResult(_currentSnapshot, CaptionTranslationDisposition.SkippedSameLanguage);
            }

            if (update.State == CaptionTranslationState.Unavailable)
            {
                segment.TranslationState = CaptionTranslationState.Unavailable;
                return new CaptionTranslationResult(_currentSnapshot, CaptionTranslationDisposition.IgnoredEmpty);
            }

            if (string.IsNullOrWhiteSpace(update.Text))
            {
                return new CaptionTranslationResult(_currentSnapshot, CaptionTranslationDisposition.IgnoredEmpty);
            }

            if (segment.IsTranslationFinal
                && update.IsFinal
                && string.Equals(segment.TranslationText, update.Text, StringComparison.Ordinal))
            {
                return new CaptionTranslationResult(_currentSnapshot, CaptionTranslationDisposition.Displayed);
            }

            segment.TranslationText = update.Text;
            segment.IsTranslationFinal = update.IsFinal;
            segment.TranslationState = update.State;

            CaptionLayoutResult layout;
            if (update.SegmentId >= _highestTranslatedSegmentId)
            {
                _highestTranslatedSegmentId = update.SegmentId;
                layout = update.IsFinal
                    ? _translationLayouter.ApplyFinal(update.SegmentId, update.Text, _targetLanguage)
                    : _translationLayouter.ApplyPartial(update.SegmentId, string.Empty, update.Text, _targetLanguage);
            }
            else
            {
                // Out-of-order translation for an earlier still-visible segment: rebuild translation track in segment order.
                layout = RebuildTranslationTrackLocked(preserveVisibleTop: true);
            }

            disposition = CaptionTranslationDisposition.Displayed;
            if (!layout.TextChanged)
            {
                current = _currentSnapshot;
            }
            else
            {
                _pendingSoftClear = false;
                ApplyTranslationLayoutResultLocked(layout, now, out CaptionTrackTransition transition, out int scrollDelta, out bool displayChanged);

                if (displayChanged)
                {
                    ResetExpiryLocked(now);
                    current = PublishSnapshotLocked(CaptionTrackTransition.None, transition, 0, scrollDelta);
                    changedSnapshot = current;
                }
                else
                {
                    current = _currentSnapshot;
                }

                ArmTimerLocked(now);
            }
        }

        if (changedSnapshot is not null)
        {
            RaiseSnapshotChanged(changedSnapshot);
        }

        return new CaptionTranslationResult(current, disposition);
    }

    /// <summary>Switches display mode (Source / Translation / Dual) while preserving current caption text.</summary>
    public CaptionPresentationSnapshot SetMode(CaptionMode mode)
    {
        CaptionPresentationSnapshot? changedSnapshot = null;
        CaptionPresentationSnapshot current;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_mode == mode)
            {
                return _currentSnapshot;
            }

            _mode = mode;
            current = PublishSnapshotLocked(
                CaptionTrackTransition.ModeChanged,
                CaptionTrackTransition.ModeChanged,
                0,
                0);
            changedSnapshot = current;
        }

        if (changedSnapshot is not null)
        {
            RaiseSnapshotChanged(changedSnapshot);
        }

        return current;
    }

    /// <summary>Updates overlay cell width and re-layouts currently visible segments.</summary>
    public CaptionPresentationSnapshot SetCellsPerLine(int cellsPerLine)
    {
        if (cellsPerLine <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(cellsPerLine), cellsPerLine, "CellsPerLine must be positive.");
        }

        CaptionPresentationSnapshot? changedSnapshot = null;
        CaptionPresentationSnapshot current;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_cellsPerLine == cellsPerLine)
            {
                return _currentSnapshot;
            }

            _cellsPerLine = cellsPerLine;
            _sourceLayouter.SetCellsPerLine(cellsPerLine);
            _translationLayouter.SetCellsPerLine(cellsPerLine);

            if (HasAnyContent(_displayedSourceLines) || HasAnyContent(_displayedTranslationLines))
            {
                DateTimeOffset now = _timeProvider.GetUtcNow();
                RebuildBothTracksForResizeLocked(now);
                current = PublishSnapshotLocked(CaptionTrackTransition.Updated, CaptionTrackTransition.Updated, 0, 0);
                changedSnapshot = current;
                ArmTimerLocked(now);
            }
            else
            {
                current = _currentSnapshot;
            }
        }

        if (changedSnapshot is not null)
        {
            RaiseSnapshotChanged(changedSnapshot);
        }

        return current;
    }

    /// <summary>Updates target language used for same-language skip and translation character wrapping.</summary>
    public CaptionPresentationSnapshot SetTargetLanguage(string targetLanguage)
    {
        if (string.IsNullOrWhiteSpace(targetLanguage))
        {
            throw new ArgumentException("TargetLanguage must not be empty.", nameof(targetLanguage));
        }

        CaptionPresentationSnapshot? changedSnapshot = null;
        CaptionPresentationSnapshot current;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            string normalized = targetLanguage.Trim();
            if (string.Equals(_targetLanguage, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return _currentSnapshot;
            }

            _targetLanguage = normalized;
            if (_segmentCount > 0)
            {
                int newestIndex = (_segmentHead + _segmentCount - 1) % MaxTrackedSegments;
                _isSameLanguageActive = AreSameLanguage(_segments[newestIndex].SourceLanguage, _targetLanguage);
                _segments[newestIndex].IsSameLanguageSkip = _isSameLanguageActive;
            }

            current = PublishSnapshotLocked(CaptionTrackTransition.None, CaptionTrackTransition.None, 0, 0);
            changedSnapshot = current;
        }

        if (changedSnapshot is not null)
        {
            RaiseSnapshotChanged(changedSnapshot);
        }

        return current;
    }

    /// <summary>Updates overlay status (pill state and visibility) per SPEC §5.3.</summary>
    public CaptionPresentationSnapshot SetStatus(CaptionOverlayStatus status, string? reasonCode = null)
    {
        CaptionPresentationSnapshot? changedSnapshot = null;
        CaptionPresentationSnapshot current;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            DateTimeOffset now = _timeProvider.GetUtcNow();
            ProcessDueDeadlinesLocked(now, out _);

            if (_status == status && string.Equals(_statusReasonCode, reasonCode, StringComparison.Ordinal))
            {
                return _currentSnapshot;
            }

            _status = status;
            _statusReasonCode = reasonCode;

            if (status == CaptionOverlayStatus.Silence && !HasAnyDisplayedTextLocked())
            {
                if (_options.SilencePillDuration > TimeSpan.Zero)
                {
                    _silencePillActive = true;
                    _silencePillEndsAtUtc = now + _options.SilencePillDuration;
                }
                else
                {
                    _silencePillActive = false;
                    _silencePillEndsAtUtc = null;
                }
            }
            else
            {
                _silencePillActive = false;
                _silencePillEndsAtUtc = null;
            }

            current = PublishSnapshotLocked(CaptionTrackTransition.None, CaptionTrackTransition.None, 0, 0);
            changedSnapshot = current;
            ArmTimerLocked(now);
        }

        if (changedSnapshot is not null)
        {
            RaiseSnapshotChanged(changedSnapshot);
        }

        return current;
    }

    /// <summary>Requests clearing visible captions while respecting <see cref="CaptionPresenterOptions.MinDisplayDuration"/>.</summary>
    public CaptionPresentationSnapshot RequestClear()
    {
        CaptionPresentationSnapshot? changedSnapshot = null;
        CaptionPresentationSnapshot current;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!HasAnyDisplayedTextLocked())
            {
                return _currentSnapshot;
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            DateTimeOffset earliestClearAt = ComputeEarliestClearAllowedAtLocked(now);
            if (now >= earliestClearAt)
            {
                ClearTracksLocked(CaptionTrackTransition.Cleared, out current);
                changedSnapshot = current;
            }
            else
            {
                _pendingSoftClear = true;
                _softClearReadyAtUtc = earliestClearAt;
                current = _currentSnapshot;
            }

            ArmTimerLocked(now);
        }

        if (changedSnapshot is not null)
        {
            RaiseSnapshotChanged(changedSnapshot);
        }

        return current;
    }

    /// <summary>Immediately clears all visible captions and disarms caption timers.</summary>
    public CaptionPresentationSnapshot Reset()
    {
        CaptionPresentationSnapshot? changedSnapshot = null;
        CaptionPresentationSnapshot current;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            bool hadText = HasAnyDisplayedTextLocked() || _pendingSourceScroll || _pendingTranslationScroll || _pendingSoftClear;
            if (!hadText)
            {
                return _currentSnapshot;
            }

            ClearTracksLocked(CaptionTrackTransition.Cleared, out current);
            changedSnapshot = current;
            ArmTimerLocked(_timeProvider.GetUtcNow());
        }

        if (changedSnapshot is not null)
        {
            RaiseSnapshotChanged(changedSnapshot);
        }

        return current;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _timer.Dispose();
        _sourceLayouter.Dispose();
        _translationLayouter.Dispose();
    }

    private void OnTimerElapsed()
    {
        CaptionPresentationSnapshot? changedSnapshot = null;

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            ProcessDueDeadlinesLocked(now, out changedSnapshot);
            ArmTimerLocked(now);
        }

        if (changedSnapshot is not null)
        {
            RaiseSnapshotChanged(changedSnapshot);
        }
    }

    private void ProcessDueDeadlinesLocked(DateTimeOffset now, out CaptionPresentationSnapshot? changedSnapshot)
    {
        changedSnapshot = null;

        CaptionTrackTransition sourceTransition = CaptionTrackTransition.None;
        CaptionTrackTransition translationTransition = CaptionTrackTransition.None;
        int sourceScrollDelta = 0;
        int translationScrollDelta = 0;
        bool updated = false;

        if (_pendingSourceScroll && now >= _sourceScrollReadyAtUtc)
        {
            CommitSourceDisplayLocked(_sourceLayouter.CurrentLines, _sourceLayouter.VisibleTopLineId, now, out sourceScrollDelta);
            _pendingSourceScroll = false;
            sourceTransition = sourceScrollDelta > 0 ? CaptionTrackTransition.LineScrolled : CaptionTrackTransition.Updated;
            CaptionTrackTransition staleCleared = ClearStaleTranslationIfAllSourceSameLanguageLocked();
            if (staleCleared != CaptionTrackTransition.None)
            {
                translationTransition = staleCleared;
            }

            ResetExpiryLocked(now);
            updated = true;
        }

        if (_pendingTranslationScroll && now >= _translationScrollReadyAtUtc)
        {
            CommitTranslationDisplayLocked(_translationLayouter.CurrentLines, _translationLayouter.VisibleTopLineId, now, out translationScrollDelta);
            _pendingTranslationScroll = false;
            translationTransition = translationScrollDelta > 0 ? CaptionTrackTransition.LineScrolled : CaptionTrackTransition.Updated;
            ResetExpiryLocked(now);
            updated = true;
        }

        if (_pendingSoftClear && now >= _softClearReadyAtUtc)
        {
            ClearTracksLocked(CaptionTrackTransition.Cleared, out CaptionPresentationSnapshot cleared);
            changedSnapshot = cleared;
            return;
        }

        if (_expiresAtUtc.HasValue && now >= _expiresAtUtc.Value)
        {
            ClearTracksLocked(CaptionTrackTransition.Expired, out CaptionPresentationSnapshot expired);
            changedSnapshot = expired;
            return;
        }

        if (_silencePillActive && _silencePillEndsAtUtc.HasValue && now >= _silencePillEndsAtUtc.Value)
        {
            _silencePillActive = false;
            _silencePillEndsAtUtc = null;
            updated = true;
        }

        if (updated)
        {
            changedSnapshot = PublishSnapshotLocked(sourceTransition, translationTransition, sourceScrollDelta, translationScrollDelta);
        }
    }

    private void ApplySourceLayoutResultLocked(
        CaptionLayoutResult layout,
        DateTimeOffset now,
        out CaptionTrackTransition transition,
        out int scrollDelta,
        out bool displayChanged)
    {
        bool wouldScrollVisibleSlot0 = !IsEmptySlot(_displayedSourceLines, 0)
            && layout.VisibleTopLineId > _displayedSourceTopLineId;

        if (wouldScrollVisibleSlot0 && _options.MinDisplayDuration > TimeSpan.Zero)
        {
            DateTimeOffset readyAt = _sourceSlotShownAt[0] + _options.MinDisplayDuration;
            if (now < readyAt)
            {
                _pendingSourceScroll = true;
                _sourceScrollReadyAtUtc = readyAt;
                transition = CaptionTrackTransition.None;
                scrollDelta = 0;
                displayChanged = false;
                return;
            }
        }

        _pendingSourceScroll = false;
        CommitSourceDisplayLocked(layout.Lines, layout.VisibleTopLineId, now, out scrollDelta);
        transition = scrollDelta > 0 ? CaptionTrackTransition.LineScrolled : layout.Transition;
        displayChanged = true;
    }

    private void ApplyTranslationLayoutResultLocked(
        CaptionLayoutResult layout,
        DateTimeOffset now,
        out CaptionTrackTransition transition,
        out int scrollDelta,
        out bool displayChanged)
    {
        bool wouldScrollVisibleSlot0 = !IsEmptySlot(_displayedTranslationLines, 0)
            && layout.VisibleTopLineId > _displayedTranslationTopLineId;

        if (wouldScrollVisibleSlot0 && _options.MinDisplayDuration > TimeSpan.Zero)
        {
            DateTimeOffset readyAt = _translationSlotShownAt[0] + _options.MinDisplayDuration;
            if (now < readyAt)
            {
                _pendingTranslationScroll = true;
                _translationScrollReadyAtUtc = readyAt;
                transition = CaptionTrackTransition.None;
                scrollDelta = 0;
                displayChanged = false;
                return;
            }
        }

        _pendingTranslationScroll = false;
        CommitTranslationDisplayLocked(layout.Lines, layout.VisibleTopLineId, now, out scrollDelta);
        transition = scrollDelta > 0 ? CaptionTrackTransition.LineScrolled : layout.Transition;
        displayChanged = true;
    }

    private void CommitSourceDisplayLocked(
        ImmutableArray<CaptionLine> newLines,
        long newTopLineId,
        DateTimeOffset now,
        out int scrollDelta)
    {
        scrollDelta = !IsEmptySlot(_displayedSourceLines, 0) && newTopLineId > _displayedSourceTopLineId
            ? (int)Math.Min(int.MaxValue, newTopLineId - _displayedSourceTopLineId)
            : 0;

        UpdateSlotShownTimestamps(_displayedSourceLines, newLines, _sourceSlotShownAt, now);
        _displayedSourceLines = newLines;
        _displayedSourceTopLineId = newTopLineId;
    }

    private void CommitTranslationDisplayLocked(
        ImmutableArray<CaptionLine> newLines,
        long newTopLineId,
        DateTimeOffset now,
        out int scrollDelta)
    {
        scrollDelta = !IsEmptySlot(_displayedTranslationLines, 0) && newTopLineId > _displayedTranslationTopLineId
            ? (int)Math.Min(int.MaxValue, newTopLineId - _displayedTranslationTopLineId)
            : 0;

        UpdateSlotShownTimestamps(_displayedTranslationLines, newLines, _translationSlotShownAt, now);
        _displayedTranslationLines = newLines;
        _displayedTranslationTopLineId = newTopLineId;
    }

    private static void UpdateSlotShownTimestamps(
        ImmutableArray<CaptionLine> previous,
        ImmutableArray<CaptionLine> current,
        DateTimeOffset[] shownAt,
        DateTimeOffset now)
    {
        DateTimeOffset prevSlot0 = shownAt[0];
        DateTimeOffset prevSlot1 = shownAt.Length > 1 ? shownAt[1] : default;

        for (int i = 0; i < current.Length; i++)
        {
            CaptionLine line = current[i];
            if (line.IsEmpty)
            {
                shownAt[i] = default;
                continue;
            }

            if (previous.Length > 0 && !previous[0].IsEmpty && previous[0].LineId == line.LineId)
            {
                shownAt[i] = prevSlot0;
            }
            else if (previous.Length > 1 && !previous[1].IsEmpty && previous[1].LineId == line.LineId)
            {
                shownAt[i] = prevSlot1;
            }
            else
            {
                shownAt[i] = now;
            }
        }
    }

    private void ResetExpiryLocked(DateTimeOffset now)
    {
        int visibleChars = CountVisibleCharactersLocked();
        if (visibleChars == 0)
        {
            _expiresAtUtc = null;
            return;
        }

        TimeSpan duration = _options.ComputeExpiryDuration(visibleChars);
        _expiresAtUtc = now + duration;
    }

    private int CountVisibleCharactersLocked()
    {
        int sourceChars = CountTrackCharacters(_displayedSourceLines);
        int translationChars = CountTrackCharacters(_displayedTranslationLines);
        return _mode switch
        {
            CaptionMode.Source => sourceChars,
            CaptionMode.Translation => translationChars > 0 ? translationChars : sourceChars,
            _ => Math.Max(sourceChars, translationChars),
        };
    }

    private static int CountTrackCharacters(ImmutableArray<CaptionLine> lines)
    {
        int total = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            total += lines[i].Text.Length;
        }

        return total;
    }

    private DateTimeOffset ComputeEarliestClearAllowedAtLocked(DateTimeOffset now)
    {
        if (_options.MinDisplayDuration <= TimeSpan.Zero)
        {
            return now;
        }

        DateTimeOffset earliest = now;
        for (int i = 0; i < _displayedSourceLines.Length; i++)
        {
            if (!_displayedSourceLines[i].IsEmpty && _sourceSlotShownAt[i] != default)
            {
                DateTimeOffset candidate = _sourceSlotShownAt[i] + _options.MinDisplayDuration;
                if (candidate > earliest)
                {
                    earliest = candidate;
                }
            }
        }

        for (int i = 0; i < _displayedTranslationLines.Length; i++)
        {
            if (!_displayedTranslationLines[i].IsEmpty && _translationSlotShownAt[i] != default)
            {
                DateTimeOffset candidate = _translationSlotShownAt[i] + _options.MinDisplayDuration;
                if (candidate > earliest)
                {
                    earliest = candidate;
                }
            }
        }

        return earliest;
    }

    private void ClearTracksLocked(CaptionTrackTransition transition, out CaptionPresentationSnapshot snapshot)
    {
        _sourceLayouter.Clear();
        _translationLayouter.Clear();
        _displayedSourceLines = _sourceLayouter.CurrentLines;
        _displayedTranslationLines = _translationLayouter.CurrentLines;
        _displayedSourceTopLineId = _sourceLayouter.VisibleTopLineId;
        _displayedTranslationTopLineId = _translationLayouter.VisibleTopLineId;

        Array.Clear(_sourceSlotShownAt);
        Array.Clear(_translationSlotShownAt);

        _pendingSourceScroll = false;
        _pendingTranslationScroll = false;
        _pendingSoftClear = false;
        _expiresAtUtc = null;
        _isSameLanguageActive = false;
        _highestTranslatedSegmentId = 0;
        _segmentCount = 0;
        _segmentHead = 0;

        snapshot = PublishSnapshotLocked(transition, transition, 0, 0);
    }

    private CaptionLayoutResult RebuildTranslationTrackLocked(bool preserveVisibleTop)
    {
        _translationLayouter.ResetForRebuild(preserveVisibleTop);
        CaptionLayoutResult last = new(
            _translationLayouter.CurrentLines,
            CaptionTrackTransition.None,
            0,
            _translationLayouter.VisibleTopLineId,
            0,
            TextChanged: false);

        long maxTranslated = 0;
        for (int i = 0; i < _segmentCount; i++)
        {
            ref TrackedSegment seg = ref _segments[(_segmentHead + i) % MaxTrackedSegments];
            if (!IsSegmentCurrentlyVisibleLocked(ref seg)
                || seg.IsSameLanguageSkip
                || string.IsNullOrWhiteSpace(seg.TranslationText))
            {
                continue;
            }

            last = seg.IsTranslationFinal
                ? _translationLayouter.ApplyFinal(seg.SegmentId, seg.TranslationText, _targetLanguage)
                : _translationLayouter.ApplyPartial(seg.SegmentId, string.Empty, seg.TranslationText, _targetLanguage);

            if (seg.SegmentId > maxTranslated)
            {
                maxTranslated = seg.SegmentId;
            }
        }

        _highestTranslatedSegmentId = maxTranslated;
        return last;
    }

    private void RebuildBothTracksForResizeLocked(DateTimeOffset now)
    {
        long previousVisibleTop = _displayedSourceTopLineId;
        bool hadDisplayedSource = HasAnyContent(_displayedSourceLines);

        _sourceLayouter.ResetForRebuild(preserveVisibleTop: false);
        _translationLayouter.ResetForRebuild(preserveVisibleTop: false);

        for (int i = 0; i < _segmentCount; i++)
        {
            ref TrackedSegment seg = ref _segments[(_segmentHead + i) % MaxTrackedSegments];
            bool wasVisible = hadDisplayedSource
                && seg.LastVisibleLineId > 0
                && seg.LastVisibleLineId >= previousVisibleTop;

            if (!wasVisible)
            {
                seg.LastVisibleLineId = 0;
                continue;
            }

            if (seg.IsFinal)
            {
                CaptionLayoutResult src = _sourceLayouter.ApplyFinal(seg.SegmentId, seg.SourceCommittedText, seg.SourceLanguage);
                seg.LastVisibleLineId = src.TipLineId;
            }
            else
            {
                CaptionLayoutResult src = _sourceLayouter.ApplyPartial(seg.SegmentId, seg.SourceCommittedText, seg.SourceTailText, seg.SourceLanguage);
                seg.LastVisibleLineId = src.TipLineId;
            }

            if (!seg.IsSameLanguageSkip && !string.IsNullOrWhiteSpace(seg.TranslationText))
            {
                _ = seg.IsTranslationFinal
                    ? _translationLayouter.ApplyFinal(seg.SegmentId, seg.TranslationText, _targetLanguage)
                    : _translationLayouter.ApplyPartial(seg.SegmentId, string.Empty, seg.TranslationText, _targetLanguage);
            }
        }

        _pendingSourceScroll = false;
        _pendingTranslationScroll = false;
        CommitSourceDisplayLocked(_sourceLayouter.CurrentLines, _sourceLayouter.VisibleTopLineId, now, out _);
        CommitTranslationDisplayLocked(_translationLayouter.CurrentLines, _translationLayouter.VisibleTopLineId, now, out _);
    }

    private CaptionTrackTransition ClearStaleTranslationIfAllSourceSameLanguageLocked()
    {
        if (!_isSameLanguageActive || !HasAnyContent(_displayedTranslationLines))
        {
            return CaptionTrackTransition.None;
        }

        bool anyVisibleSegment = false;
        for (int i = 0; i < _segmentCount; i++)
        {
            ref TrackedSegment seg = ref _segments[(_segmentHead + i) % MaxTrackedSegments];
            if (!IsSegmentCurrentlyVisibleLocked(ref seg))
            {
                continue;
            }

            anyVisibleSegment = true;
            if (!seg.IsSameLanguageSkip)
            {
                return CaptionTrackTransition.None;
            }
        }

        if (!anyVisibleSegment)
        {
            return CaptionTrackTransition.None;
        }

        _translationLayouter.Clear();
        _displayedTranslationLines = _translationLayouter.CurrentLines;
        _displayedTranslationTopLineId = _translationLayouter.VisibleTopLineId;
        Array.Clear(_translationSlotShownAt);
        _pendingTranslationScroll = false;
        _highestTranslatedSegmentId = 0;
        return CaptionTrackTransition.Cleared;
    }

    private CaptionPresentationSnapshot PublishSnapshotLocked(
        CaptionTrackTransition sourceTransition,
        CaptionTrackTransition translationTransition,
        int sourceScrollDelta,
        int translationScrollDelta)
    {
        _sequenceNumber++;
        _currentSnapshot = BuildSnapshotLocked(
            sourceTransition,
            translationTransition,
            sourceScrollDelta,
            translationScrollDelta);
        return _currentSnapshot;
    }

    private CaptionPresentationSnapshot BuildSnapshotLocked(
        CaptionTrackTransition sourceTransition,
        CaptionTrackTransition translationTransition,
        int sourceScrollDelta,
        int translationScrollDelta)
    {
        ImmutableArray<CaptionLine> sourceLines;
        ImmutableArray<CaptionLine> translationLines;

        switch (_mode)
        {
            case CaptionMode.Source:
                sourceLines = _displayedSourceLines;
                translationLines = ImmutableArray<CaptionLine>.Empty;
                break;

            case CaptionMode.Translation:
                sourceLines = ImmutableArray<CaptionLine>.Empty;
                if (!HasAnyContent(_displayedTranslationLines)
                    && HasAnyContent(_displayedSourceLines)
                    && (_isSameLanguageActive || _status == CaptionOverlayStatus.TranslationUnavailable))
                {
                    translationLines = MarkAsSourceFallback(_displayedSourceLines);
                }
                else
                {
                    translationLines = _displayedTranslationLines;
                }

                break;

            default:
                sourceLines = _displayedSourceLines;
                translationLines = _displayedTranslationLines;
                break;
        }

        bool isOverlayVisible = _status != CaptionOverlayStatus.Hidden;
        CaptionPillState pill = ComputePillStateLocked();

        return new CaptionPresentationSnapshot(
            sourceLines,
            translationLines,
            _mode,
            pill,
            isOverlayVisible,
            _isSameLanguageActive,
            sourceTransition,
            translationTransition,
            sourceScrollDelta,
            translationScrollDelta,
            _sequenceNumber,
            _expiresAtUtc);
    }

    private CaptionPillState ComputePillStateLocked()
    {
        return _status switch
        {
            CaptionOverlayStatus.Hidden => CaptionPillState.Hidden,
            CaptionOverlayStatus.LoadingModel => new CaptionPillState(CaptionPillKind.LoadingModel, true),
            CaptionOverlayStatus.Paused => new CaptionPillState(CaptionPillKind.Paused, true),
            CaptionOverlayStatus.TranslationUnavailable => new CaptionPillState(CaptionPillKind.TranslationUnavailable, true, _statusReasonCode),
            CaptionOverlayStatus.Error => new CaptionPillState(CaptionPillKind.Error, true, _statusReasonCode),
            CaptionOverlayStatus.Silence when _silencePillActive && !HasAnyDisplayedTextLocked() =>
                new CaptionPillState(CaptionPillKind.Listening, true),
            _ => CaptionPillState.Hidden,
        };
    }

    private void ArmTimerLocked(DateTimeOffset now)
    {
        if (_disposed)
        {
            return;
        }

        DateTimeOffset? nextDeadline = null;
        if (_pendingSourceScroll)
        {
            nextDeadline = MinDeadline(nextDeadline, _sourceScrollReadyAtUtc);
        }

        if (_pendingTranslationScroll)
        {
            nextDeadline = MinDeadline(nextDeadline, _translationScrollReadyAtUtc);
        }

        if (_pendingSoftClear)
        {
            nextDeadline = MinDeadline(nextDeadline, _softClearReadyAtUtc);
        }

        if (_expiresAtUtc.HasValue)
        {
            nextDeadline = MinDeadline(nextDeadline, _expiresAtUtc.Value);
        }

        if (_silencePillActive && _silencePillEndsAtUtc.HasValue)
        {
            nextDeadline = MinDeadline(nextDeadline, _silencePillEndsAtUtc.Value);
        }

        if (!nextDeadline.HasValue)
        {
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return;
        }

        TimeSpan due = nextDeadline.Value - now;
        if (due < TimeSpan.Zero)
        {
            due = TimeSpan.Zero;
        }

        _timer.Change(due, Timeout.InfiniteTimeSpan);
    }

    private void UpsertSegmentLocked(
        long segmentId,
        string committedText,
        string tailText,
        string? language,
        bool isFinal,
        bool isSameLanguageSkip,
        long lastVisibleLineId)
    {
        int existingIndex = FindSegmentIndexLocked(segmentId);
        if (existingIndex >= 0)
        {
            ref TrackedSegment existing = ref _segments[existingIndex];
            existing.SourceCommittedText = committedText;
            existing.SourceTailText = tailText;
            existing.SourceLanguage = language;
            existing.IsFinal = isFinal;
            existing.IsSameLanguageSkip = isSameLanguageSkip;
            if (lastVisibleLineId > 0)
            {
                existing.LastVisibleLineId = lastVisibleLineId;
            }

            return;
        }

        int slot;
        if (_segmentCount < MaxTrackedSegments)
        {
            slot = (_segmentHead + _segmentCount) % MaxTrackedSegments;
            _segmentCount++;
        }
        else
        {
            slot = _segmentHead;
            _segmentHead = (_segmentHead + 1) % MaxTrackedSegments;
        }

        _segments[slot] = new TrackedSegment
        {
            SegmentId = segmentId,
            SourceCommittedText = committedText,
            SourceTailText = tailText,
            SourceLanguage = language,
            IsFinal = isFinal,
            IsSameLanguageSkip = isSameLanguageSkip,
            LastVisibleLineId = lastVisibleLineId,
            TranslationText = null,
            IsTranslationFinal = false,
            TranslationState = isSameLanguageSkip ? CaptionTranslationState.SkippedSameLanguage : CaptionTranslationState.Pending,
        };
    }

    private int FindSegmentIndexLocked(long segmentId)
    {
        for (int i = _segmentCount - 1; i >= 0; i--)
        {
            int slot = (_segmentHead + i) % MaxTrackedSegments;
            if (_segments[slot].SegmentId == segmentId)
            {
                return slot;
            }
        }

        return -1;
    }

    private bool IsSegmentCurrentlyVisibleLocked(ref TrackedSegment segment)
    {
        if (!HasAnyContent(_displayedSourceLines))
        {
            return false;
        }

        for (int i = 0; i < _displayedSourceLines.Length; i++)
        {
            if (!_displayedSourceLines[i].IsEmpty && _displayedSourceLines[i].SegmentId == segment.SegmentId)
            {
                return true;
            }
        }

        return segment.LastVisibleLineId > 0 && segment.LastVisibleLineId >= _displayedSourceTopLineId;
    }

    private bool HasAnyDisplayedTextLocked()
    {
        return HasAnyContent(_displayedSourceLines) || HasAnyContent(_displayedTranslationLines);
    }

    private void RaiseSnapshotChanged(CaptionPresentationSnapshot snapshot)
    {
        SnapshotChanged?.Invoke(this, snapshot);
    }

    private static DateTimeOffset MinDeadline(DateTimeOffset? current, DateTimeOffset candidate)
    {
        return !current.HasValue || candidate < current.Value ? candidate : current.Value;
    }

    private static bool IsEmptySlot(ImmutableArray<CaptionLine> lines, int index)
    {
        return index >= lines.Length || lines[index].IsEmpty;
    }

    private static bool HasAnyContent(ImmutableArray<CaptionLine> lines)
    {
        for (int i = 0; i < lines.Length; i++)
        {
            if (!lines[i].IsEmpty)
            {
                return true;
            }
        }

        return false;
    }

    private static ImmutableArray<CaptionLine> MarkAsSourceFallback(ImmutableArray<CaptionLine> sourceLines)
    {
        var copy = new CaptionLine[sourceLines.Length];
        for (int i = 0; i < sourceLines.Length; i++)
        {
            CaptionLine line = sourceLines[i];
            copy[i] = line.IsEmpty ? CaptionLine.Empty : line with { IsSourceFallback = true };
        }

        return ImmutableCollectionsMarshal.AsImmutableArray(copy);
    }

    private static ReadOnlySpan<char> ExtractPrimarySubtag(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return ReadOnlySpan<char>.Empty;
        }

        ReadOnlySpan<char> trimmed = language.AsSpan().Trim();
        int sepIndex = trimmed.IndexOfAny('-', '_');
        return sepIndex >= 0 ? trimmed[..sepIndex] : trimmed;
    }

    private struct TrackedSegment
    {
        public long SegmentId;
        public string SourceCommittedText;
        public string SourceTailText;
        public string? SourceLanguage;
        public bool IsFinal;
        public bool IsSameLanguageSkip;
        public long LastVisibleLineId;
        public string? TranslationText;
        public bool IsTranslationFinal;
        public CaptionTranslationState TranslationState;
    }
}
