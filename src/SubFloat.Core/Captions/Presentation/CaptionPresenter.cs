using System.Collections.Immutable;
using System.Runtime.InteropServices;
using SubFloat.Core.Settings;

namespace SubFloat.Core.Captions.Presentation;

/// <summary>
/// Stateful, thread-safe caption presenter coordinating source/translation layout, mode slot reservation,
/// 1.2 s minimum-display eviction hold, text-length expiry (<c>clamp(2.5 s, chars × 60 ms, 7 s)</c>),
/// same-language source-only skip, late-translation history-only routing, and overlay status pills.
/// </summary>
/// <remarks>
/// <para>
/// Late translations: in Source mode a translation counts as shown only while its source segment is visible. In Dual
/// and Translation mode the source line scrolls on with continuous speech long before a translation can arrive, so a
/// translation is shown when its segment is one of the last <see cref="RecentTranslationSegments"/> tracked segments
/// and it arrives within <see cref="CaptionPresenterOptions.MaxExpiryDuration"/> of the segment's last source update,
/// even if its source line already scrolled away or expired. The monotonic rule is per segment: a provisional
/// translation never replaces a final one of the same segment, and a final translation for a segment older than the
/// newest translated one is placed before that segment's provisional line when nothing else sits between them.
/// Older or out-of-order translations that cannot be placed go to history only.
/// </para>
/// <para>
/// Translation mode never leaves the overlay blank while speech plays: once the newest segment has been on the source
/// track for <see cref="CaptionPresenterOptions.SourceTailDelay"/> without any translation, its live source line is
/// shown on the translation track marked as a source fallback (dimmed), below the last translated line if there is
/// one (after that translation had its minimum display time on both lines). The first translation of that segment
/// replaces it in the next snapshot, with no empty snapshot between.
/// </para>
/// </remarks>
/// <remarks>
/// <para>
/// Memory bounds: tracks at most 32 recent segments in a fixed ring and delegates layout to two bounded
/// <see cref="CaptionLineLayouter"/> instances (2 visible lines, at most <c>max(8, ceil(512 / cellsPerLine) + 2)</c>
/// buffered lines per track; 15 lines at default width 42, hard cap 514 at width 1). Overflow above 512 cells drops
/// the oldest buffered lines to keep memory bounded.
/// </para>
/// <para>
/// Segment ID contract: segment IDs must increase for the lifetime of a <see cref="CaptionPresenter"/> instance
/// (including across <see cref="Reset"/> and expiry); IDs at or below the finalized/seen watermark are ignored as stale.
/// </para>
/// <para>
/// CPU / Timers: uses a single one-shot <see cref="ITimer"/> from the required <see cref="TimeProvider"/>,
/// disarmed whenever idle (0% idle CPU).
/// </para>
/// <para>
/// Event ordering contract: state transitions are serialised under an internal <see cref="Lock"/> and
/// <see cref="SnapshotChanged"/> is always raised outside the lock to prevent re-entrant deadlocks. Under
/// concurrent callers or timer races, subscribers can receive events out of <see cref="CaptionPresentationSnapshot.SequenceNumber"/>
/// order and MUST ignore any snapshot whose <see cref="CaptionPresentationSnapshot.SequenceNumber"/> is less than
/// or equal to the last applied sequence number.
/// </para>
/// </remarks>
public sealed class CaptionPresenter : IDisposable
{
    /// <summary>How many of the newest segments may still receive a translation after their source line moved on.</summary>
    public const int RecentTranslationSegments = 4;

    private const int MaxTrackedSegments = 32;

    private readonly Lock _gate = new();
    private readonly CaptionPresenterOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly CaptionTrack _source;
    private readonly CaptionTrack _translation;
    private readonly ITimer _timer;
    private readonly TrackedSegment[] _segments = new TrackedSegment[MaxTrackedSegments];

    private int _segmentCount;
    private int _segmentHead;
    private long _highestTranslatedSegmentId;

    private CaptionMode _mode;
    private int _cellsPerLine;
    private string _targetLanguage;
    private CaptionOverlayStatus _status = CaptionOverlayStatus.Listening;
    private string? _statusReasonCode;
    private bool _isSameLanguageActive;

    private DateTimeOffset _lastContentUpdatedAtUtc;
    private DateTimeOffset? _expiresAtUtc;
    private DateTimeOffset? _silencePillEndsAtUtc;
    private bool _silencePillActive;
    private DateTimeOffset? _armedDeadlineUtc;

    private long _sequenceNumber;
    private CaptionPresentationSnapshot _currentSnapshot;
    private bool _disposed;

    public CaptionPresenter(CaptionPresenterOptions? options, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);

        _options = options ?? new CaptionPresenterOptions();
        _options.Validate();

        _timeProvider = timeProvider;
        _mode = _options.Mode;
        _cellsPerLine = _options.CellsPerLine;
        _targetLanguage = string.IsNullOrWhiteSpace(_options.TargetLanguage) ? "vi" : _options.TargetLanguage.Trim();

        _source = new CaptionTrack(_cellsPerLine, _options.MeasureWidth, _options.MaxLineWidth);
        _translation = new CaptionTrack(_cellsPerLine, _options.MeasureWidth, _options.MaxLineWidth);
        _currentSnapshot = BuildSnapshotLocked(CaptionTrackTransition.None, CaptionTrackTransition.None, 0, 0);

