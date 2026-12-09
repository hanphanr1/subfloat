using System.Buffers;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using SubFloat.Core.Text;

namespace SubFloat.Core.Captions.Presentation;

/// <summary>
/// Cell- and glyph-width-based, allocation-light line layouter with balanced two-line wrapping and bounded buffering
/// for 2 visible caption lines. Streaming committed prefixes remain strictly append-only; complete segments and
/// provisional translations balance across 2 lines to prevent single-word orphans and prefer natural phrase boundaries.
/// Buffer capacity scales with cell width as <c>max(8, ceil(512 / cellsPerLine) + 2)</c> (hard ceiling 514 at width 1)
/// to cover segments up to 512 cells; overflow above that bound drops the oldest buffered lines to keep memory bounded.
/// </summary>
internal sealed class CaptionLineLayouter : IDisposable
{
    internal const int MaxVisibleLines = 2;
    internal const int MinBufferedLines = 8;
    internal const int MaxSegmentCells = 512;

    private const int DefaultBufferCapacity = 128;
    private const int MaxRetainedBufferCapacity = 1_024;
    private const int InitialTokenScratchCapacity = 64;

    private LineBuffer[] _checkpoint;
    private LineBuffer[] _working;
    private LineBuffer[] _committedSnapshot;
    private TokenSpan[]? _tokenScratch;

    private int _cellsPerLine;
    private int _maxBufferedLines;
    private CaptionTextWidthMeasurer? _measureWidth;
    private double _maxLineWidth;
    private double _spaceWidth;
    private int _checkpointCount;
    private int _workingCount;
    private int _committedSnapshotCount;
    private long _committedSnapshotSegmentId;
    private long _committedSnapshotStartLineId;
    private int _committedSnapshotStartCharOffset;
    private string? _committedSnapshotPrefix;
    private bool _checkpointEndedInCharLang;

    private long _baseLineId = 1;
    private long _highestLineIdEverEmitted;
    private long _slot0MaskBase = 1;
    private ulong _slot0Mask;

    private long _activeSegmentId;
    private long _lastFinalizedSegmentId;
    private long _lastPromotedProvisionalSegmentId;
    private long _highestSegmentIdSeen;
    private bool _activeWasFinal;
    private string? _lastCommittedNfc;
    private string? _lastTailNfc;
    private string? _lastLanguage;
    private bool _lastTailAttached;
    private bool _disposed;

