using System.Buffers;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using SubFloat.Core.Text;

namespace SubFloat.Core.Captions.Presentation;

/// <summary>
/// Cell-based, allocation-light greedy line layouter with hysteresis for up to 2 caption lines.
/// </summary>
/// <remarks>
/// <para>
/// Time complexity: O(N) in the active segment's UTF-16 length per update. Previously finalized segments are
/// checkpointed in the bounded 2-line buffer and are not re-tokenised on subsequent partial updates.
/// </para>
/// <para>
/// Memory bounds: retains at most <see cref="CaptionPresenterOptions.MaxAllowedLinesPerLanguage"/> (2) checkpoint lines
/// and 2 working lines. Each line buffer is rented from <see cref="ArrayPool{T}.Shared"/> (initial capacity 128 chars;
/// buffers larger than <see cref="MaxRetainedBufferCapacity"/> chars are returned and trimmed on clear to prevent
/// unbounded heap retention after anomalous bursts).
/// </para>
/// <para>
/// Cell widths and character-language detection delegate directly to <see cref="TextUnits"/>.
/// </para>
/// </remarks>
public sealed class CaptionLineLayouter : IDisposable
{
    private const int DefaultBufferCapacity = 128;
    private const int MaxRetainedBufferCapacity = 1_024;

    private readonly int _maxLines;
    private readonly LineBuffer[] _checkpoint;
    private readonly LineBuffer[] _working;

    private int _cellsPerLine;
    private int _checkpointCount;
    private int _workingCount;
    private bool _checkpointEndedInCharLang;

    private long _baseLineId = 1;
    private long _visibleTopLineId = 1;
    private long _tipLineId;
    private long _highestLineIdEverEmitted;

    private long _activeSegmentId;
    private long _lastFinalizedSegmentId;
    private bool _activeWasFinal;
    private string? _lastCommittedNfc;
    private string? _lastTailNfc;
    private string? _lastLanguage;

    private ImmutableArray<CaptionLine> _currentLines;
    private bool _disposed;

    public CaptionLineLayouter(int cellsPerLine, int maxLines = CaptionPresenterOptions.DefaultMaxLinesPerLanguage)
    {
        if (cellsPerLine <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(cellsPerLine), cellsPerLine, "CellsPerLine must be positive.");
        }