        _timer = _timeProvider.CreateTimer(
            static state => ((CaptionPresenter)state!).OnTimerElapsed(),
            this,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// Raised outside internal locks whenever the immutable presentation snapshot changes.
    /// Subscribers MUST drop snapshots with <see cref="CaptionPresentationSnapshot.SequenceNumber"/>
    /// less than or equal to the last applied sequence number.
    /// </summary>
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

    /// <summary>Applies a streaming partial source hypothesis update.</summary>
    public CaptionSourceUpdateResult UpdatePartial(CaptionPartialUpdate update) =>
        ApplySourceUpdate(update.SegmentId, update.CommittedText, update.TailText, update.Language, isFinal: false, update.TailAttached);

    /// <summary>Applies a finalized source segment.</summary>
    public CaptionSourceUpdateResult ApplyFinal(CaptionFinalUpdate update) =>
        ApplySourceUpdate(update.SegmentId, update.Text, string.Empty, update.Language, isFinal: true, tailAttached: false);

    /// <summary>
    /// Applies a partial or final translation update for <see cref="CaptionTranslationUpdate.SegmentId"/>.
    /// Late translations for scrolled-away/expired segments, or out-of-order translations that would reflow
    /// already-placed translation lines, return <see cref="CaptionTranslationDisposition.HistoryOnly"/>.
    /// </summary>
    public CaptionTranslationResult UpdateTranslation(CaptionTranslationUpdate update) =>
        UpdateTranslation(update, replaceOlderProvisional: false);

    internal CaptionTranslationResult UpdateTranslation(CaptionTranslationUpdate update, bool replaceOlderProvisional)
    {
        CaptionPresentationSnapshot? changedSnapshot;
        CaptionPresentationSnapshot current;
        CaptionTranslationDisposition disposition;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            DateTimeOffset now = _timeProvider.GetUtcNow();
            ProcessDueDeadlinesLocked(now, out changedSnapshot);

            int index = FindSegmentIndexLocked(update.SegmentId);
            if (index < 0 || !IsTranslationStillShownLocked(ref _segments[index], now))
            {
                disposition = CaptionTranslationDisposition.HistoryOnly;
            }
            else if (_segments[index].IsSameLanguageSkip)
            {
                disposition = CaptionTranslationDisposition.SkippedSameLanguage;
            }
            else if (update.IsRefinement)
            {
                disposition = TryRefineTranslationLocked(index, update, now)
                    ? CaptionTranslationDisposition.Displayed : CaptionTranslationDisposition.HistoryOnly;
                if (disposition == CaptionTranslationDisposition.Displayed)
                {
                    changedSnapshot = PublishSnapshotLocked(CaptionTrackTransition.None, CaptionTrackTransition.Updated, 0, 0);
                }
            }
            else if (string.IsNullOrWhiteSpace(update.Text))
            {
                if (!update.IsFinal
                    && !_segments[index].IsTranslationFinal
                    && !string.IsNullOrWhiteSpace(_segments[index].TranslationText)
                    && update.SegmentId >= _highestTranslatedSegmentId
                    && _translation.Layouter.RetractProvisional(update.SegmentId))
                {
                    _segments[index].TranslationText = string.Empty;
                    _segments[index].TranslationLastLineId = 0;

                    _translation.SyncAfterRetraction(
                        now,
                        _options.MinDisplayDuration,
                        out CaptionTrackTransition transition,
                        out int scrollDelta,
                        out bool displayChanged);

                    if (displayChanged)
                    {
                        ResetExpiryLocked(now);
                        changedSnapshot = PublishSnapshotLocked(CaptionTrackTransition.None, transition, 0, scrollDelta);
                    }

                    disposition = displayChanged
                        ? CaptionTranslationDisposition.Displayed
                        : CaptionTranslationDisposition.IgnoredEmpty;
                }
                else
                {
                    disposition = CaptionTranslationDisposition.IgnoredEmpty;
                }
            }
            else if (_segments[index].IsTranslationFinal)
            {
                disposition = CaptionTranslationDisposition.HistoryOnly;
            }
            else if (update.SegmentId < _highestTranslatedSegmentId)
            {
                disposition = CaptionTranslationDisposition.HistoryOnly;
                if (update.IsFinal && TryPlaceBeforeProvisionalLocked(index, update, now, out CaptionPresentationSnapshot? placed))
                {
                    disposition = CaptionTranslationDisposition.Displayed;
                    changedSnapshot = placed ?? changedSnapshot;
                }
            }
            else
            {
                if (replaceOlderProvisional && update.SegmentId > _highestTranslatedSegmentId &&
                    _translation.Layouter.RetractProvisional(_highestTranslatedSegmentId))
                {
                    int prior = FindSegmentIndexLocked(_highestTranslatedSegmentId);
                    if (prior >= 0)
                    {
                        _segments[prior].TranslationText = string.Empty;
                        _segments[prior].TranslationLastLineId = 0;
                    }

                    // Refresh the track privately. Only the replacement snapshot is published.
                    _translation.SyncAfterRetraction(now, _options.MinDisplayDuration, out _, out _, out _);
                }

                CaptionLineLayouter.FinalPosition start = _translation.Layouter.CheckpointTip;
                bool layoutChanged = _translation.Layouter.Apply(
                    update.SegmentId,
                    update.IsFinal ? update.Text : string.Empty,
                    update.IsFinal ? string.Empty : update.Text,
                    _targetLanguage,
                    update.IsFinal,
                    out long lastLineId);

                if (layoutChanged)
                {
                    _segments[index].TranslationText = update.Text;
                    _segments[index].IsTranslationFinal = update.IsFinal;
                    _segments[index].TranslationLastLineId = lastLineId;
                    _segments[index].TranslationStart = start;
                    _highestTranslatedSegmentId = update.SegmentId;

                    // A ready live translation advances the overlay even when the source track is holding a line.
                    TimeSpan hold = replaceOlderProvisional && _mode == CaptionMode.Dual
                        ? TimeSpan.Zero : _options.MinDisplayDuration;
                    _translation.SyncDisplay(now, hold, out CaptionTrackTransition transition, out int scrollDelta, out bool displayChanged);
                    if (displayChanged)
                    {
                        ResetExpiryLocked(now);
                        changedSnapshot = PublishSnapshotLocked(CaptionTrackTransition.None, transition, 0, scrollDelta);
                    }

                    disposition = displayChanged || _translation.HasPendingScroll
                        ? CaptionTranslationDisposition.Displayed
                        : CaptionTranslationDisposition.HistoryOnly;
                }
                else
                {
                    disposition = CaptionTranslationDisposition.HistoryOnly;
                }
            }

            current = _currentSnapshot;
            ArmTimerLocked(now);
        }

        if (changedSnapshot is not null)
        {
            SnapshotChanged?.Invoke(this, changedSnapshot);
        }

        return new CaptionTranslationResult(current, disposition);
    }

    /// <summary>Switches display mode (Source / Translation / Dual) while preserving current caption text.</summary>
    public CaptionPresentationSnapshot SetMode(CaptionMode mode) =>
        Mutate(now =>
        {
            if (_mode == mode)
            {
                return null;
            }

            _mode = mode;
            RecomputeExpiryForModeSwitchLocked(now);
            return PublishSnapshotLocked(CaptionTrackTransition.ModeChanged, CaptionTrackTransition.ModeChanged, 0, 0);
        });

    /// <summary>
    /// Updates the optional glyph-advance width measurer for both tracks (null restores cell-width fallback)
    /// and reflows currently displayed segments so weight or font changes never clip against the slot width.
    /// </summary>
    public CaptionPresentationSnapshot SetLineWidthMeasurer(CaptionTextWidthMeasurer? measureWidth, double maxLineWidth) =>
        Mutate(now =>
        {
            _source.Layouter.SetWidthMeasurer(measureWidth, maxLineWidth);
            _translation.Layouter.SetWidthMeasurer(measureWidth, maxLineWidth);

            if (!HasAnyDisplayedTextLocked())
            {
                return null;
            }

            RebuildBothTracksForResizeLocked(now);
            ResetExpiryLocked(now);
            return PublishSnapshotLocked(CaptionTrackTransition.Updated, CaptionTrackTransition.Updated, 0, 0);
        });

