using System.Buffers;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using SubFloat.Core.Text;

namespace SubFloat.Core.Captions.Presentation;

/// <summary>
/// Cell-based, allocation-light greedy line layouter with bounded buffering for 2 visible caption lines.
/// </summary>
internal sealed class CaptionLineLayouter : IDisposable
{
    internal const int MaxVisibleLines = 2;
    internal const int MaxBufferedLines = 8;

    private const int DefaultBufferCapacity = 128;
    private const int MaxRetainedBufferCapacity = 1_024;

    private readonly LineBuffer[] _checkpoint = new LineBuffer[MaxBufferedLines];
    private readonly LineBuffer[] _working = new LineBuffer[MaxBufferedLines];
    private LineBuffer _scratch;

    private int _cellsPerLine;
    private int _checkpointCount;
    private int _workingCount;
    private bool _checkpointEndedInCharLang;

    private long _baseLineId = 1;
    private long _highestLineIdEverEmitted;
    private long _slot0MaskBase = 1;
    private ulong _slot0Mask;

    private long _activeSegmentId;
    private long _lastFinalizedSegmentId;
    private bool _activeWasFinal;
    private string? _lastCommittedNfc;
    private string? _lastTailNfc;
    private string? _lastLanguage;
    private bool _disposed;

    internal CaptionLineLayouter(int cellsPerLine)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cellsPerLine);
        _cellsPerLine = cellsPerLine;
    }

    internal long BaseLineId => _baseLineId;

    internal int WorkingCount => _workingCount;

    internal long WorkingFirstLineId => _workingCount > 0 ? _working[0].LineId : 0;

    internal long WorkingTipLineId => _workingCount > 0 ? _working[_workingCount - 1].LineId : 0;

    internal void SetCellsPerLine(int cellsPerLine)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cellsPerLine);
        _cellsPerLine = cellsPerLine;
        InvalidateDuplicateCache();
    }

    internal bool Apply(
        long segmentId,
        string? committedText,
        string? tailText,
        string? language,
        bool isFinal,
        out long segmentFirstLineId,
        out long segmentLastLineId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(segmentId);

        segmentFirstLineId = 0;
        segmentLastLineId = WorkingTipLineId;

        if (segmentId < _activeSegmentId || (segmentId == _lastFinalizedSegmentId && !isFinal))
        {
            return false;
        }

        string committedNfc = TextUnits.NormalizeNfc(committedText);
        string tailNfc = isFinal ? string.Empty : TextUnits.NormalizeNfc(tailText);

        if ((committedNfc.Length == 0 && tailNfc.Length == 0)
            || (segmentId == _activeSegmentId
                && isFinal == _activeWasFinal
                && string.Equals(committedNfc, _lastCommittedNfc, StringComparison.Ordinal)
                && string.Equals(tailNfc, _lastTailNfc, StringComparison.Ordinal)
                && string.Equals(language, _lastLanguage, StringComparison.Ordinal)))
        {
            return false;
        }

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

        long segFirstLine = 0;
        bool hasCommittedTokens = false;
        if (committedNfc.Length > 0)
        {
            bool spaceBeforeCommitted = hadPriorContent
                && (!isCharLang || !_checkpointEndedInCharLang || committedStartsWithSpace);
            TryProcessTokens(committedNfc, isCharLang, isCommitted: true, segmentId, spaceBeforeCommitted, singleLineOnly: false, ref segFirstLine, out hasCommittedTokens);
        }

        if (tailNfc.Length > 0)
        {
            bool hasContentBeforeTail = _workingCount > 0 && _working[_workingCount - 1].Length > 0;
            bool spaceBeforeTail = hasContentBeforeTail && (!isCharLang || (hasCommittedTokens
                ? committedEndsWithSpace || tailStartsWithSpace
                : !_checkpointEndedInCharLang || committedStartsWithSpace || committedEndsWithSpace || tailStartsWithSpace));
            TryProcessTokens(tailNfc, isCharLang, isCommitted: false, segmentId, spaceBeforeTail, singleLineOnly: false, ref segFirstLine, out _);
        }

        // Whitespace-only input produced no tokens: never blank existing lines.
        if (segFirstLine == 0)
        {
            return false;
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

        long tipLineId = WorkingTipLineId;
        if (tipLineId > _highestLineIdEverEmitted)
        {
            _highestLineIdEverEmitted = tipLineId;
        }

        segmentFirstLineId = segFirstLine;
        segmentLastLineId = tipLineId;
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

    internal bool TryReplaceLineInPlace(long targetLineId, ReadOnlySpan<SegmentTextSlice> segments, string? language)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int workingIdx = FindBufferIndex(_working, _workingCount, targetLineId);
        if (workingIdx < 0)
        {
            return false;
        }

        _scratch.Clear();
        _scratch.LineId = targetLineId;

        bool isCharLang = TextUnits.IsCharacterLanguage(language);
        bool allCommittedSoFar = true;
        long ignored = 0;

        for (int i = 0; i < segments.Length; i++)
        {
            SegmentTextSlice slice = segments[i];
            string nfc = TextUnits.NormalizeNfc(slice.Text);
            if (nfc.Length == 0)
            {
                continue;
            }

            if (!slice.IsFinal)
            {
                allCommittedSoFar = false;
            }

            bool spaceBefore = _scratch.Length > 0 && (!isCharLang || StartsWithTokenSeparator(nfc));
            if (!TryProcessTokens(nfc, isCharLang, allCommittedSoFar, slice.SegmentId, spaceBefore, singleLineOnly: true, ref ignored, out _))
            {
                return false;
            }
        }

        if (_scratch.Length == 0)
        {
            return false;
        }

        _working[workingIdx].CopyFrom(ref _scratch);

        int checkpointIdx = FindBufferIndex(_checkpoint, _checkpointCount, targetLineId);
        if (checkpointIdx >= 0)
        {
            _checkpoint[checkpointIdx].CopyFrom(ref _scratch);
            if (allCommittedSoFar)
            {
                _checkpoint[checkpointIdx].CommittedLength = _checkpoint[checkpointIdx].Length;
            }
        }

        InvalidateDuplicateCache();
        return true;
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

    internal void Reset(bool trimOversized)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _checkpointCount = 0;
        _workingCount = 0;
        for (int i = 0; i < MaxBufferedLines; i++)
        {
            _checkpoint[i].Clear(trimOversized);
            _working[i].Clear(trimOversized);
        }

        _scratch.Clear(trimOversized);
        _baseLineId = _highestLineIdEverEmitted + 1;
        _slot0MaskBase = _baseLineId;
        _slot0Mask = 0;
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
        for (int i = 0; i < MaxBufferedLines; i++)
        {
            _checkpoint[i].ReturnBuffer();
            _working[i].ReturnBuffer();
        }

        _scratch.ReturnBuffer();
    }

    private bool TryProcessTokens(
        string nfc,
        bool isCharLang,
        bool isCommitted,
        long segmentId,
        bool spaceBeforeFirstToken,
        bool singleLineOnly,
        ref long firstPlacedLineId,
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
                    if (!EmitToken(elem, elemWidth, pendingSpace, isCommitted, segmentId, singleLineOnly, ref firstPlacedLineId))
                    {
                        return false;
                    }

                    placedAny = true;
                    pendingSpace = false;
                }

                index += elemLen;
            }

            return true;
        }

        int tokenStart = -1;
        int tokenWidth = 0;
        while (index < span.Length)
        {
            Rune rune = DecodeRune(span[index..], out int charsConsumed);
            if (IsTokenSeparator(rune))
            {
                if (tokenStart >= 0)
                {
                    if (!EmitToken(span.Slice(tokenStart, index - tokenStart), tokenWidth, placedAny || spaceBeforeFirstToken, isCommitted, segmentId, singleLineOnly, ref firstPlacedLineId))
                    {
                        return false;
                    }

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
            if (!EmitToken(span[tokenStart..], tokenWidth, placedAny || spaceBeforeFirstToken, isCommitted, segmentId, singleLineOnly, ref firstPlacedLineId))
            {
                return false;
            }

            placedAny = true;
        }

        return true;
    }

    private bool EmitToken(
        ReadOnlySpan<char> token,
        int tokenWidth,
        bool needsSpace,
        bool isCommitted,
        long segmentId,
        bool singleLineOnly,
        ref long firstPlacedLineId)
    {
        if (singleLineOnly)
        {
            return TryAppendTokenToLine(ref _scratch, token, tokenWidth, needsSpace, isCommitted, segmentId, ref firstPlacedLineId);
        }

        if (_workingCount == 0)
        {
            _workingCount = 1;
            _working[0].Clear();
            _working[0].LineId = _baseLineId;
            _working[0].SegmentId = segmentId;
        }

        ref LineBuffer tip = ref _working[_workingCount - 1];
        if (TryAppendTokenToLine(ref tip, token, tokenWidth, needsSpace, isCommitted, segmentId, ref firstPlacedLineId))
        {
            return true;
        }

        if (tip.Length > 0)
        {
            AdvanceWorkingLine(segmentId);
            tip = ref _working[_workingCount - 1];
        }

        if (tokenWidth <= _cellsPerLine)
        {
            WriteSpan(ref tip, token, tokenWidth, isCommitted, segmentId, ref firstPlacedLineId);
            return true;
        }

        // Unbreakable token wider than a full line: hard-split on grapheme-cluster cell boundaries.
        int index = 0;
        while (index < token.Length)
        {
            int elemLen = Math.Max(1, StringInfo.GetNextTextElementLength(token[index..]));
            ReadOnlySpan<char> elem = token.Slice(index, elemLen);
            MeasureElement(elem, out int elemWidth);

            tip = ref _working[_workingCount - 1];
            if (tip.Length > 0 && tip.CellWidth + elemWidth > _cellsPerLine)
            {
                AdvanceWorkingLine(segmentId);
                tip = ref _working[_workingCount - 1];
            }

            WriteSpan(ref tip, elem, elemWidth, isCommitted, segmentId, ref firstPlacedLineId);
            index += elemLen;
        }

        return true;
    }

    private bool TryAppendTokenToLine(
        ref LineBuffer line,
        ReadOnlySpan<char> token,
        int tokenWidth,
        bool needsSpace,
        bool isCommitted,
        long segmentId,
        ref long firstPlacedLineId)
    {
        int sepCells = needsSpace && line.Length > 0 ? 1 : 0;
        if (line.CellWidth + sepCells + tokenWidth > _cellsPerLine)
        {
            return false;
        }

        if (sepCells == 1)
        {
            line.AppendChar(' ');
            line.CellWidth += 1;
        }

        WriteSpan(ref line, token, tokenWidth, isCommitted, segmentId, ref firstPlacedLineId);
        return true;
    }

    private static void WriteSpan(
        ref LineBuffer line,
        ReadOnlySpan<char> span,
        int width,
        bool isCommitted,
        long segmentId,
        ref long firstPlacedLineId)
    {
        line.AppendSpan(span);
        line.CellWidth += width;
        line.SegmentId = segmentId;
        if (isCommitted)
        {
            line.CommittedLength = line.Length;
        }

        if (firstPlacedLineId == 0)
        {
            firstPlacedLineId = line.LineId;
        }
    }

    private void AdvanceWorkingLine(long segmentId)
    {
        long nextLineId = _working[_workingCount - 1].LineId + 1;
        if (_workingCount < MaxBufferedLines)
        {
            _working[_workingCount].Clear();
            _working[_workingCount].LineId = nextLineId;
            _working[_workingCount].SegmentId = segmentId;
            _workingCount++;
            return;
        }

        // Bounded ring rotation in O(MaxBufferedLines) pointer swaps with zero character copying.
        LineBuffer recycled = _working[0];
        for (int i = 0; i < MaxBufferedLines - 1; i++)
        {
            _working[i] = _working[i + 1];
        }

        recycled.Clear();
        recycled.LineId = nextLineId;
        recycled.SegmentId = segmentId;
        _working[MaxBufferedLines - 1] = recycled;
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

    internal readonly record struct SegmentTextSlice(long SegmentId, string Text, bool IsFinal);

    private struct LineBuffer
    {
        private char[]? _chars;

        public long LineId;
        public long SegmentId;
        public int Length;
        public int CommittedLength;
        public int CellWidth;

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