    internal CaptionLineLayouter(int cellsPerLine, CaptionTextWidthMeasurer? measureWidth = null, double maxLineWidth = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cellsPerLine);
        _cellsPerLine = cellsPerLine;
        _maxBufferedLines = ComputeMaxBufferedLines(cellsPerLine);
        _checkpoint = new LineBuffer[_maxBufferedLines];
        _working = new LineBuffer[_maxBufferedLines];
        _committedSnapshot = new LineBuffer[_maxBufferedLines];
        SetWidthMeasurer(measureWidth, maxLineWidth);
    }

    internal long BaseLineId => _baseLineId;

    internal int WorkingCount => _workingCount;

    internal long WorkingFirstLineId => _workingCount > 0 ? _working[0].LineId : 0;

    internal long WorkingTipLineId => _workingCount > 0 ? _working[_workingCount - 1].LineId : 0;

    internal long HighestSegmentIdSeen => _highestSegmentIdSeen;

    internal long LastFinalizedSegmentId => _lastFinalizedSegmentId;

    internal bool IsStaleSegment(long segmentId) =>
        segmentId < _highestSegmentIdSeen
        || segmentId < _activeSegmentId
        || segmentId <= _lastFinalizedSegmentId;

    internal static int ComputeMaxBufferedLines(int cellsPerLine)
    {
        int needed = (int)(((long)MaxSegmentCells + cellsPerLine - 1) / cellsPerLine) + MaxVisibleLines;
        return Math.Max(MinBufferedLines, needed);
    }

    internal void SetWidthMeasurer(CaptionTextWidthMeasurer? measureWidth, double maxLineWidth)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (measureWidth is not null && double.IsFinite(maxLineWidth) && maxLineWidth > 0)
        {
            _measureWidth = measureWidth;
            _maxLineWidth = maxLineWidth;
            double space = measureWidth(" ".AsSpan());
            _spaceWidth = double.IsFinite(space) && space > 0 ? space : 0;
        }
        else
        {
            _measureWidth = null;
            _maxLineWidth = 0;
            _spaceWidth = 0;
        }

        ClearCommittedSnapshot();
        InvalidateDuplicateCache();
    }

    internal void SetCellsPerLine(int cellsPerLine)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cellsPerLine);
        _cellsPerLine = cellsPerLine;
        int targetCapacity = ComputeMaxBufferedLines(cellsPerLine);
        if (targetCapacity != _maxBufferedLines)
        {
            ResizeBufferArray(ref _checkpoint, ref _checkpointCount, targetCapacity);
            ResizeBufferArray(ref _working, ref _workingCount, targetCapacity);
            ResizeBufferArray(ref _committedSnapshot, ref _committedSnapshotCount, targetCapacity);
            _maxBufferedLines = targetCapacity;
        }

        ClearCommittedSnapshot();
        InvalidateDuplicateCache();
    }

    internal bool Apply(
        long segmentId,
        string? committedText,
        string? tailText,
        string? language,
        bool isFinal,
        out long segmentLastLineId,
        bool tailAttached = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(segmentId);

        segmentLastLineId = WorkingTipLineId;

        if (IsStaleSegment(segmentId))
        {
            return false;
        }

        string committedNfc = TextUnits.NormalizeNfc(committedText);
        string tailNfc = isFinal ? string.Empty : TextUnits.NormalizeNfc(tailText);
        bool effectiveTailAttached = !isFinal && tailAttached && committedNfc.Length > 0 && tailNfc.Length > 0;

        if ((committedNfc.Length == 0 && tailNfc.Length == 0)
            || (segmentId == _activeSegmentId
                && isFinal == _activeWasFinal
                && effectiveTailAttached == _lastTailAttached
                && string.Equals(committedNfc, _lastCommittedNfc, StringComparison.Ordinal)
                && string.Equals(tailNfc, _lastTailNfc, StringComparison.Ordinal)
                && string.Equals(language, _lastLanguage, StringComparison.Ordinal)))
        {
            return false;
        }

        if (_activeSegmentId != 0 && segmentId != _activeSegmentId && !_activeWasFinal)
        {
            PromoteWorkingToCheckpoint(TextUnits.IsCharacterLanguage(_lastLanguage));
            _lastPromotedProvisionalSegmentId = _activeSegmentId;
            ClearCommittedSnapshot();
        }

        bool isCharLang = TextUnits.IsCharacterLanguage(language);
        bool committedStartsWithSpace = StartsWithTokenSeparator(committedNfc);
        bool committedEndsWithSpace = EndsWithTokenSeparator(committedNfc);
        bool tailStartsWithSpace = StartsWithTokenSeparator(tailNfc);

        bool placedAny = false;
        bool hasCommittedTokens = false;

        // Incremental append-only fast path: never re-wrap already-placed committed words for the active segment.
        bool usedIncremental = false;
        if (!isCharLang
            && segmentId == _activeSegmentId
            && !_activeWasFinal
            && _committedSnapshotSegmentId == segmentId
            && _committedSnapshotPrefix is { Length: > 0 } prevCommitted
            && committedNfc.Length >= prevCommitted.Length
            && committedNfc.StartsWith(prevCommitted, StringComparison.Ordinal))
        {
            CopyBuffers(_committedSnapshot, _committedSnapshotCount, _working, out _workingCount);
            hasCommittedTokens = true;
            placedAny = true;
            usedIncremental = true;

            if (committedNfc.Length > prevCommitted.Length)
            {
                string delta = committedNfc[prevCommitted.Length..];
                bool spaceBeforeDelta = _workingCount > 0
                    && _working[_workingCount - 1].Length > 0
                    && char.IsWhiteSpace(committedNfc[prevCommitted.Length]);
                ProcessTokens(delta, isCharLang: false, isCommitted: true, segmentId, spaceBeforeDelta, out bool deltaPlaced);
                placedAny |= deltaPlaced;
                if (isFinal)
                {
                    ClearCommittedSnapshot();
                }
                else
                {
                    SaveCommittedSnapshot(segmentId, committedNfc);
                }
            }
            else if (isFinal)
            {
                ClearCommittedSnapshot();
            }
        }
        else if (!isCharLang
            && segmentId == _activeSegmentId
            && !_activeWasFinal
            && _committedSnapshotSegmentId == segmentId
            && _committedSnapshotCount > 0
            && _committedSnapshotPrefix is { Length: > 0 } prevForPunct
            && TryUpdateCommittedBottomLineInPlace(committedNfc, prevForPunct, segmentId))
        {
            hasCommittedTokens = true;
            placedAny = true;
            usedIncremental = true;
            if (isFinal)
            {
                ClearCommittedSnapshot();
            }
            else
            {
                SaveCommittedSnapshot(segmentId, committedNfc);
            }
        }

        if (!usedIncremental)
        {
            CopyBuffers(_checkpoint, _checkpointCount, _working, out _workingCount);
            bool hadPriorContent = _workingCount > 0 && _working[_workingCount - 1].Length > 0;
            if (committedNfc.Length > 0)
            {
                bool spaceBeforeCommitted = hadPriorContent
                    && (!isCharLang || !_checkpointEndedInCharLang || committedStartsWithSpace);
                ProcessTokens(committedNfc, isCharLang, isCommitted: true, segmentId, spaceBeforeCommitted, allowBalancedWrap: isFinal, out hasCommittedTokens);
                placedAny |= hasCommittedTokens;
                if (!isCharLang && !isFinal && hasCommittedTokens)
                {
                    long startLineId = _checkpointCount > 0 ? _checkpoint[_checkpointCount - 1].LineId : 0;
                    int startCharOffset = _checkpointCount > 0 ? _checkpoint[_checkpointCount - 1].Length : 0;
                    SaveCommittedSnapshot(segmentId, committedNfc, startLineId, startCharOffset);
                }
                else
                {
                    ClearCommittedSnapshot();
                }
            }
            else
            {
                ClearCommittedSnapshot();
            }
        }

        if (tailNfc.Length > 0)
        {
            bool hasContentBeforeTail = _workingCount > 0 && _working[_workingCount - 1].Length > 0;
            bool spaceBeforeTail = hasContentBeforeTail
                && !effectiveTailAttached
                && (!isCharLang || (hasCommittedTokens
                    ? committedEndsWithSpace || tailStartsWithSpace
                    : !_checkpointEndedInCharLang || committedStartsWithSpace || committedEndsWithSpace || tailStartsWithSpace));
            ProcessTokens(tailNfc, isCharLang, isCommitted: false, segmentId, spaceBeforeTail, allowBalancedWrap: true, out bool hasTailTokens);
            placedAny |= hasTailTokens;
        }

        // Whitespace-only input produced no tokens: never blank existing lines.
        if (!placedAny)
        {
            return false;
        }

        _activeSegmentId = segmentId;
        if (segmentId > _highestSegmentIdSeen)
        {
            _highestSegmentIdSeen = segmentId;
        }

        _activeWasFinal = isFinal;
        _lastCommittedNfc = committedNfc;
        _lastTailNfc = tailNfc;
        _lastLanguage = language;
        _lastTailAttached = effectiveTailAttached;

        if (isFinal)
        {
            PromoteWorkingToCheckpoint(isCharLang);
            ClearCommittedSnapshot();
            _lastFinalizedSegmentId = segmentId;
        }

        long tipLineId = WorkingTipLineId;
        if (tipLineId > _highestLineIdEverEmitted)
        {
            _highestLineIdEverEmitted = tipLineId;
        }

        segmentLastLineId = tipLineId;
        return true;
    }

    internal readonly record struct FinalPosition(long LineId, int Length, int CellWidth, long SegmentId, double MeasuredWidth = 0);

    internal FinalPosition CheckpointTip
    {
        get
        {
            if (_checkpointCount == 0)
            {
                return new FinalPosition(_baseLineId, 0, 0, 0, 0);
            }

            ref LineBuffer tip = ref _checkpoint[_checkpointCount - 1];
            return new FinalPosition(tip.LineId, tip.Length, tip.CellWidth, tip.SegmentId, tip.MeasuredWidth);
        }
    }

    /// <summary>Reflows the finalized sentence on the existing lines, restoring the checkpoint if it would scroll.</summary>
    internal bool TryReplaceFinalSegmentInPlace(long segmentId, FinalPosition start, string text, string language)
    {
        if (!_activeWasFinal || _lastFinalizedSegmentId != segmentId || _activeSegmentId != segmentId)
        {
            return false;
        }

        int index = FindBufferIndex(_checkpoint, _checkpointCount, start.LineId);
        if (index < 0 || start.Length > _checkpoint[index].Length)
        {
            return false;
        }

        int lineCount = _checkpointCount;
        long first = WorkingFirstLineId;

        // Use the working buffers for the tentative layout while the checkpoint still owns the original text.
        _workingCount = index + 1;
        ref LineBuffer line = ref _working[index];
        line.Length = start.Length;
        line.CommittedLength = start.Length;
        line.CellWidth = start.CellWidth;
        line.MeasuredWidth = start.MeasuredWidth;
        line.SegmentId = start.SegmentId;
        string nfc = TextUnits.NormalizeNfc(text);
        bool charLanguage = TextUnits.IsCharacterLanguage(language);
        ProcessTokens(nfc, charLanguage, isCommitted: true, segmentId,
            spaceBeforeFirstToken: start.Length > 0 && (!charLanguage || StartsWithTokenSeparator(nfc)),
            allowBalancedWrap: true, out bool placed);

        if (!placed || _workingCount > lineCount || WorkingFirstLineId != first)
        {
            CopyBuffers(_checkpoint, _checkpointCount, _working, out _workingCount);
            return false;
        }

        // Keep the reserved line IDs and slot positions. Future text can fill the cleared trailing slot.
        while (_workingCount < lineCount)
        {
            ref LineBuffer trailing = ref _working[_workingCount];
            trailing.Clear();
            trailing.LineId = _checkpoint[_workingCount].LineId;
            _workingCount++;
        }

        PromoteWorkingToCheckpoint(charLanguage);
        _lastCommittedNfc = nfc;
        return true;
    }

    /// <summary>
    /// Retracts the active provisional segment so the final of an older segment can be placed before it, then laid out
    /// again after it (the caller re-applies it and calls <see cref="RestoreHighestSegmentSeen"/>). Only when nothing but
    /// finals of earlier segments precedes the provisional one, so no line is ever reordered. Returns
    /// <see langword="false"/> (and changes nothing) otherwise.
    /// </summary>
    internal bool TryReopenBefore(long olderSegmentId, long provisionalSegmentId, out long highestSeen)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        highestSeen = _highestSegmentIdSeen;
        if (olderSegmentId <= 0 || provisionalSegmentId != _activeSegmentId || _activeWasFinal ||
            olderSegmentId >= provisionalSegmentId || olderSegmentId <= _lastFinalizedSegmentId ||
            olderSegmentId <= _lastPromotedProvisionalSegmentId || !RetractProvisional(provisionalSegmentId))
        {
            return false;
        }

        _highestSegmentIdSeen = olderSegmentId;
        return true;
    }

    /// <summary>Restores the watermark saved by <see cref="TryReopenBefore"/>.</summary>
    internal void RestoreHighestSegmentSeen(long highestSeen) =>
        _highestSegmentIdSeen = Math.Max(_highestSegmentIdSeen, highestSeen);

    internal bool RetractProvisional(long segmentId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (segmentId != _activeSegmentId || _activeWasFinal)
        {
            return false;
        }

        CopyBuffers(_checkpoint, _checkpointCount, _working, out _workingCount);
        for (int i = _workingCount; i < _maxBufferedLines; i++)
        {
            _working[i].Clear();
        }

        if (_workingCount == 0)
        {
            _baseLineId = _highestLineIdEverEmitted + 1;
            _slot0MaskBase = _baseLineId;
            _slot0Mask = 0;
        }
        else
        {
            ClearSlot0Above(_working[_workingCount - 1].LineId);
        }

        _activeSegmentId = 0;
        ClearCommittedSnapshot();
        _activeWasFinal = false;
        InvalidateDuplicateCache();
        return true;
    }

    internal CaptionLine BuildLine(long lineId, ImmutableArray<CaptionLine> existingLines)
    {
        int index = FindBufferIndex(_working, _workingCount, lineId);
        if (index < 0 || _working[index].Length == 0)
        {
            return CaptionLine.Empty;
        }

        ref LineBuffer line = ref _working[index];
        string text = ReuseOrAllocateString(line.AsSpan(), existingLines);
        int committedLen = Math.Clamp(line.CommittedLength, 0, text.Length);
        return new CaptionLine(
            line.LineId,
            text,
            new CaptionTextSpan(0, committedLen),
            new CaptionTextSpan(committedLen, text.Length - committedLen),
            line.CellWidth,
            line.SegmentId,
            IsSourceFallback: false);
    }

    internal bool LineGrewSince(CaptionLine displayed)
    {
        if (displayed.IsEmpty)
        {
            return false;
        }

        int index = FindBufferIndex(_working, _workingCount, displayed.LineId);
        if (index < 0)
        {
            return false;
        }

        ref LineBuffer line = ref _working[index];
        ReadOnlySpan<char> current = line.AsSpan();
        ReadOnlySpan<char> previous = displayed.Text.AsSpan();
        if (current.Length > previous.Length && current.StartsWith(previous, StringComparison.Ordinal))
        {
            return true;
        }

        int committedLen = Math.Clamp(line.CommittedLength, 0, current.Length);
        return committedLen > displayed.CommittedSpan.Length
            && !previous.StartsWith(current[..committedLen], StringComparison.Ordinal);
    }

    internal int CountNonSpaceCharsAfterLine(long lineId)
    {
        if (lineId <= 0 || _workingCount == 0 || lineId >= _working[_workingCount - 1].LineId)
        {
            return 0;
        }

        int index = FindBufferIndex(_working, _workingCount, lineId);
        if (index < 0)
        {
            return 0;
        }

        int count = 0;
        for (int i = index + 1; i < _workingCount; i++)
        {
            count += CountNonSpaceChars(_working[i].AsSpan());
        }

        return count;
    }

    internal long FindLineIdBeforeTrailingChars(int trailingNonSpaceChars, out bool absorbedTrailingChars)
    {
        absorbedTrailingChars = false;
        if (_workingCount == 0)
        {
            return 0;
        }

        int remaining = trailingNonSpaceChars;
        for (int i = _workingCount - 1; i >= 0; i--)
        {
            if (remaining <= 0)
            {
                return _working[i].LineId;
            }

            int lineChars = CountNonSpaceChars(_working[i].AsSpan());
            if (lineChars > remaining)
            {
                absorbedTrailingChars = true;
                return _working[i].LineId;
            }

            remaining -= lineChars;
        }

        return _working[0].LineId;
    }

    internal void RecordSlot0(long lineId)
    {
        if (lineId <= 0 || lineId < _slot0MaskBase)
        {
            return;
        }

        long offset = lineId - _slot0MaskBase;
        if (offset >= 64)
        {
            long shift = offset - 63;
            _slot0Mask = shift >= 64 ? 0UL : _slot0Mask >> (int)shift;
            _slot0MaskBase += shift;
            offset = 63;
        }

        _slot0Mask |= 1UL << (int)offset;
    }

    internal bool WasLineEverInSlot0(long lineId)
    {
        if (lineId <= 0)
        {
            return false;
        }

        if (lineId < _slot0MaskBase)
        {
            return true;
        }

        long offset = lineId - _slot0MaskBase;
        return offset < 64 && (_slot0Mask & (1UL << (int)offset)) != 0;
    }

    private void ClearSlot0Above(long maxValidLineId)
    {
        if (maxValidLineId < _slot0MaskBase)
        {
            _slot0Mask = 0;
            _slot0MaskBase = _baseLineId;
            return;
        }

        long keepBits = maxValidLineId - _slot0MaskBase + 1;
        if (keepBits < 64)
        {
            _slot0Mask &= (1UL << (int)keepBits) - 1UL;
        }
    }

    internal void TrimCheckpointBefore(long minTopLineId)
    {
        // Keep at least the tip checkpoint line so an in-flight partial can still re-append cleanly on retraction.
        while (_checkpointCount > 1 && _checkpoint[0].LineId < minTopLineId)
        {
            ShiftBufferLeft(_checkpoint, ref _checkpointCount);
        }

        if (_checkpointCount > 0)
        {
            _baseLineId = _checkpoint[0].LineId;
        }
    }

    internal void Reset(bool trimOversized, bool resetWatermark = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _checkpointCount = 0;
        _workingCount = 0;
        for (int i = 0; i < _maxBufferedLines; i++)
        {
            _checkpoint[i].Clear(trimOversized);
            _working[i].Clear(trimOversized);
        }

        _baseLineId = _highestLineIdEverEmitted + 1;
        _slot0MaskBase = _baseLineId;
        _slot0Mask = 0;
        _activeSegmentId = 0;
        ClearCommittedSnapshot();
        _activeWasFinal = false;
        _lastPromotedProvisionalSegmentId = 0;
        if (resetWatermark)
        {
            _highestSegmentIdSeen = 0;
            _lastFinalizedSegmentId = 0;
        }

        _checkpointEndedInCharLang = false;
        if (trimOversized && _tokenScratch is { Length: > InitialTokenScratchCapacity * 4 })
        {
            _tokenScratch = null;
        }

        InvalidateDuplicateCache();
    }

    internal void RestoreWatermark(long highestSeen, long lastFinalized)
    {
        _highestSegmentIdSeen = Math.Max(_highestSegmentIdSeen, highestSeen);
        _lastFinalizedSegmentId = Math.Max(_lastFinalizedSegmentId, lastFinalized);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        for (int i = 0; i < _maxBufferedLines; i++)
        {
            _checkpoint[i].ReturnBuffer();
            _working[i].ReturnBuffer();
            _committedSnapshot[i].ReturnBuffer();
        }

        _tokenScratch = null;
    }

    private void ProcessTokens(
        string nfc,
        bool isCharLang,
        bool isCommitted,
        long segmentId,
        bool spaceBeforeFirstToken,
        out bool placedAny) =>
        ProcessTokens(nfc, isCharLang, isCommitted, segmentId, spaceBeforeFirstToken, allowBalancedWrap: false, out placedAny);

    private void ProcessTokens(
        string nfc,
        bool isCharLang,
        bool isCommitted,
        long segmentId,
        bool spaceBeforeFirstToken,
        bool allowBalancedWrap,
        out bool placedAny)
    {
        ReadOnlySpan<char> span = nfc.AsSpan();
        int index = 0;
        placedAny = false;

        if (isCharLang)
        {
            bool pendingSpace = spaceBeforeFirstToken;
            while (index < span.Length)
            {
                int elemLen = Math.Max(1, StringInfo.GetNextTextElementLength(span[index..]));
                ReadOnlySpan<char> elem = span.Slice(index, elemLen);
                if (MeasureElement(elem, out int elemWidth))
                {
                    if (placedAny || spaceBeforeFirstToken)
                    {
                        pendingSpace = true;
                    }
                }
                else
                {
                    EmitToken(elem, elemWidth, pendingSpace, isCommitted, segmentId);
                    placedAny = true;
                    pendingSpace = false;
                }

                index += elemLen;
            }

            return;
        }

        if (allowBalancedWrap)
        {
            ProcessTokensBalanced(span, isCommitted, segmentId, spaceBeforeFirstToken, out placedAny);
            return;
        }

        ProcessTokensGreedy(span, isCommitted, segmentId, spaceBeforeFirstToken, out placedAny);
    }

    private void ProcessTokensBalanced(
        ReadOnlySpan<char> span,
        bool isCommitted,
        long segmentId,
        bool spaceBeforeFirstToken,
        out bool placedAny)
    {
        // Only apply balanced 2-line wrapping when starting cleanly on an empty line (fresh segment or
        // provisional/final translation) and the whole segment fits within 2 lines. Continuing a partial
        // line or flowing a 3+ line block stays greedy so resize and scroll-hold contracts remain exact.
        bool tipHasContent = _workingCount > 0 && _working[_workingCount - 1].Length > 0;
        if (tipHasContent)
        {
            ProcessTokensGreedy(span, isCommitted, segmentId, spaceBeforeFirstToken, out placedAny);
            return;
        }

        int tokenCount = TokenizeIntoScratch(span);
        if (tokenCount == 0)
        {
            placedAny = false;
            return;
        }

        placedAny = true;
        TokenSpan[] tokens = _tokenScratch!;
        if (FitsOnSingleLine(tokens, 0, tokenCount))
        {
            EmitTokenRange(span, tokens, 0, tokenCount, isCommitted, segmentId);
            return;
        }

        if (tokenCount >= 2 && TryFindBalancedTwoLineSplit(span, tokens, 0, tokenCount, out int splitOffset))
        {
            EmitTokenRange(span, tokens, 0, splitOffset, isCommitted, segmentId);
            AdvanceWorkingLine(segmentId);
            EmitTokenRange(span, tokens, splitOffset, tokenCount - splitOffset, isCommitted, segmentId);
            return;
        }

        ProcessTokensGreedy(span, isCommitted, segmentId, spaceBeforeFirstToken, out placedAny);
    }

    private void ProcessTokensGreedy(
        ReadOnlySpan<char> span,
        bool isCommitted,
        long segmentId,
        bool spaceBeforeFirstToken,
        out bool placedAny)
    {
        int index = 0;
        placedAny = false;
        int tokenStart = -1;
        int tokenWidth = 0;
        while (index < span.Length)
        {
            Rune rune = DecodeRune(span[index..], out int charsConsumed);
            if (IsTokenSeparator(rune))
            {
                if (tokenStart >= 0)
                {
                    EmitToken(span.Slice(tokenStart, index - tokenStart), tokenWidth, placedAny || spaceBeforeFirstToken, isCommitted, segmentId);
                    placedAny = true;
                    tokenStart = -1;
                    tokenWidth = 0;
                }
            }
            else
            {
                if (tokenStart < 0)
                {
                    tokenStart = index;
                }

                tokenWidth += TextUnits.GetCellWidth(rune);
            }

            index += charsConsumed;
        }

        if (tokenStart >= 0)
        {
            EmitToken(span[tokenStart..], tokenWidth, placedAny || spaceBeforeFirstToken, isCommitted, segmentId);
            placedAny = true;
        }
    }

    private int TokenizeIntoScratch(ReadOnlySpan<char> span)
    {
        int count = 0;
        int index = 0;
        int tokenStart = -1;
        int tokenWidth = 0;

        while (index < span.Length)
        {
            Rune rune = DecodeRune(span[index..], out int charsConsumed);
            if (IsTokenSeparator(rune))
            {
                if (tokenStart >= 0)
                {
                    int len = index - tokenStart;
                    double measured = _measureWidth is not null ? MeasureSpanWidth(span.Slice(tokenStart, len)) : 0;
                    AppendScratchToken(ref count, new TokenSpan(tokenStart, len, tokenWidth, measured));
                    tokenStart = -1;
                    tokenWidth = 0;
                }
            }
            else
            {
                if (tokenStart < 0)
                {
                    tokenStart = index;
                }

                tokenWidth += TextUnits.GetCellWidth(rune);
            }

            index += charsConsumed;
        }

        if (tokenStart >= 0)
        {
            int len = span.Length - tokenStart;
            double measured = _measureWidth is not null ? MeasureSpanWidth(span.Slice(tokenStart, len)) : 0;
            AppendScratchToken(ref count, new TokenSpan(tokenStart, len, tokenWidth, measured));
        }

        return count;
    }

    private void AppendScratchToken(ref int count, TokenSpan token)
    {
        _tokenScratch ??= new TokenSpan[InitialTokenScratchCapacity];
        if (count == _tokenScratch.Length)
        {
            Array.Resize(ref _tokenScratch, _tokenScratch.Length * 2);
        }

        _tokenScratch[count++] = token;
    }

    private bool FitsOnSingleLine(TokenSpan[] tokens, int offset, int count)
    {
        if (_measureWidth is not null)
        {
            double width = 0;
            for (int i = 0; i < count; i++)
            {
                if (i > 0)
                {
                    width += _spaceWidth;
                }

                width += tokens[offset + i].MeasuredWidth;
                if (width > _maxLineWidth)
                {
                    return false;
                }
            }

            return true;
        }

        int cells = 0;
        for (int i = 0; i < count; i++)
        {
            if (i > 0)
            {
                cells += 1;
            }

            cells += tokens[offset + i].CellWidth;
            if (cells > _cellsPerLine)
            {
                return false;
            }
        }

        return true;
    }

    private bool TryFindBalancedTwoLineSplit(
        ReadOnlySpan<char> span,
        TokenSpan[] tokens,
        int offset,
        int count,
        out int bestSplitOffset)
    {
        bestSplitOffset = -1;
        bool useMeasured = _measureWidth is not null;
        double limit = useMeasured ? _maxLineWidth : _cellsPerLine;
        if (limit <= 0)
        {
            return false;
        }

        double bestScore = double.PositiveInfinity;
        double line1Width = 0;
        int line1Cells = 0;

        for (int k = 1; k < count; k++)
        {
            TokenSpan added = tokens[offset + k - 1];
            if (k > 1)
            {
                line1Width += _spaceWidth;
                line1Cells += 1;
            }

            line1Width += added.MeasuredWidth;
            line1Cells += added.CellWidth;

            bool line1Fits = useMeasured ? line1Width <= _maxLineWidth : line1Cells <= _cellsPerLine;
            if (!line1Fits)
            {
                break;
            }

            // Compute exact line 2 width to avoid floating-point subtraction drift.
            double line2Width = 0;
            int line2Cells = 0;
            bool line2Fits = true;
            for (int j = k; j < count; j++)
            {
                if (j > k)
                {
                    line2Width += _spaceWidth;
                    line2Cells += 1;
                }

                line2Width += tokens[offset + j].MeasuredWidth;
                line2Cells += tokens[offset + j].CellWidth;
                if (useMeasured ? line2Width > _maxLineWidth : line2Cells > _cellsPerLine)
                {
                    line2Fits = false;
                    break;
                }
            }

            if (!line2Fits)
            {
                continue;
            }

            double w1 = useMeasured ? line1Width : line1Cells;
            double w2 = useMeasured ? line2Width : line2Cells;
            double f1 = w1 / limit;
            double f2 = w2 / limit;
            double imbalance = Math.Abs(f1 - f2);
            double score = imbalance;

            // Strongly penalize leaving a single orphan word on line 2 (and avoid tiny 1-word line 1).
            int line2Words = count - k;
            if (line2Words == 1 && count >= 3)
            {
                score += 0.60;
            }
            else if (k == 1 && count >= 3 && f1 < 0.25)
            {
                score += 0.35;
            }

            // Prefer natural phrase boundaries when the split remains reasonably balanced.
            if (imbalance <= 0.40)
            {
                TokenSpan prevTok = tokens[offset + k - 1];
                ReadOnlySpan<char> prevWord = span.Slice(prevTok.Start, prevTok.Length);
                score -= PunctuationSplitBonus(prevWord);

                TokenSpan nextTok = tokens[offset + k];
                ReadOnlySpan<char> nextWord = span.Slice(nextTok.Start, nextTok.Length);
                if (IsClauseBreakStarter(nextWord))
                {
                    score -= 0.12;
                }
            }

            // Slight broadcast-subtitle preference for top-heavier line on near-equal splits.
            if (f1 < f2)
            {
                score += 0.01 * (f2 - f1);
            }

            if (score < bestScore)
            {
                bestScore = score;
                bestSplitOffset = offset + k;
            }
        }

        return bestSplitOffset > offset;
    }

    private void EmitTokenRange(
        ReadOnlySpan<char> span,
        TokenSpan[] tokens,
        int offset,
        int count,
        bool isCommitted,
        long segmentId)
    {
        if (_workingCount == 0)
        {
            _workingCount = 1;
            _working[0].Clear();
            _working[0].LineId = _baseLineId;
            _working[0].SegmentId = segmentId;
        }

        ref LineBuffer tip = ref _working[_workingCount - 1];
        for (int i = 0; i < count; i++)
        {
            TokenSpan tok = tokens[offset + i];
            ReadOnlySpan<char> word = span.Slice(tok.Start, tok.Length);
            if (i > 0 && tip.Length > 0)
            {
                tip.AppendChar(' ');
                tip.CellWidth += 1;
                if (_measureWidth is not null)
                {
                    tip.MeasuredWidth += _spaceWidth;
                }
            }

            WriteSpan(ref tip, word, tok.CellWidth, tok.MeasuredWidth, isCommitted, segmentId);
        }
    }

    private static double PunctuationSplitBonus(ReadOnlySpan<char> word)
    {
        if (word.IsEmpty)
        {
            return 0;
        }

        if (word.Length == 1 && word[0] is '-' or '\u2014' or '\u2013')
        {
            return 0.15;
        }

        char last = word[^1];
        return last switch
        {
            '.' or '?' or '!' or ';' or ':' or '\u2014' or '\u2013' => 0.22,
            ',' => 0.18,
            _ => 0,
        };
    }

    private static bool IsClauseBreakStarter(ReadOnlySpan<char> token)
    {
        ReadOnlySpan<char> word = StripPunct(token);
        return word.Length switch
        {
            2 => word.Equals("or", StringComparison.OrdinalIgnoreCase)
                || word.Equals("và", StringComparison.OrdinalIgnoreCase)
                || word.Equals("vì", StringComparison.OrdinalIgnoreCase)
                || word.Equals("mà", StringComparison.OrdinalIgnoreCase)
                || word.Equals("để", StringComparison.OrdinalIgnoreCase),
            3 => word.Equals("and", StringComparison.OrdinalIgnoreCase)
                || word.Equals("but", StringComparison.OrdinalIgnoreCase)
                || word.Equals("for", StringComparison.OrdinalIgnoreCase)
                || word.Equals("nên", StringComparison.OrdinalIgnoreCase)
                || word.Equals("khi", StringComparison.OrdinalIgnoreCase)
                || word.Equals("với", StringComparison.OrdinalIgnoreCase)
                || word.Equals("của", StringComparison.OrdinalIgnoreCase)
                || word.Equals("cho", StringComparison.OrdinalIgnoreCase),
            4 => word.Equals("that", StringComparison.OrdinalIgnoreCase)
                || word.Equals("when", StringComparison.OrdinalIgnoreCase)
                || word.Equals("with", StringComparison.OrdinalIgnoreCase)
                || word.Equals("from", StringComparison.OrdinalIgnoreCase)
                || word.Equals("into", StringComparison.OrdinalIgnoreCase)
                || word.Equals("hoặc", StringComparison.OrdinalIgnoreCase),
            5 => word.Equals("which", StringComparison.OrdinalIgnoreCase)
                || word.Equals("while", StringComparison.OrdinalIgnoreCase)
                || word.Equals("nhưng", StringComparison.OrdinalIgnoreCase)
                || word.Equals("trong", StringComparison.OrdinalIgnoreCase),
            7 => word.Equals("because", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
    }

    private readonly record struct TokenSpan(int Start, int Length, int CellWidth, double MeasuredWidth);

    private void EmitToken(
        ReadOnlySpan<char> token,
        int tokenWidth,
        bool needsSpace,
        bool isCommitted,
        long segmentId)
    {
        if (_workingCount == 0)
        {
            _workingCount = 1;
            _working[0].Clear();
            _working[0].LineId = _baseLineId;
            _working[0].SegmentId = segmentId;
        }

        double measuredTokenWidth = _measureWidth is not null ? MeasureSpanWidth(token) : 0;

        ref LineBuffer tip = ref _working[_workingCount - 1];
        if (TryAppendTokenToLine(ref tip, token, tokenWidth, measuredTokenWidth, needsSpace, isCommitted, segmentId))
        {
            return;
        }

        if (tip.Length > 0)
        {
            AdvanceWorkingLine(segmentId);
            tip = ref _working[_workingCount - 1];
        }

        bool fitsEmptyLine = _measureWidth is not null
            ? measuredTokenWidth <= _maxLineWidth
            : tokenWidth <= _cellsPerLine;
        if (fitsEmptyLine)
        {
            WriteSpan(ref tip, token, tokenWidth, measuredTokenWidth, isCommitted, segmentId);
            return;
        }

        // Unbreakable token wider than a full line: hard-split on grapheme-cluster boundaries.
        int index = 0;
        while (index < token.Length)
        {
            int elemLen = Math.Max(1, StringInfo.GetNextTextElementLength(token[index..]));
            ReadOnlySpan<char> elem = token.Slice(index, elemLen);
            MeasureElement(elem, out int elemWidth);
            double elemMeasured = _measureWidth is not null ? MeasureSpanWidth(elem) : 0;

            tip = ref _working[_workingCount - 1];
            bool overflows = _measureWidth is not null
                ? tip.Length > 0 && tip.MeasuredWidth + elemMeasured > _maxLineWidth
                : tip.Length > 0 && tip.CellWidth + elemWidth > _cellsPerLine;
            if (overflows)
            {
                AdvanceWorkingLine(segmentId);
                tip = ref _working[_workingCount - 1];
            }

            WriteSpan(ref tip, elem, elemWidth, elemMeasured, isCommitted, segmentId);
            index += elemLen;
        }
    }

    private bool TryAppendTokenToLine(
        ref LineBuffer line,
        ReadOnlySpan<char> token,
        int tokenWidth,
        double measuredTokenWidth,
        bool needsSpace,
        bool isCommitted,
        long segmentId)
    {
        int sepCells = needsSpace && line.Length > 0 ? 1 : 0;
        if (_measureWidth is not null)
        {
            double sepMeasured = sepCells == 1 ? _spaceWidth : 0;
            if (line.MeasuredWidth + sepMeasured + measuredTokenWidth > _maxLineWidth)
            {
                return false;
            }

            if (sepCells == 1)
            {
                line.AppendChar(' ');
                line.CellWidth += 1;
                line.MeasuredWidth += _spaceWidth;
            }

            WriteSpan(ref line, token, tokenWidth, measuredTokenWidth, isCommitted, segmentId);
            return true;
        }

        if (line.CellWidth + sepCells + tokenWidth > _cellsPerLine)
        {
            return false;
        }

        if (sepCells == 1)
        {
            line.AppendChar(' ');
            line.CellWidth += 1;
        }

        WriteSpan(ref line, token, tokenWidth, 0, isCommitted, segmentId);
        return true;
    }

    private static void WriteSpan(
        ref LineBuffer line,
        ReadOnlySpan<char> span,
        int width,
        double measuredWidth,
        bool isCommitted,
        long segmentId)
    {
        line.AppendSpan(span);
        line.CellWidth += width;
        line.MeasuredWidth += measuredWidth;
        line.SegmentId = segmentId;
        if (isCommitted)
        {
            line.CommittedLength = line.Length;
        }
    }

    private double MeasureSpanWidth(ReadOnlySpan<char> span)
    {
        double w = _measureWidth!(span);
        return double.IsFinite(w) && w >= 0 ? w : 0;
    }

    private void SaveCommittedSnapshot(long segmentId, string committedNfc, long startLineId, int startCharOffset)
    {
        CopyBuffers(_working, _workingCount, _committedSnapshot, out _committedSnapshotCount);
        _committedSnapshotSegmentId = segmentId;
        _committedSnapshotStartLineId = startLineId;
        _committedSnapshotStartCharOffset = startCharOffset;
        _committedSnapshotPrefix = committedNfc;
    }

    private void SaveCommittedSnapshot(long segmentId, string committedNfc)
    {
        CopyBuffers(_working, _workingCount, _committedSnapshot, out _committedSnapshotCount);
        _committedSnapshotSegmentId = segmentId;
        _committedSnapshotPrefix = committedNfc;
    }

    private void ClearCommittedSnapshot()
    {
        _committedSnapshotCount = 0;
        _committedSnapshotSegmentId = 0;
        _committedSnapshotStartLineId = 0;
        _committedSnapshotStartCharOffset = 0;
        _committedSnapshotPrefix = null;
    }

    /// <summary>
    /// When a punctuation/casing-only update arrives for already-committed words, keeps rolled-up top lines
    /// completely immutable and re-measures only the affected bottom committed line (at most moving its last word).
    /// </summary>
    private bool TryUpdateCommittedBottomLineInPlace(string nextCommitted, string prevCommitted, long segmentId)
    {
        string[] prevWords = prevCommitted.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        string[] nextWords = nextCommitted.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (prevWords.Length == 0 || prevWords.Length > nextWords.Length)
        {
            return false;
        }

        for (int i = 0; i < prevWords.Length; i++)
        {
            if (!StripPunct(prevWords[i]).Equals(StripPunct(nextWords[i]), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        // Preserve any rolled-up top lines strictly immutable; only rebuild from the bottom line's segment start.
        CopyBuffers(_committedSnapshot, _committedSnapshotCount, _working, out _workingCount);
        int bottomIdx = _workingCount - 1;
        if (bottomIdx < 0)
        {
            return false;
        }

        // Identify whether the bottom line still shares the checkpoint tip line by LineId (immune to TrimCheckpointBefore).
        bool bottomSharesCheckpoint = _committedSnapshotStartLineId > 0
            && _working[bottomIdx].LineId == _committedSnapshotStartLineId
            && _committedSnapshotStartCharOffset > 0;

        int immutableSegmentWords;
        if (bottomSharesCheckpoint)
        {
            immutableSegmentWords = 0;
        }
        else
        {
            // Bottom line contains only words from the active segment; all earlier committed words live on immutable lines above it.
            ReadOnlySpan<char> bottomSpan = _working[bottomIdx].AsSpan();
            int bottomWords = CountWords(bottomSpan);
            immutableSegmentWords = prevWords.Length - bottomWords;
            if (immutableSegmentWords < 0 || immutableSegmentWords > prevWords.Length)
            {
                return false;
            }

            // Guard against a hard-split unbreakable token spanning bottomIdx - 1 and bottomIdx.
            if (bottomWords > 0
                && !StripPunct(FirstWord(bottomSpan)).Equals(StripPunct(prevWords[immutableSegmentWords]), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        // Reset only the active segment's portion on the bottom line and re-layout the remaining words there.
        if (bottomSharesCheckpoint)
        {
            int checkpointIdx = FindBufferIndex(_checkpoint, _checkpointCount, _committedSnapshotStartLineId);
            if (checkpointIdx < 0)
            {
                return false;
            }

            _working[bottomIdx].CopyFrom(ref _checkpoint[checkpointIdx]);
        }
        else
        {
            long preservedLineId = _working[bottomIdx].LineId;
            _working[bottomIdx].Clear();
            _working[bottomIdx].LineId = preservedLineId;
            _working[bottomIdx].SegmentId = segmentId;
        }

        bool spaceBeforeFirst = bottomSharesCheckpoint;
        for (int w = immutableSegmentWords; w < nextWords.Length; w++)
        {
            ProcessTokens(nextWords[w], isCharLang: false, isCommitted: true, segmentId, spaceBeforeFirst || w > immutableSegmentWords, out _);
        }

        return true;
    }

    private static ReadOnlySpan<char> FirstWord(ReadOnlySpan<char> span)
    {
        int start = 0;
        while (start < span.Length && char.IsWhiteSpace(span[start]))
        {
            start++;
        }

        int end = start;
        while (end < span.Length && !char.IsWhiteSpace(span[end]))
        {
            end++;
        }

        return span[start..end];
    }

    private static ReadOnlySpan<char> StripPunct(string word) => StripPunct(word.AsSpan());

    private static ReadOnlySpan<char> StripPunct(ReadOnlySpan<char> s)
    {
        int start = 0;
        while (start < s.Length && char.IsPunctuation(s[start]) && s[start] is not ('\'' or '\u2019'))
        {
            start++;
        }

        int end = s.Length;
        while (end > start && char.IsPunctuation(s[end - 1]) && s[end - 1] is not ('\'' or '\u2019'))
        {
            end--;
        }

        return s[start..end];
    }

    private static int CountWords(ReadOnlySpan<char> span)
    {
        int count = 0;
        bool inWord = false;
        for (int i = 0; i < span.Length; i++)
        {
            if (char.IsWhiteSpace(span[i]))
            {
                inWord = false;
            }
            else if (!inWord)
            {
                inWord = true;
                count++;
            }
        }

        return count;
    }

    private void AdvanceWorkingLine(long segmentId)
    {
        long nextLineId = _working[_workingCount - 1].LineId + 1;
        if (_workingCount < _maxBufferedLines)
        {
            _working[_workingCount].Clear();
            _working[_workingCount].LineId = nextLineId;
            _working[_workingCount].SegmentId = segmentId;
            _workingCount++;
            return;
        }

        // Bounded ring rotation in O(_maxBufferedLines) pointer swaps with zero character copying.
        LineBuffer recycled = _working[0];
        for (int i = 0; i < _maxBufferedLines - 1; i++)
        {
            _working[i] = _working[i + 1];
        }

        recycled.Clear();
        recycled.LineId = nextLineId;
        recycled.SegmentId = segmentId;
        _working[_maxBufferedLines - 1] = recycled;
    }

    private static void ResizeBufferArray(ref LineBuffer[] buffers, ref int count, int newLength)
    {
        var resized = new LineBuffer[newLength];
        int keep = Math.Min(count, newLength);
        int drop = count - keep;

        for (int i = 0; i < drop; i++)
        {
            buffers[i].ReturnBuffer();
        }

        for (int i = 0; i < keep; i++)
        {
            resized[i] = buffers[drop + i];
        }

        for (int i = count; i < buffers.Length; i++)
        {
            buffers[i].ReturnBuffer();
        }

        buffers = resized;
        count = keep;
    }

    private void PromoteWorkingToCheckpoint(bool endedInCharLang)
    {
        CopyBuffers(_working, _workingCount, _checkpoint, out _checkpointCount);
        for (int i = 0; i < _checkpointCount; i++)
        {
            _checkpoint[i].CommittedLength = _checkpoint[i].Length;
        }

        _checkpointEndedInCharLang = endedInCharLang;
    }

    private void InvalidateDuplicateCache()
    {
        _lastCommittedNfc = null;
        _lastTailNfc = null;
        _lastLanguage = null;
        _lastTailAttached = false;
    }

    private static string ReuseOrAllocateString(ReadOnlySpan<char> candidate, ImmutableArray<CaptionLine> existingLines)
    {
        for (int i = 0; i < existingLines.Length; i++)
        {
            string existing = existingLines[i].Text;
            if (existing.Length == candidate.Length && candidate.SequenceEqual(existing.AsSpan()))
            {
                return existing;
            }
        }

        return new string(candidate);
    }

    private static int CountNonSpaceChars(ReadOnlySpan<char> span)
    {
        int count = 0;
        for (int i = 0; i < span.Length; i++)
        {
            if (span[i] != ' ')
            {
                count++;
            }
        }

        return count;
    }

    private static int FindBufferIndex(LineBuffer[] buffers, int count, long lineId)
    {
        for (int i = 0; i < count; i++)
        {
            if (buffers[i].LineId == lineId)
            {
                return i;
            }
        }

        return -1;
    }

    private static void ShiftBufferLeft(LineBuffer[] buffers, ref int count)
    {
        LineBuffer recycled = buffers[0];
        for (int i = 0; i < count - 1; i++)
        {
            buffers[i] = buffers[i + 1];
        }

        recycled.Clear();
        buffers[count - 1] = recycled;
        count--;
    }

    private static void CopyBuffers(LineBuffer[] source, int sourceCount, LineBuffer[] destination, out int destinationCount)
    {
        destinationCount = sourceCount;
        for (int i = 0; i < sourceCount; i++)
        {
            destination[i].CopyFrom(ref source[i]);
        }
    }

    private static Rune DecodeRune(ReadOnlySpan<char> span, out int charsConsumed)
    {
        if (Rune.DecodeFromUtf16(span, out Rune rune, out charsConsumed) == OperationStatus.Done)
        {
            return rune;
        }

        charsConsumed = Math.Max(1, charsConsumed);
        return Rune.ReplacementChar;
    }

    private static bool MeasureElement(ReadOnlySpan<char> element, out int cellWidth)
    {
        bool allSeparators = true;
        int width = 0;
        int index = 0;
        while (index < element.Length)
        {
            Rune rune = DecodeRune(element[index..], out int charsConsumed);
            if (!IsTokenSeparator(rune))
            {
                allSeparators = false;
            }

            width += TextUnits.GetCellWidth(rune);
            index += charsConsumed;
        }

        cellWidth = width;
        return allSeparators;
    }

    private static bool IsTokenSeparator(Rune rune) => Rune.IsWhiteSpace(rune) || rune.Value is 0x200B or 0xFEFF;

    private static bool StartsWithTokenSeparator(string text) =>
        text.Length > 0 && Rune.DecodeFromUtf16(text.AsSpan(), out Rune rune, out _) == OperationStatus.Done && IsTokenSeparator(rune);

    private static bool EndsWithTokenSeparator(string text) =>
        text.Length > 0 && Rune.DecodeLastFromUtf16(text.AsSpan(), out Rune rune, out _) == OperationStatus.Done && IsTokenSeparator(rune);

    private struct LineBuffer
    {
        private char[]? _chars;

        public long LineId;
        public long SegmentId;
        public int Length;
        public int CommittedLength;
        public int CellWidth;
        public double MeasuredWidth;

        public readonly ReadOnlySpan<char> AsSpan() =>
            _chars is null || Length == 0 ? ReadOnlySpan<char>.Empty : _chars.AsSpan(0, Length);

        public void AppendChar(char c)
        {
            EnsureCapacity(Length + 1);
            _chars![Length++] = c;
        }

        public void AppendSpan(ReadOnlySpan<char> value)
        {
            if (value.IsEmpty)
            {
                return;
            }

            EnsureCapacity(Length + value.Length);
            value.CopyTo(_chars.AsSpan(Length));
            Length += value.Length;
        }

        public void CopyFrom(ref LineBuffer other)
        {
            LineId = other.LineId;
            SegmentId = other.SegmentId;
            CommittedLength = other.CommittedLength;
            CellWidth = other.CellWidth;
            MeasuredWidth = other.MeasuredWidth;
            Length = 0;
            if (other.Length > 0)
            {
                AppendSpan(other.AsSpan());
            }
        }

        public void Clear(bool trimOversized = false)
        {
            LineId = 0;
            SegmentId = 0;
            Length = 0;
            CommittedLength = 0;
            CellWidth = 0;
            MeasuredWidth = 0;
            if (trimOversized && _chars is not null && _chars.Length > MaxRetainedBufferCapacity)
            {
                ArrayPool<char>.Shared.Return(_chars);
                _chars = null;
            }
        }

        public void ReturnBuffer()
        {
            if (_chars is not null)
            {
                ArrayPool<char>.Shared.Return(_chars);
                _chars = null;
            }

            Clear();
        }

        private void EnsureCapacity(int required)
        {
            if (_chars is not null && _chars.Length >= required)
            {
                return;
            }

            int nextSize = _chars is null
                ? Math.Max(DefaultBufferCapacity, required)
                : Math.Max(_chars.Length * 2, required);

            char[] rented = ArrayPool<char>.Shared.Rent(nextSize);
            if (_chars is not null)
            {
                if (Length > 0)
                {
                    _chars.AsSpan(0, Length).CopyTo(rented);
                }

                ArrayPool<char>.Shared.Return(_chars);
            }

            _chars = rented;
        }
    }
}