    /// <summary>Updates overlay cell width and re-layouts currently visible segments.</summary>
    public CaptionPresentationSnapshot SetCellsPerLine(int cellsPerLine)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cellsPerLine);
        return Mutate(now =>
        {
            if (_cellsPerLine == cellsPerLine)
            {
                return null;
            }

            _cellsPerLine = cellsPerLine;
            _source.Layouter.SetCellsPerLine(cellsPerLine);
            _translation.Layouter.SetCellsPerLine(cellsPerLine);

            if (!HasAnyDisplayedTextLocked())
            {
                return null;
            }

            RebuildBothTracksForResizeLocked(now);
            ResetExpiryLocked(now);
            return PublishSnapshotLocked(CaptionTrackTransition.Updated, CaptionTrackTransition.Updated, 0, 0);
        });
    }

    /// <summary>Updates target language used for same-language skip and translation character wrapping.</summary>
    public CaptionPresentationSnapshot SetTargetLanguage(string targetLanguage)
    {
        if (string.IsNullOrWhiteSpace(targetLanguage))
        {
            throw new ArgumentException("TargetLanguage must not be empty.", nameof(targetLanguage));
        }

        string normalized = targetLanguage.Trim();
        return Mutate(_ =>
        {
            if (string.Equals(_targetLanguage, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            _targetLanguage = normalized;
            if (_segmentCount > 0)
            {
                int newest = (_segmentHead + _segmentCount - 1) % MaxTrackedSegments;
                _isSameLanguageActive = AreSameLanguage(_segments[newest].SourceLanguage, _targetLanguage);
                _segments[newest].IsSameLanguageSkip = _isSameLanguageActive;
            }

            return PublishSnapshotLocked(CaptionTrackTransition.None, CaptionTrackTransition.None, 0, 0);
        });
    }

    /// <summary>Updates overlay status (pill state and visibility) per SPEC §5.3.</summary>
    public CaptionPresentationSnapshot SetStatus(CaptionOverlayStatus status, string? reasonCode = null) =>
        Mutate(now =>
        {
            if (_status == status && string.Equals(_statusReasonCode, reasonCode, StringComparison.Ordinal))
            {
                return null;
            }

            _status = status;
            _statusReasonCode = reasonCode;

            bool showSilencePill = status == CaptionOverlayStatus.Silence
                && !HasAnyDisplayedTextLocked()
                && _options.SilencePillDuration > TimeSpan.Zero;
            _silencePillActive = showSilencePill;
            _silencePillEndsAtUtc = showSilencePill ? now + _options.SilencePillDuration : null;

            return PublishSnapshotLocked(CaptionTrackTransition.None, CaptionTrackTransition.None, 0, 0);
        });

    /// <summary>
    /// Immediately clears all visible captions and disarms caption timers.
    /// Does not reset the monotonic segment-ID watermark; segment IDs must continue increasing for the presenter's lifetime.
    /// </summary>
    public CaptionPresentationSnapshot Reset() =>
        Mutate(_ =>
        {
            if (!HasAnyDisplayedTextLocked() && !_source.HasPendingScroll && !_translation.HasPendingScroll)
            {
                return null;
            }

            ClearTracksLocked(CaptionTrackTransition.Cleared, out CaptionPresentationSnapshot cleared);
            return cleared;
        });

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
        _source.Dispose();
        _translation.Dispose();
    }

    private CaptionPresentationSnapshot Mutate(Func<DateTimeOffset, CaptionPresentationSnapshot?> action)
    {
        CaptionPresentationSnapshot? changedSnapshot;
        CaptionPresentationSnapshot current;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            DateTimeOffset now = _timeProvider.GetUtcNow();
            ProcessDueDeadlinesLocked(now, out changedSnapshot);

            CaptionPresentationSnapshot? published = action(now);
            if (published is not null)
            {
                changedSnapshot = published;
            }

            current = _currentSnapshot;
            ArmTimerLocked(now);
        }

        if (changedSnapshot is not null)
        {
            SnapshotChanged?.Invoke(this, changedSnapshot);
        }

        return current;
    }

    private CaptionSourceUpdateResult ApplySourceUpdate(
        long segmentId,
        string committedText,
        string tailText,
        string? language,
        bool isFinal,
        bool tailAttached)
    {
        CaptionPresentationSnapshot? changedSnapshot;
        CaptionPresentationSnapshot current;
        bool requiresTranslation;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            DateTimeOffset now = _timeProvider.GetUtcNow();
            ProcessDueDeadlinesLocked(now, out changedSnapshot);

            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(segmentId);
            if (_source.Layouter.IsStaleSegment(segmentId))
            {
                requiresTranslation = false;
            }
            else
            {
                bool sameLang = AreSameLanguage(language, _targetLanguage);
                bool hasText = !string.IsNullOrWhiteSpace(committedText)
                    || (!isFinal && !string.IsNullOrWhiteSpace(tailText));
                requiresTranslation = !sameLang && hasText;

                bool layoutChanged = _source.Layouter.Apply(segmentId, committedText, tailText, language, isFinal, out long lastLineId, tailAttached);

                if (!layoutChanged)
                {
                    if (isFinal && hasText && _isSameLanguageActive != sameLang)
                    {
                        _isSameLanguageActive = sameLang;
                        changedSnapshot = PublishSnapshotLocked(CaptionTrackTransition.Updated, CaptionTrackTransition.None, 0, 0);
                    }
                }
                else
                {
                    UpsertSegmentLocked(segmentId, committedText, tailText, language, isFinal, tailAttached, sameLang, lastLineId, now);
                    _silencePillActive = false;
                    _silencePillEndsAtUtc = null;
                    _isSameLanguageActive = sameLang;

                    _source.SyncDisplay(now, _options.MinDisplayDuration, out CaptionTrackTransition transition, out int scrollDelta, out bool displayChanged);
                    if (displayChanged)
                    {
                        CaptionTrackTransition translationTransition = ClearStaleTranslationIfAllSourceSameLanguageLocked();
                        ResetExpiryLocked(now);
                        changedSnapshot = PublishSnapshotLocked(transition, translationTransition, scrollDelta, 0);
                    }
                }
            }

            current = _currentSnapshot;
            ArmTimerLocked(now);
        }

        if (changedSnapshot is not null)
        {
            SnapshotChanged?.Invoke(this, changedSnapshot);
        }

        return new CaptionSourceUpdateResult(current, requiresTranslation);
    }

    private void OnTimerElapsed()
    {
        CaptionPresentationSnapshot? changedSnapshot;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _armedDeadlineUtc = null;
            DateTimeOffset now = _timeProvider.GetUtcNow();
            ProcessDueDeadlinesLocked(now, out changedSnapshot);
            ArmTimerLocked(now);
        }

        if (changedSnapshot is not null)
        {
            SnapshotChanged?.Invoke(this, changedSnapshot);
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

        if (_source.HasPendingScroll && now >= _source.ScrollReadyAtUtc)
        {
            _source.SyncDisplay(now, _options.MinDisplayDuration, out sourceTransition, out sourceScrollDelta, out bool srcChanged);
            if (srcChanged)
            {
                CaptionTrackTransition staleCleared = ClearStaleTranslationIfAllSourceSameLanguageLocked();
                if (staleCleared != CaptionTrackTransition.None)
                {
                    translationTransition = staleCleared;
                }

                ResetExpiryLocked(now);
                updated = true;
            }
        }

        if (_translation.HasPendingScroll && now >= _translation.ScrollReadyAtUtc)
        {
            _translation.SyncDisplay(now, _options.MinDisplayDuration, out CaptionTrackTransition trTransition, out translationScrollDelta, out bool trChanged);
            if (trChanged)
            {
                translationTransition = trTransition;
                ResetExpiryLocked(now);
                updated = true;
            }
        }

        if (_expiresAtUtc.HasValue && now >= _expiresAtUtc.Value)
        {
            // Expiry keeps the bounded segment ring: in Translation mode a translation may still arrive for it.
            ClearTracksLocked(CaptionTrackTransition.Expired, out changedSnapshot, keepSegments: true);
            return;
        }

        if (_silencePillActive && _silencePillEndsAtUtc.HasValue && now >= _silencePillEndsAtUtc.Value)
        {
            _silencePillActive = false;
            _silencePillEndsAtUtc = null;
            updated = true;
        }

        if (LiveTailDeadlineLocked() is { } tailDue && now >= tailDue && !HasSourceFallback(_currentSnapshot.TranslationLines))
        {
            // The newest segment has waited long enough for its translation: show its live source tail.
            updated = true;
        }

        if (updated)
        {
            changedSnapshot = PublishSnapshotLocked(sourceTransition, translationTransition, sourceScrollDelta, translationScrollDelta);
        }
    }

    private void RebuildBothTracksForResizeLocked(DateTimeOffset now)
    {
        long prevSourceTop = _source.TopLineId;
        long srcSeg0 = _source.DisplayedLines[0].SegmentId;
        long srcSeg1 = _source.DisplayedLines[1].SegmentId;
        bool hadDisplayedSource = HasAnyContent(_source.DisplayedLines);
        int srcPendingChars = _source.CountTrailingPendingChars();
        DateTimeOffset srcPreservedShownAt = _source.GetLatestShownAt();

        long prevTransTop = _translation.TopLineId;
        long trSeg0 = _translation.DisplayedLines[0].SegmentId;
        long trSeg1 = _translation.DisplayedLines[1].SegmentId;
        bool hadDisplayedTranslation = HasAnyContent(_translation.DisplayedLines);
        int trPendingChars = _translation.CountTrailingPendingChars();
        DateTimeOffset trPreservedShownAt = _translation.GetLatestShownAt();

        long srcHighest = _source.Layouter.HighestSegmentIdSeen;
        long srcFinalized = _source.Layouter.LastFinalizedSegmentId;
        long trHighest = _translation.Layouter.HighestSegmentIdSeen;
        long trFinalized = _translation.Layouter.LastFinalizedSegmentId;
        long savedHighestTranslated = _highestTranslatedSegmentId;

        _source.Reset(trimOversized: false, resetWatermark: true);
        _translation.Reset(trimOversized: false, resetWatermark: true);
        _highestTranslatedSegmentId = 0;

        for (int i = 0; i < _segmentCount; i++)
        {
            ref TrackedSegment seg = ref _segments[(_segmentHead + i) % MaxTrackedSegments];
            bool srcVisible = hadDisplayedSource
                && (seg.SegmentId == srcSeg0
                    || seg.SegmentId == srcSeg1
                    || (seg.LastVisibleLineId >= prevSourceTop && seg.LastVisibleLineId > 0));
            if (srcVisible)
            {
                _source.Layouter.Apply(
                    seg.SegmentId,
                    seg.SourceCommittedText,
                    seg.IsFinal ? string.Empty : seg.SourceTailText,
                    seg.SourceLanguage,
                    seg.IsFinal,
                    out long srcLastLine,
                    !seg.IsFinal && seg.SourceTailAttached);
                seg.LastVisibleLineId = srcLastLine;
            }
            else
            {
                seg.LastVisibleLineId = 0;
            }

            bool trVisible = hadDisplayedTranslation
                && !seg.IsSameLanguageSkip
                && !string.IsNullOrWhiteSpace(seg.TranslationText)
                && (seg.SegmentId == trSeg0
                    || seg.SegmentId == trSeg1
                    || (seg.TranslationLastLineId >= prevTransTop && seg.TranslationLastLineId > 0));
            if (trVisible)
            {
                seg.TranslationStart = _translation.Layouter.CheckpointTip;
                _translation.Layouter.Apply(
                    seg.SegmentId,
                    seg.IsTranslationFinal ? seg.TranslationText : string.Empty,
                    seg.IsTranslationFinal ? string.Empty : seg.TranslationText,
                    _targetLanguage,
                    seg.IsTranslationFinal,
                    out long trLastLine);
                seg.TranslationLastLineId = trLastLine;
                _highestTranslatedSegmentId = Math.Max(_highestTranslatedSegmentId, seg.SegmentId);
            }
            else
            {
                seg.TranslationLastLineId = 0;
            }
        }

        _source.Layouter.RestoreWatermark(srcHighest, srcFinalized);
        _translation.Layouter.RestoreWatermark(trHighest, trFinalized);
        _highestTranslatedSegmentId = Math.Max(_highestTranslatedSegmentId, savedHighestTranslated);

        _source.SyncAfterResize(now, _options.MinDisplayDuration, srcPendingChars, srcPreservedShownAt);
        _translation.SyncAfterResize(now, _options.MinDisplayDuration, trPendingChars, trPreservedShownAt);
    }

    private CaptionTrackTransition ClearStaleTranslationIfAllSourceSameLanguageLocked()
    {
        if (!_isSameLanguageActive || !HasAnyContent(_translation.DisplayedLines))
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

        _translation.Reset(trimOversized: true);
        return CaptionTrackTransition.Cleared;
    }

    private void ClearTracksLocked(CaptionTrackTransition transition, out CaptionPresentationSnapshot snapshot, bool keepSegments = false)
    {
        _source.Reset(trimOversized: true);
        _translation.Reset(trimOversized: true);
        _expiresAtUtc = null;
        _isSameLanguageActive = false;
        if (keepSegments)
        {
            for (int i = 0; i < _segmentCount; i++)
            {
                ref TrackedSegment seg = ref _segments[(_segmentHead + i) % MaxTrackedSegments];
                seg.LastVisibleLineId = 0;
                seg.TranslationLastLineId = 0;
            }
        }
        else
        {
            _segmentCount = 0;
            _segmentHead = 0;
        }

        snapshot = PublishSnapshotLocked(transition, transition, 0, 0);
    }

    private void ResetExpiryLocked(DateTimeOffset now)
    {
        int visibleChars = CountVisibleCharactersLocked();
        if (visibleChars == 0)
        {
            _expiresAtUtc = null;
            return;
        }

        _lastContentUpdatedAtUtc = now;
        _expiresAtUtc = now + _options.ComputeExpiryDuration(visibleChars);
    }

    private void RecomputeExpiryForModeSwitchLocked(DateTimeOffset now)
    {
        if (!_expiresAtUtc.HasValue)
        {
            return;
        }

        int visibleChars = CountVisibleCharactersLocked();
        if (visibleChars == 0)
        {
            return;
        }

        DateTimeOffset derived = _lastContentUpdatedAtUtc + _options.ComputeExpiryDuration(visibleChars);
        _expiresAtUtc = derived < now ? now + _options.MinDisplayDuration : derived;
    }

    private int CountVisibleCharactersLocked()
    {
        int sourceChars = _source.DisplayedLines[0].Text.Length + _source.DisplayedLines[1].Text.Length;
        int translationChars = _translation.DisplayedLines[0].Text.Length + _translation.DisplayedLines[1].Text.Length;
        return _mode switch
        {
            CaptionMode.Source => sourceChars,
            CaptionMode.Translation => translationChars > 0 ? translationChars : sourceChars,
            _ => Math.Max(sourceChars, translationChars),
        };
    }

    private CaptionPresentationSnapshot PublishSnapshotLocked(
        CaptionTrackTransition sourceTransition,
        CaptionTrackTransition translationTransition,
        int sourceScrollDelta,
        int translationScrollDelta)
    {
        _sequenceNumber++;
        _currentSnapshot = BuildSnapshotLocked(sourceTransition, translationTransition, sourceScrollDelta, translationScrollDelta);
        return _currentSnapshot;
    }

    private CaptionPresentationSnapshot BuildSnapshotLocked(
        CaptionTrackTransition sourceTransition,
        CaptionTrackTransition translationTransition,
        int sourceScrollDelta,
        int translationScrollDelta)
    {
        ImmutableArray<CaptionLine> sourceLines = _mode == CaptionMode.Translation
            ? ImmutableArray<CaptionLine>.Empty
            : _source.DisplayedLines;

        ImmutableArray<CaptionLine> translationLines = _mode switch
        {
            CaptionMode.Source => ImmutableArray<CaptionLine>.Empty,
            CaptionMode.Translation => TranslationModeLinesLocked(),
            _ => _translation.DisplayedLines,
        };

        CaptionPillState pill = _status switch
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

        return new CaptionPresentationSnapshot(
            sourceLines,
            translationLines,
            _mode,
            pill,
            IsOverlayVisible: _status != CaptionOverlayStatus.Hidden,
            _isSameLanguageActive,
            sourceTransition,
            translationTransition,
            sourceScrollDelta,
            translationScrollDelta,
            _sequenceNumber,
            _expiresAtUtc);
    }

    /// <summary>
    /// What Translation mode shows: the translation track, or the source as a marked fallback when translation is
    /// unavailable or the same language, or (once the newest segment waited <see cref="CaptionPresenterOptions.SourceTailDelay"/>
    /// without a translation) the live source tail below the last translated line.
    /// </summary>
    private ImmutableArray<CaptionLine> TranslationModeLinesLocked()
    {
        ImmutableArray<CaptionLine> translation = _translation.DisplayedLines;
        ImmutableArray<CaptionLine> source = _source.DisplayedLines;
        if (!HasAnyContent(source))
        {
            return translation;
        }

        bool hasTranslation = HasAnyContent(translation);
        if (!hasTranslation && (_isSameLanguageActive || _status == CaptionOverlayStatus.TranslationUnavailable))
        {
            return MarkAsSourceFallback(source);
        }

        if (LiveTailDeadlineLocked() is not { } due || _timeProvider.GetUtcNow() < due)
        {
            return translation;
        }

        if (!hasTranslation)
        {
            return MarkAsSourceFallback(source);
        }

        CaptionLine lastTranslated = translation[1].IsEmpty ? translation[0] : translation[1];
        CaptionLine tail = source[1].IsEmpty ? source[0] : source[1];
        return ImmutableCollectionsMarshal.AsImmutableArray([lastTranslated, tail with { IsSourceFallback = true }]);
    }

    /// <summary>
    /// When the newest segment's live source tail is due on the translation track (Translation mode, a source line of
    /// a segment that needs translation and has none yet), or <see langword="null"/>.
    /// </summary>
    private DateTimeOffset? LiveTailDeadlineLocked()
    {
        if (_mode != CaptionMode.Translation || _segmentCount == 0)
        {
            return null;
        }

        ref TrackedSegment newest = ref _segments[(_segmentHead + _segmentCount - 1) % MaxTrackedSegments];
        if (newest.IsSameLanguageSkip || !string.IsNullOrWhiteSpace(newest.TranslationText) ||
            !IsSegmentCurrentlyVisibleLocked(ref newest))
        {
            return null;
        }

        DateTimeOffset due = newest.FirstSourceAtUtc + _options.SourceTailDelay;
        if (HasAnyContent(_translation.DisplayedLines))
        {
            // A translation that just arrived keeps both lines for its minimum display time first.
            DateTimeOffset settled = _translation.GetLatestShownAt() + _options.MinDisplayDuration;
            if (settled > due)
            {
                due = settled;
            }
        }

        return due;
    }

    private void ArmTimerLocked(DateTimeOffset now)
    {
        if (_disposed)
        {
            return;
        }

        DateTimeOffset? nextDeadline = null;
        if (LiveTailDeadlineLocked() is { } tailDue && tailDue > now)
        {
            nextDeadline = tailDue;
        }

        if (_source.HasPendingScroll)
        {
            nextDeadline = MinDeadline(nextDeadline, _source.ScrollReadyAtUtc);
        }

        if (_translation.HasPendingScroll)
        {
            nextDeadline = MinDeadline(nextDeadline, _translation.ScrollReadyAtUtc);
        }

        if (_expiresAtUtc.HasValue)
        {
            nextDeadline = MinDeadline(nextDeadline, _expiresAtUtc.Value);
        }

        if (_silencePillActive && _silencePillEndsAtUtc.HasValue)
        {
            nextDeadline = MinDeadline(nextDeadline, _silencePillEndsAtUtc.Value);
        }

        if (nextDeadline == _armedDeadlineUtc)
        {
            return;
        }

        _armedDeadlineUtc = nextDeadline;
        if (!nextDeadline.HasValue)
        {
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return;
        }

        TimeSpan due = nextDeadline.Value - now;
        _timer.Change(due < TimeSpan.Zero ? TimeSpan.Zero : due, Timeout.InfiniteTimeSpan);
    }

    private void UpsertSegmentLocked(
        long segmentId,
        string committedText,
        string tailText,
        string? language,
        bool isFinal,
        bool tailAttached,
        bool isSameLanguageSkip,
        long lastVisibleLineId,
        DateTimeOffset now)
    {
        int existingIndex = FindSegmentIndexLocked(segmentId);
        if (existingIndex >= 0)
        {
            ref TrackedSegment existing = ref _segments[existingIndex];
            existing.SourceUpdatedAtUtc = now;
            existing.SourceCommittedText = committedText;
            existing.SourceTailText = tailText;
            existing.SourceLanguage = language;
            existing.IsFinal = isFinal;
            existing.SourceTailAttached = !isFinal && tailAttached;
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
            SourceTailAttached = !isFinal && tailAttached,
            IsSameLanguageSkip = isSameLanguageSkip,
            LastVisibleLineId = lastVisibleLineId,
            SourceUpdatedAtUtc = now,
            FirstSourceAtUtc = now,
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

    /// <summary>
    /// Whether a translation for <paramref name="segment"/> may still change the overlay. Source mode follows the
    /// visible source line; Dual and Translation mode accept the last <see cref="RecentTranslationSegments"/> segments
    /// within the longest expiry of their last source update, wherever their source line is.
    /// </summary>
    private bool IsTranslationStillShownLocked(ref TrackedSegment segment, DateTimeOffset now) =>
        _mode == CaptionMode.Source
            ? IsSegmentCurrentlyVisibleLocked(ref segment)
            : (now - segment.SourceUpdatedAtUtc <= _options.MaxExpiryDuration && IsRecentSegmentLocked(segment.SegmentId))
                || IsSegmentCurrentlyVisibleLocked(ref segment);

    /// <summary>Whether <paramref name="segmentId"/> is one of the newest <see cref="RecentTranslationSegments"/> tracked.</summary>
    private bool IsRecentSegmentLocked(long segmentId)
    {
        int recent = Math.Min(_segmentCount, RecentTranslationSegments);
        for (int i = _segmentCount - recent; i < _segmentCount; i++)
        {
            if (_segments[(_segmentHead + i) % MaxTrackedSegments].SegmentId == segmentId)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSegmentVisible(long segmentId, ImmutableArray<CaptionLine> lines) =>
        (!lines[0].IsEmpty && lines[0].SegmentId == segmentId) ||
        (!lines[1].IsEmpty && lines[1].SegmentId == segmentId);

    private bool TryRefineTranslationLocked(int index, CaptionTranslationUpdate update, DateTimeOffset now)
    {
        ref TrackedSegment anchor = ref _segments[index];
        if (!update.IsFinal || !anchor.IsTranslationFinal || anchor.IsRefined ||
            string.IsNullOrWhiteSpace(update.Text) || !IsSegmentVisible(anchor.SegmentId, _translation.DisplayedLines))
        {
            return false;
        }

        long firstSegmentId = update.RefinementStartSegmentId ?? update.SegmentId;
        CaptionLineLayouter.FinalPosition start = anchor.TranslationStart;
        for (int offset = 0; offset < _segmentCount; offset++)
        {
            ref TrackedSegment segment = ref _segments[(_segmentHead + offset) % MaxTrackedSegments];
            if (segment.SegmentId >= firstSegmentId && segment.SegmentId < anchor.SegmentId &&
                segment.IsTranslationFinal && !string.IsNullOrEmpty(segment.TranslationText))
            {
                start = segment.TranslationStart;
                break;
            }
        }

        if (!_translation.Layouter.TryReplaceFinalSegmentInPlace(anchor.SegmentId, start, update.Text, _targetLanguage))
        {
            return false;
        }

        // Absorbed segments stay finalized so a late result cannot restore their old text.
        for (int offset = 0; offset < _segmentCount; offset++)
        {
            ref TrackedSegment segment = ref _segments[(_segmentHead + offset) % MaxTrackedSegments];
            if (segment.SegmentId >= firstSegmentId && segment.SegmentId < anchor.SegmentId)
            {
                segment.TranslationText = string.Empty;
                segment.TranslationLastLineId = 0;
            }
        }

        anchor.TranslationText = update.Text;
        anchor.TranslationStart = start;
        anchor.IsRefined = true;
        _translation.RefreshDisplayedText();
        ResetExpiryLocked(now);
        return true;
    }

    /// <summary>
    /// Places a final translation of an older segment before the newest segment's provisional translation, when the
    /// older segment has no translation line yet and the provisional one is the only line after the last final.
    /// </summary>
    private bool TryPlaceBeforeProvisionalLocked(
        int index, CaptionTranslationUpdate update, DateTimeOffset now, out CaptionPresentationSnapshot? changedSnapshot)
    {
        changedSnapshot = null;
        if (!string.IsNullOrWhiteSpace(_segments[index].TranslationText))
        {
            return false;
        }

        int provisional = FindSegmentIndexLocked(_highestTranslatedSegmentId);
        if (provisional < 0 || _segments[provisional].IsTranslationFinal ||
            string.IsNullOrWhiteSpace(_segments[provisional].TranslationText))
        {
            return false;
        }

        string provisionalText = _segments[provisional].TranslationText!;
        long provisionalId = _highestTranslatedSegmentId;
        CaptionLineLayouter layouter = _translation.Layouter;
        if (!layouter.TryReopenBefore(update.SegmentId, provisionalId, out long highestSeen))
        {
            return false;
        }

        // Retract, place the older final, lay the provisional text out again: the same steps as three separate
        // updates, published as one snapshot.
        TimeSpan minDisplay = _options.MinDisplayDuration;
        _translation.SyncAfterRetraction(now, minDisplay, out _, out _, out _);
        _segments[index].TranslationStart = layouter.CheckpointTip;
        layouter.Apply(update.SegmentId, update.Text, string.Empty, _targetLanguage, isFinal: true, out long olderLastLine);
        _translation.SyncDisplay(now, minDisplay, out _, out _, out _);
        _segments[provisional].TranslationStart = layouter.CheckpointTip;
        layouter.Apply(provisionalId, string.Empty, provisionalText, _targetLanguage, isFinal: false, out long provisionalLastLine);
        layouter.RestoreHighestSegmentSeen(highestSeen);
        _translation.SyncDisplay(now, minDisplay, out _, out int scrollDelta, out _);

        _segments[index].TranslationText = update.Text;
        _segments[index].IsTranslationFinal = true;
        _segments[index].TranslationLastLineId = olderLastLine;
        _segments[provisional].TranslationLastLineId = provisionalLastLine;
        ResetExpiryLocked(now);
        changedSnapshot = PublishSnapshotLocked(CaptionTrackTransition.None, CaptionTrackTransition.Updated, 0, scrollDelta);
        return true;
    }

    private bool IsSegmentCurrentlyVisibleLocked(ref TrackedSegment segment)
    {
        ImmutableArray<CaptionLine> lines = _source.DisplayedLines;
        if (!HasAnyContent(lines))
        {
            return false;
        }

        return (!lines[0].IsEmpty && lines[0].SegmentId == segment.SegmentId)
            || (!lines[1].IsEmpty && lines[1].SegmentId == segment.SegmentId)
            || (segment.LastVisibleLineId > 0 && segment.LastVisibleLineId >= _source.TopLineId);
    }

    private bool HasAnyDisplayedTextLocked() =>
        HasAnyContent(_source.DisplayedLines) || HasAnyContent(_translation.DisplayedLines);

    private static bool AreSameLanguage(string? sourceLanguage, string? targetLanguage)
    {
        ReadOnlySpan<char> source = ExtractPrimarySubtag(sourceLanguage);
        ReadOnlySpan<char> target = ExtractPrimarySubtag(targetLanguage);
        return !source.IsEmpty
            && !target.IsEmpty
            && !source.Equals("auto", StringComparison.OrdinalIgnoreCase)
            && source.Equals(target, StringComparison.OrdinalIgnoreCase);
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

    private static DateTimeOffset MinDeadline(DateTimeOffset? current, DateTimeOffset candidate) =>
        !current.HasValue || candidate < current.Value ? candidate : current.Value;

    private static bool HasAnyContent(ImmutableArray<CaptionLine> lines) =>
        !lines[0].IsEmpty || !lines[1].IsEmpty;

    private static bool HasSourceFallback(ImmutableArray<CaptionLine> lines) =>
        lines.Length == 2 && (lines[0].IsSourceFallback || lines[1].IsSourceFallback);

    private static ImmutableArray<CaptionLine> MarkAsSourceFallback(ImmutableArray<CaptionLine> sourceLines) =>
        ImmutableCollectionsMarshal.AsImmutableArray([
            sourceLines[0].IsEmpty ? CaptionLine.Empty : sourceLines[0] with { IsSourceFallback = true },
            sourceLines[1].IsEmpty ? CaptionLine.Empty : sourceLines[1] with { IsSourceFallback = true },
        ]);

    private sealed class CaptionTrack : IDisposable
    {
        private static readonly ImmutableArray<CaptionLine> EmptyTwoLines =
            ImmutableCollectionsMarshal.AsImmutableArray([CaptionLine.Empty, CaptionLine.Empty]);

        private DateTimeOffset _slot0ShownAt;
        private DateTimeOffset _slot1ShownAt;
        private long _maxDisplayedLineId;

        internal CaptionTrack(int cellsPerLine, CaptionTextWidthMeasurer? measureWidth = null, double maxLineWidth = 0)
        {
            Layouter = new CaptionLineLayouter(cellsPerLine, measureWidth, maxLineWidth);
            DisplayedLines = EmptyTwoLines;
            TopLineId = Layouter.BaseLineId;
        }

        internal CaptionLineLayouter Layouter { get; }

        internal ImmutableArray<CaptionLine> DisplayedLines { get; private set; }

        internal long TopLineId { get; private set; }

        internal bool HasPendingScroll { get; private set; }

        internal DateTimeOffset ScrollReadyAtUtc { get; private set; }

        internal void SyncDisplay(
            DateTimeOffset now,
            TimeSpan minDisplayDuration,
            out CaptionTrackTransition transition,
            out int scrollDelta,
            out bool displayChanged)
        {
            int count = Layouter.WorkingCount;
            if (count == 0)
            {
                transition = CaptionTrackTransition.None;
                scrollDelta = 0;
                displayChanged = false;
                return;
            }

            long firstId = Layouter.WorkingFirstLineId;
            long tipId = Layouter.WorkingTipLineId;
            long startTop = TopLineId;
            bool hadSlot0 = !DisplayedLines[0].IsEmpty;

            long desiredTop = tipId >= TopLineId + CaptionLineLayouter.MaxVisibleLines
                ? tipId - CaptionLineLayouter.MaxVisibleLines + 1
                : tipId < TopLineId
                    ? (count >= 2 && !Layouter.WasLineEverInSlot0(tipId) ? tipId - 1 : tipId)
                    : TopLineId;

            // A line that was previously displayed in slot 0 must never reappear in slot 1.
            if (desiredTop + 1 <= tipId && Layouter.WasLineEverInSlot0(desiredTop + 1))
            {
                desiredTop++;
            }

            long curSlot0LineId = hadSlot0 ? DisplayedLines[0].LineId : 0;
            DateTimeOffset curSlot0ShownAt = _slot0ShownAt;
            long curSlot1LineId = !DisplayedLines[1].IsEmpty ? DisplayedLines[1].LineId : 0;
            DateTimeOffset curSlot1ShownAt = _slot1ShownAt;

            if (hadSlot0 && Layouter.LineGrewSince(DisplayedLines[0]))
            {
                curSlot0ShownAt = now;
            }

            if (curSlot1LineId != 0 && Layouter.LineGrewSince(DisplayedLines[1]))
            {
                curSlot1ShownAt = now;
            }

            if (desiredTop <= TopLineId || minDisplayDuration <= TimeSpan.Zero)
            {
                TopLineId = desiredTop;
                HasPendingScroll = false;
            }
            else if (!hadSlot0)
            {
                TopLineId = firstId;
                curSlot0LineId = firstId;
                curSlot0ShownAt = now;
                curSlot1LineId = firstId + 1 <= tipId ? firstId + 1 : 0;
                curSlot1ShownAt = curSlot1LineId != 0 ? now : default;
                HasPendingScroll = desiredTop > TopLineId;
                ScrollReadyAtUtc = now + minDisplayDuration;
            }
            else
            {
                HasPendingScroll = false;
                while (TopLineId < desiredTop)
                {
                    DateTimeOffset readyAt = curSlot0ShownAt + minDisplayDuration;
                    if (now < readyAt)
                    {
                        HasPendingScroll = true;
                        ScrollReadyAtUtc = readyAt;
                        break;
                    }

                    long nextTop = Math.Max(TopLineId + 1, firstId);
                    TopLineId = nextTop;
                    if (curSlot1LineId == nextTop)
                    {
                        curSlot0LineId = curSlot1LineId;
                        curSlot0ShownAt = curSlot1ShownAt;
                    }
                    else
                    {
                        curSlot0LineId = nextTop;
                        curSlot0ShownAt = now;
                    }

                    curSlot1LineId = nextTop + 1 <= tipId ? nextTop + 1 : 0;
                    curSlot1ShownAt = curSlot1LineId != 0 ? now : default;
                }
            }

            CaptionLine slot0;
            CaptionLine slot1;
            if (TopLineId < firstId && hadSlot0)
            {
                slot0 = DisplayedLines[0];
                slot1 = DisplayedLines[1].IsEmpty ? Layouter.BuildLine(firstId, DisplayedLines) : DisplayedLines[1];
            }
            else
            {
                slot0 = Layouter.BuildLine(TopLineId, DisplayedLines);
                slot1 = Layouter.WasLineEverInSlot0(TopLineId + 1)
                    ? CaptionLine.Empty
                    : Layouter.BuildLine(TopLineId + 1, DisplayedLines);
            }

            _slot0ShownAt = slot0.IsEmpty ? default : (slot0.LineId == curSlot0LineId ? curSlot0ShownAt : now);
            _slot1ShownAt = slot1.IsEmpty ? default : (slot1.LineId == curSlot1LineId ? curSlot1ShownAt : now);

            if (!slot0.IsEmpty)
            {
                Layouter.RecordSlot0(slot0.LineId);
            }

            if (TopLineId > startTop)
            {
                Layouter.TrimCheckpointBefore(TopLineId);
            }

            scrollDelta = hadSlot0 && TopLineId > startTop ? (int)Math.Min(int.MaxValue, TopLineId - startTop) : 0;
            if (DisplayedLines[0] == slot0 && DisplayedLines[1] == slot1 && scrollDelta == 0)
            {
                transition = CaptionTrackTransition.None;
                displayChanged = false;
                return;
            }

            long prevMaxDisplayed = _maxDisplayedLineId;
            long newMaxDisplayed = Math.Max(slot0.LineId, slot1.LineId);
            _maxDisplayedLineId = Math.Max(_maxDisplayedLineId, newMaxDisplayed);

            DisplayedLines = ImmutableCollectionsMarshal.AsImmutableArray([slot0, slot1]);
            transition = scrollDelta > 0
                ? CaptionTrackTransition.LineScrolled
                : (newMaxDisplayed > prevMaxDisplayed ? CaptionTrackTransition.LineAdded : CaptionTrackTransition.Updated);
            displayChanged = true;
        }

        internal void RefreshDisplayedText()
        {
            var previous = DisplayedLines;
            CaptionLine first = previous[0].IsEmpty ? CaptionLine.Empty : Layouter.BuildLine(previous[0].LineId, previous);
            CaptionLine second = previous[1].IsEmpty ? CaptionLine.Empty : Layouter.BuildLine(previous[1].LineId, previous);
            DisplayedLines = ImmutableCollectionsMarshal.AsImmutableArray([first, second]);
        }

        internal void SyncAfterRetraction(
            DateTimeOffset now,
            TimeSpan minDisplayDuration,
            out CaptionTrackTransition transition,
            out int scrollDelta,
            out bool displayChanged)
        {
            if (Layouter.WorkingCount == 0)
            {
                bool hadVisibleOrPending = HasAnyContent(DisplayedLines) || HasPendingScroll;
                DisplayedLines = EmptyTwoLines;
                TopLineId = Layouter.BaseLineId;
                _slot0ShownAt = default;
                _slot1ShownAt = default;
                HasPendingScroll = false;
                ScrollReadyAtUtc = default;
                scrollDelta = 0;
                transition = hadVisibleOrPending ? CaptionTrackTransition.Cleared : CaptionTrackTransition.None;
                displayChanged = hadVisibleOrPending;
                return;
            }

            _maxDisplayedLineId = Math.Min(_maxDisplayedLineId, Layouter.WorkingTipLineId);
            SyncDisplay(now, minDisplayDuration, out transition, out scrollDelta, out displayChanged);
        }

        internal int CountTrailingPendingChars()
        {
            CaptionLine lastDisplayed = !DisplayedLines[1].IsEmpty ? DisplayedLines[1] : DisplayedLines[0];
            return lastDisplayed.IsEmpty ? 0 : Layouter.CountNonSpaceCharsAfterLine(lastDisplayed.LineId);
        }

        internal DateTimeOffset GetLatestShownAt() =>
            _slot0ShownAt > _slot1ShownAt ? _slot0ShownAt : _slot1ShownAt;

        internal void SyncAfterResize(
            DateTimeOffset now,
            TimeSpan minDisplayDuration,
            int trailingPendingChars,
            DateTimeOffset preservedShownAt)
        {
            if (Layouter.WorkingCount == 0)
            {
                return;
            }

            long firstId = Layouter.WorkingFirstLineId;
            long tipId = Layouter.WorkingTipLineId;
            long desiredTop = tipId >= firstId + CaptionLineLayouter.MaxVisibleLines - 1
                ? tipId - CaptionLineLayouter.MaxVisibleLines + 1
                : firstId;

            long anchorLineId = Layouter.FindLineIdBeforeTrailingChars(trailingPendingChars, out bool absorbedTrailingChars);
            TopLineId = minDisplayDuration <= TimeSpan.Zero
                ? desiredTop
                : Math.Clamp(anchorLineId - 1, firstId, desiredTop);

            CaptionLine slot0 = Layouter.BuildLine(TopLineId, DisplayedLines);
            CaptionLine slot1 = Layouter.BuildLine(TopLineId + 1, DisplayedLines);

            DateTimeOffset baseShownAt = preservedShownAt != default ? preservedShownAt : now;
            _slot0ShownAt = slot0.IsEmpty ? default : (absorbedTrailingChars && slot0.LineId == anchorLineId ? now : baseShownAt);
            _slot1ShownAt = slot1.IsEmpty ? default : (absorbedTrailingChars && slot1.LineId == anchorLineId ? now : baseShownAt);

            if (!slot0.IsEmpty)
            {
                Layouter.RecordSlot0(slot0.LineId);
            }

            if (TopLineId > firstId)
            {
                Layouter.TrimCheckpointBefore(TopLineId);
            }

            _maxDisplayedLineId = Math.Max(slot0.LineId, slot1.LineId);
            DisplayedLines = ImmutableCollectionsMarshal.AsImmutableArray([slot0, slot1]);
            HasPendingScroll = minDisplayDuration > TimeSpan.Zero && desiredTop > TopLineId;
            ScrollReadyAtUtc = HasPendingScroll ? _slot0ShownAt + minDisplayDuration : default;
        }

        internal void Reset(bool trimOversized, bool resetWatermark = false)
        {
            Layouter.Reset(trimOversized, resetWatermark);
            DisplayedLines = EmptyTwoLines;
            TopLineId = Layouter.BaseLineId;
            _slot0ShownAt = default;
            _slot1ShownAt = default;
            _maxDisplayedLineId = 0;
            HasPendingScroll = false;
        }

        public void Dispose() => Layouter.Dispose();
    }

    private struct TrackedSegment
    {
        public long SegmentId;
        public string SourceCommittedText;
        public string SourceTailText;
        public string? SourceLanguage;
        public bool IsFinal;
        public bool SourceTailAttached;
        public bool IsSameLanguageSkip;
        public long LastVisibleLineId;
        public string? TranslationText;
        public bool IsTranslationFinal;
        public bool IsRefined;
        public long TranslationLastLineId;
        public CaptionLineLayouter.FinalPosition TranslationStart;

        /// <summary>When the source text of this segment last changed (bounds late translations).</summary>
        public DateTimeOffset SourceUpdatedAtUtc;

        /// <summary>When this segment's source first reached the presenter (times the Translation-mode live tail).</summary>
        public DateTimeOffset FirstSourceAtUtc;
    }
}