        if (maxLines is < CaptionPresenterOptions.MinAllowedLinesPerLanguage or > CaptionPresenterOptions.MaxAllowedLinesPerLanguage)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxLines),
                maxLines,
                $"MaxLines must be between {CaptionPresenterOptions.MinAllowedLinesPerLanguage} and {CaptionPresenterOptions.MaxAllowedLinesPerLanguage}.");
        }

        _cellsPerLine = cellsPerLine;
        _maxLines = maxLines;
        _checkpoint = new LineBuffer[maxLines];
        _working = new LineBuffer[maxLines];
        _currentLines = CreateEmptyLines(maxLines);
    }

    public int CellsPerLine => _cellsPerLine;

    public int MaxLines => _maxLines;

    public long VisibleTopLineId => _visibleTopLineId;

    public long TipLineId => _tipLineId;

    public ImmutableArray<CaptionLine> CurrentLines => _currentLines;

    /// <summary>Updates layout width for subsequent layout operations.</summary>
    public void SetCellsPerLine(int cellsPerLine)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (cellsPerLine <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(cellsPerLine), cellsPerLine, "CellsPerLine must be positive.");
        }

        _cellsPerLine = cellsPerLine;
        InvalidateDuplicateCache();
    }

    /// <summary>Applies a partial hypothesis update (monotonically growing committed prefix + unstable tail).</summary>
    public CaptionLayoutResult ApplyPartial(long segmentId, string? committedText, string? tailText, string? language = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return ApplyInternal(segmentId, committedText, tailText, language, isFinal: false);
    }

    /// <summary>Applies a finalized segment and locks its lines into the checkpoint.</summary>
    public CaptionLayoutResult ApplyFinal(long segmentId, string? text, string? language = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return ApplyInternal(segmentId, text, string.Empty, language, isFinal: true);
    }

    /// <summary>Clears all visible lines and resets segment state while preserving monotonic line IDs.</summary>
    public CaptionLayoutResult Clear()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        bool hadContent = HasAnyContent(_currentLines);
        ResetBuffers(trimOversized: true);

        _baseLineId = _highestLineIdEverEmitted + 1;
        _visibleTopLineId = _baseLineId;
        _tipLineId = 0;
        _activeSegmentId = 0;
        _lastFinalizedSegmentId = 0;
        _activeWasFinal = false;
        _checkpointEndedInCharLang = false;
        InvalidateDuplicateCache();

        if (!hadContent)
        {
            return new CaptionLayoutResult(
                _currentLines,
                CaptionTrackTransition.None,
                0,
                _visibleTopLineId,
                0,
                TextChanged: false);
        }

        _currentLines = CreateEmptyLines(_maxLines);
        return new CaptionLayoutResult(
            _currentLines,
            CaptionTrackTransition.Cleared,
            0,
            _visibleTopLineId,
            0,
            TextChanged: true);
    }

    /// <summary>Resets internal line state for an in-place rebuild (for example on width resize or out-of-order translation).</summary>
    internal void ResetForRebuild(bool preserveVisibleTop)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        long preservedTop = _visibleTopLineId;
        ResetBuffers(trimOversized: false);

        if (!preserveVisibleTop)
        {
            _baseLineId = _highestLineIdEverEmitted + 1;
            _visibleTopLineId = _baseLineId;
        }
        else
        {
            _visibleTopLineId = preservedTop;
        }

        _tipLineId = 0;
        _activeSegmentId = 0;
        _lastFinalizedSegmentId = 0;
        _activeWasFinal = false;
        _checkpointEndedInCharLang = false;
        InvalidateDuplicateCache();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ReturnAllBuffers(_checkpoint);
        ReturnAllBuffers(_working);
    }

    private CaptionLayoutResult ApplyInternal(
        long segmentId,
        string? committedText,
        string? tailText,
        string? language,
        bool isFinal)
    {
        if (segmentId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(segmentId), segmentId, "SegmentId must be positive.");
        }

        // Ignore stale updates for already-passed segments.
        if (segmentId < _activeSegmentId || (segmentId == _lastFinalizedSegmentId && !isFinal))
        {
            return new CaptionLayoutResult(
                _currentLines,
                CaptionTrackTransition.None,
                0,
                _visibleTopLineId,
                _tipLineId,
                TextChanged: false);
        }

        string committedNfc = TextUnits.NormalizeNfc(committedText);
        string tailNfc = isFinal ? string.Empty : TextUnits.NormalizeNfc(tailText);

        if (segmentId == _activeSegmentId
            && isFinal == _activeWasFinal
            && string.Equals(committedNfc, _lastCommittedNfc, StringComparison.Ordinal)
            && string.Equals(tailNfc, _lastTailNfc, StringComparison.Ordinal)
            && string.Equals(language, _lastLanguage, StringComparison.Ordinal))
        {
            return new CaptionLayoutResult(
                _currentLines,
                CaptionTrackTransition.None,
                0,
                _visibleTopLineId,
                _tipLineId,
                TextChanged: false);
        }

        // If transitioning from a previous unfinalised segment directly to a new segment, lock the previous working buffer.
        if (_activeSegmentId != 0 && segmentId != _activeSegmentId && !_activeWasFinal)
        {
            PromoteWorkingToCheckpoint(TextUnits.IsCharacterLanguage(_lastLanguage));
        }

        CopyBuffers(_checkpoint, _checkpointCount, _working, out _workingCount);

        bool isCharLang = TextUnits.IsCharacterLanguage(language);
        bool hadPriorContent = _workingCount > 0 && _working[_workingCount - 1].Length > 0;

        bool committedStartsWithSpace = StartsWithTokenSeparator(committedNfc);
        bool committedEndsWithSpace = EndsWithTokenSeparator(committedNfc);
        bool tailStartsWithSpace = StartsWithTokenSeparator(tailNfc);

        bool hasCommittedTokens = false;
        if (committedNfc.Length > 0)
        {
            bool spaceBeforeCommitted = hadPriorContent
                && (!isCharLang || !_checkpointEndedInCharLang || committedStartsWithSpace);
            hasCommittedTokens = AppendNormalizedText(
                committedNfc,
                isCharLang,
                isCommitted: true,
                segmentId,
                spaceBeforeFirstToken: spaceBeforeCommitted);
        }

        if (tailNfc.Length > 0)
        {
            bool hasContentBeforeTail = _workingCount > 0 && _working[_workingCount - 1].Length > 0;
            bool spaceBeforeTail;
            if (!hasContentBeforeTail)
            {
                spaceBeforeTail = false;
            }
            else if (!isCharLang)
            {
                spaceBeforeTail = true;
            }
            else if (hasCommittedTokens)
            {
                spaceBeforeTail = committedEndsWithSpace || tailStartsWithSpace;
            }
            else
            {
                spaceBeforeTail = !_checkpointEndedInCharLang || committedStartsWithSpace || committedEndsWithSpace || tailStartsWithSpace;
            }

            AppendNormalizedText(
                tailNfc,
                isCharLang,
                isCommitted: false,
                segmentId,
                spaceBeforeFirstToken: spaceBeforeTail);
        }

        _activeSegmentId = segmentId;
        _activeWasFinal = isFinal;
        _lastCommittedNfc = committedNfc;
        _lastTailNfc = tailNfc;
        _lastLanguage = language;

        if (isFinal)
        {
            PromoteWorkingToCheckpoint(isCharLang);
            _lastFinalizedSegmentId = segmentId;
        }

        return BuildResult(isFinal);
    }

    private bool AppendNormalizedText(
        string nfc,
        bool isCharLang,
        bool isCommitted,
        long segmentId,
        bool spaceBeforeFirstToken)
    {
        if (isCharLang)
        {
            return AppendCharacterTokens(nfc, isCommitted, segmentId, spaceBeforeFirstToken);
        }

        return AppendWordTokens(nfc, isCommitted, segmentId, spaceBeforeFirstToken);
    }

    private bool AppendWordTokens(string nfc, bool isCommitted, long segmentId, bool spaceBeforeFirstToken)
    {
        ReadOnlySpan<char> span = nfc.AsSpan();
        int index = 0;
        int tokenStart = -1;
        int tokenWidth = 0;
        bool placedAny = false;

        while (index < span.Length)
        {
            OperationStatus status = Rune.DecodeFromUtf16(span[index..], out Rune rune, out int charsConsumed);
            if (status != OperationStatus.Done)
            {
                rune = Rune.ReplacementChar;
                charsConsumed = Math.Max(1, charsConsumed);
            }

            if (IsTokenSeparator(rune))
            {
                if (tokenStart >= 0)
                {
                    PlaceToken(
                        span.Slice(tokenStart, index - tokenStart),
                        tokenWidth,
                        needsSpace: placedAny || spaceBeforeFirstToken,
                        isCommitted,
                        segmentId);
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
            PlaceToken(
                span[tokenStart..],
                tokenWidth,
                needsSpace: placedAny || spaceBeforeFirstToken,
                isCommitted,
                segmentId);
            placedAny = true;
        }

        return placedAny;
    }

    private bool AppendCharacterTokens(string nfc, bool isCommitted, long segmentId, bool spaceBeforeFirstToken)
    {
        ReadOnlySpan<char> span = nfc.AsSpan();
        int index = 0;
        bool placedAny = false;
        bool pendingSpace = spaceBeforeFirstToken;

        while (index < span.Length)
        {
            int elemLen = StringInfo.GetNextTextElementLength(span[index..]);
            if (elemLen <= 0)
            {
                elemLen = 1;
            }

            ReadOnlySpan<char> elem = span.Slice(index, elemLen);
            if (MeasureElement(elem, out int elemWidth))
            {
                // All runes in this text element are token separators.
                if (placedAny || spaceBeforeFirstToken)
                {
                    pendingSpace = true;
                }
            }
            else
            {
                PlaceToken(elem, elemWidth, needsSpace: pendingSpace, isCommitted, segmentId);
                placedAny = true;
                pendingSpace = false;
            }

            index += elemLen;
        }

        return placedAny;
    }

    private void PlaceToken(
        ReadOnlySpan<char> token,
        int tokenWidth,
        bool needsSpace,
        bool isCommitted,
        long segmentId)
    {
        EnsureWorkingLine(segmentId);
        ref LineBuffer tip = ref _working[_workingCount - 1];

        int sepCells = needsSpace && tip.Length > 0 ? 1 : 0;
        if (tip.CellWidth + sepCells + tokenWidth <= _cellsPerLine)
        {
            if (sepCells == 1)
            {
                tip.AppendChar(' ');
                tip.CellWidth += 1;
            }

            tip.AppendSpan(token);
            tip.CellWidth += tokenWidth;
            tip.SegmentId = segmentId;
            if (isCommitted)
            {
                tip.CommittedLength = tip.Length;
            }

            return;
        }

        // Token does not fit on the current line: wrap to a new line if the current line has content.
        if (tip.Length > 0)
        {
            AdvanceWorkingLine(segmentId);
            tip = ref _working[_workingCount - 1];
        }

        if (tokenWidth <= _cellsPerLine)
        {
            tip.AppendSpan(token);
            tip.CellWidth = tokenWidth;
            tip.SegmentId = segmentId;
            if (isCommitted)
            {
                tip.CommittedLength = tip.Length;
            }

            return;
        }

        // Unbreakable token wider than a full line: hard-split on grapheme-cluster cell boundaries.
        HardSplitToken(token, isCommitted, segmentId);
    }

    private void HardSplitToken(ReadOnlySpan<char> token, bool isCommitted, long segmentId)
    {
        int index = 0;
        while (index < token.Length)
        {
            int elemLen = StringInfo.GetNextTextElementLength(token[index..]);
            if (elemLen <= 0)
            {
                elemLen = 1;
            }

            ReadOnlySpan<char> elem = token.Slice(index, elemLen);
            MeasureElement(elem, out int elemWidth);

            ref LineBuffer tip = ref _working[_workingCount - 1];
            if (tip.Length > 0 && tip.CellWidth + elemWidth > _cellsPerLine)
            {
                AdvanceWorkingLine(segmentId);
                tip = ref _working[_workingCount - 1];
            }

            tip.AppendSpan(elem);
            tip.CellWidth += elemWidth;
            tip.SegmentId = segmentId;
            if (isCommitted)
            {
                tip.CommittedLength = tip.Length;
            }

            index += elemLen;
        }
    }

    private void EnsureWorkingLine(long segmentId)
    {
        if (_workingCount > 0)
        {
            return;
        }

        _workingCount = 1;
        _working[0].Clear();
        _working[0].LineId = _baseLineId;
        _working[0].SegmentId = segmentId;
    }

    private void AdvanceWorkingLine(long segmentId)
    {
        long nextLineId = _working[_workingCount - 1].LineId + 1;
        if (_workingCount < _maxLines)
        {
            _working[_workingCount].Clear();
            _working[_workingCount].LineId = nextLineId;
            _working[_workingCount].SegmentId = segmentId;
            _workingCount++;
            return;
        }

        if (_maxLines == 2)
        {
            // Swap buffer references in O(1) without copying line characters.
            LineBuffer recycled = _working[0];
            _working[0] = _working[1];
            recycled.Clear();
            recycled.LineId = nextLineId;
            recycled.SegmentId = segmentId;
            _working[1] = recycled;
        }
        else
        {
            _working[0].Clear();
            _working[0].LineId = nextLineId;
            _working[0].SegmentId = segmentId;
        }
    }

    private CaptionLayoutResult BuildResult(bool isFinal)
    {
        long prevTipLineId = _tipLineId;
        int scrollDelta = 0;

        if (_workingCount == 0 || (_workingCount == 1 && _working[0].Length == 0))
        {
            bool hadContent = HasAnyContent(_currentLines);
            _tipLineId = 0;
            if (!hadContent)
            {
                return new CaptionLayoutResult(
                    _currentLines,
                    CaptionTrackTransition.None,
                    0,
                    _visibleTopLineId,
                    0,
                    TextChanged: false);
            }

            _currentLines = CreateEmptyLines(_maxLines);
            return new CaptionLayoutResult(
                _currentLines,
                CaptionTrackTransition.Updated,
                0,
                _visibleTopLineId,
                0,
                TextChanged: true);
        }

        long tipLineId = _working[_workingCount - 1].LineId;
        if (tipLineId >= _visibleTopLineId + _maxLines)
        {
            long newTop = tipLineId - _maxLines + 1;
            scrollDelta = (int)Math.Min(int.MaxValue, newTop - _visibleTopLineId);
            _visibleTopLineId = newTop;
        }
        else if (isFinal && tipLineId < _visibleTopLineId)
        {
            // A final revised shorter than an earlier speculative tail scroll:
            // re-anchor onto fresh monotonic line IDs so the final is visible without moving any prior line backward.
            long freshBase = Math.Max(_highestLineIdEverEmitted + 1, _visibleTopLineId + 1);
            long shift = freshBase - _working[0].LineId;
            for (int i = 0; i < _workingCount; i++)
            {
                _working[i].LineId += shift;
            }

            if (_checkpointCount == _workingCount)
            {
                for (int i = 0; i < _checkpointCount; i++)
                {
                    _checkpoint[i].LineId = _working[i].LineId;
                }
            }

            _baseLineId = freshBase;
            _visibleTopLineId = freshBase;
            tipLineId = _working[_workingCount - 1].LineId;
        }

        _tipLineId = tipLineId;
        if (tipLineId > _highestLineIdEverEmitted)
        {
            _highestLineIdEverEmitted = tipLineId;
        }

        CaptionLine slot0 = CaptionLine.Empty;
        CaptionLine slot1 = CaptionLine.Empty;

        for (int i = 0; i < _workingCount; i++)
        {
            ref LineBuffer line = ref _working[i];
            if (line.Length == 0 || line.LineId < _visibleTopLineId)
            {
                continue;
            }

            int slotIndex = (int)(line.LineId - _visibleTopLineId);
            if ((uint)slotIndex >= (uint)_maxLines)
            {
                continue;
            }

            string text = ReuseOrAllocateString(line.AsSpan());
            int committedLen = Math.Clamp(line.CommittedLength, 0, text.Length);
            var built = new CaptionLine(
                line.LineId,
                text,
                new CaptionTextSpan(0, committedLen),
                new CaptionTextSpan(committedLen, text.Length - committedLen),
                line.CellWidth,
                line.SegmentId,
                IsSourceFallback: false);

            if (slotIndex == 0)
            {
                slot0 = built;
            }
            else
            {
                slot1 = built;
            }
        }

        bool unchanged = _maxLines == 1
            ? _currentLines[0] == slot0
            : _currentLines[0] == slot0 && _currentLines[1] == slot1;

        if (unchanged && scrollDelta == 0)
        {
            return new CaptionLayoutResult(
                _currentLines,
                CaptionTrackTransition.None,
                0,
                _visibleTopLineId,
                _tipLineId,
                TextChanged: false);
        }

        var array = new CaptionLine[_maxLines];
        array[0] = slot0;
        if (_maxLines == 2)
        {
            array[1] = slot1;
        }

        _currentLines = ImmutableCollectionsMarshal.AsImmutableArray(array);

        CaptionTrackTransition transition;
        if (scrollDelta > 0)
        {
            transition = CaptionTrackTransition.LineScrolled;
        }
        else if (tipLineId > prevTipLineId)
        {
            transition = CaptionTrackTransition.LineAdded;
        }
        else
        {
            transition = CaptionTrackTransition.Updated;
        }

        return new CaptionLayoutResult(
            _currentLines,
            transition,
            scrollDelta,
            _visibleTopLineId,
            _tipLineId,
            TextChanged: true);
    }

    private string ReuseOrAllocateString(ReadOnlySpan<char> candidate)
    {
        for (int i = 0; i < _currentLines.Length; i++)
        {
            string existing = _currentLines[i].Text;
            if (existing.Length == candidate.Length && candidate.SequenceEqual(existing.AsSpan()))
            {
                return existing;
            }
        }

        return new string(candidate);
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

    private void ResetBuffers(bool trimOversized)
    {
        _checkpointCount = 0;
        _workingCount = 0;
        for (int i = 0; i < _maxLines; i++)
        {
            _checkpoint[i].Clear(trimOversized);
            _working[i].Clear(trimOversized);
        }
    }

    private void InvalidateDuplicateCache()
    {
        _lastCommittedNfc = null;
        _lastTailNfc = null;
        _lastLanguage = null;
    }

    private static void CopyBuffers(LineBuffer[] source, int sourceCount, LineBuffer[] destination, out int destinationCount)
    {
        destinationCount = sourceCount;
        for (int i = 0; i < sourceCount; i++)
        {
            destination[i].CopyFrom(ref source[i]);
        }
    }

    private static void ReturnAllBuffers(LineBuffer[] buffers)
    {
        for (int i = 0; i < buffers.Length; i++)
        {
            buffers[i].ReturnBuffer();
        }
    }

    private static ImmutableArray<CaptionLine> CreateEmptyLines(int count)
    {
        var array = new CaptionLine[count];
        for (int i = 0; i < count; i++)
        {
            array[i] = CaptionLine.Empty;
        }

        return ImmutableCollectionsMarshal.AsImmutableArray(array);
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

    private static bool MeasureElement(ReadOnlySpan<char> element, out int cellWidth)
    {
        bool allSeparators = true;
        int width = 0;
        int index = 0;
        while (index < element.Length)
        {
            OperationStatus status = Rune.DecodeFromUtf16(element[index..], out Rune rune, out int charsConsumed);
            if (status != OperationStatus.Done)
            {
                rune = Rune.ReplacementChar;
                charsConsumed = Math.Max(1, charsConsumed);
            }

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

    private static bool IsTokenSeparator(Rune rune)
    {
        return Rune.IsWhiteSpace(rune) || rune.Value is 0x200B or 0xFEFF;
    }

    private static bool StartsWithTokenSeparator(string text)
    {
        if (text.Length == 0)
        {
            return false;
        }

        OperationStatus status = Rune.DecodeFromUtf16(text.AsSpan(), out Rune rune, out _);
        return status == OperationStatus.Done && IsTokenSeparator(rune);
    }

    private static bool EndsWithTokenSeparator(string text)
    {
        if (text.Length == 0)
        {
            return false;
        }

        OperationStatus status = Rune.DecodeLastFromUtf16(text.AsSpan(), out Rune rune, out _);
        return status == OperationStatus.Done && IsTokenSeparator(rune);
    }

    private struct LineBuffer
    {
        private char[]? _chars;

        public long LineId;
        public long SegmentId;
        public int Length;
        public int CommittedLength;
        public int CellWidth;

        public readonly ReadOnlySpan<char> AsSpan()
        {
            return _chars is null || Length == 0
                ? ReadOnlySpan<char>.Empty
                : _chars.AsSpan(0, Length);
        }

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

            Length = 0;
            CommittedLength = 0;
            CellWidth = 0;
            LineId = 0;
            SegmentId = 0;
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
