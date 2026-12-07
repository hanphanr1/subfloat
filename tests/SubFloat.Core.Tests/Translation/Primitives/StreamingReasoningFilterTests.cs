using System.Text;
using SubFloat.Core.Translation.Primitives;
using Xunit;

namespace SubFloat.Core.Tests.Translation.Primitives;

public sealed class StreamingReasoningFilterTests
{
    [Fact]
    public void Strips_think_block_and_leading_whitespace_in_single_chunk()
    {
        string result = StreamingReasoningFilter.Strip("<think>Let me translate this carefully.</think>\n\nXin chào mọi người.");

        Assert.Equal("Xin chào mọi người.", result);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(7)]
    public void Strips_think_blocks_across_arbitrary_chunk_boundaries(int chunkSize)
    {
        const string input = "<think>First thought about Docker & Rust.</think>\nDùng Docker <think>second check</think> và Rust để chạy.";

        var filter = new StreamingReasoningFilter();
        var visible = new StringBuilder();
        var emittedChunks = new List<string>();

        for (int i = 0; i < input.Length; i += chunkSize)
        {
            int len = Math.Min(chunkSize, input.Length - i);
            int before = visible.Length;
            filter.Append(input.AsSpan(i, len), visible);
            if (visible.Length > before)
            {
                emittedChunks.Add(visible.ToString(before, visible.Length - before));
            }
        }

        filter.Flush(visible);

        string output = visible.ToString();
        Assert.Equal("Dùng Docker  và Rust để chạy.", output);
        Assert.DoesNotContain("First thought", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("second check", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<think", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("</think", output, StringComparison.OrdinalIgnoreCase);
        Assert.All(emittedChunks, chunk =>
        {
            Assert.DoesNotContain("First", chunk, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("second", chunk, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public void Handles_nested_and_attributed_and_self_closing_reasoning_tags()
    {
        const string input = "<THINK lang=\"en\">outer <thinking>inner</thinking> tail</think><thought/>Xin chào <reasoning>hidden</reasoning>bạn.";

        string output = FilterOneCharAtATime(input);

        Assert.Equal("Xin chào bạn.", output);
    }

    [Fact]
    public void Discards_unclosed_think_block_and_never_leaks_reasoning_tokens()
    {
        const string input = "<think>Internal chain of thought that hit max_tokens before closing";

        string output = FilterOneCharAtATime(input);

        Assert.Equal(string.Empty, output);
    }

    [Fact]
    public void Discards_trailing_unclosed_think_block_after_valid_text()
    {
        const string input = "Xin chào mọi người.<think>oops unclosed reasoning";

        string output = FilterOneCharAtATime(input);

        Assert.Equal("Xin chào mọi người.", output);
    }

    [Fact]
    public void Preserves_non_reasoning_angle_brackets_without_corrupting_technical_text()
    {
        const string input = "Dùng C++ <vector> khi x < 5 và <React> component.";

        string output = FilterOneCharAtATime(input);

        Assert.Equal(input, output);
    }

    [Fact]
    public void Discards_truncated_reasoning_tag_prefix_at_eof()
    {
        const string input = "Xin chào<think";

        string output = FilterOneCharAtATime(input);

        Assert.Equal("Xin chào", output);
    }

    [Fact]
    public void Reset_allows_clean_reuse_across_requests()
    {
        var filter = new StreamingReasoningFilter();
        var sb = new StringBuilder();

        filter.Append("<think>unclosed first".AsSpan(), sb);
        filter.Flush(sb);
        Assert.True(filter.IsInsideReasoningBlock);
        Assert.Equal(0, sb.Length);

        filter.Reset();
        Assert.False(filter.IsInsideReasoningBlock);

        filter.Append("<think>ok</think>Bản dịch thứ hai.".AsSpan(), sb);
        filter.Flush(sb);
        Assert.Equal("Bản dịch thứ hai.", sb.ToString());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(1000)]
    public void Orphan_closing_think_tag_at_depth_zero_retracts_all_preceding_reasoning_text(int chunkSize)
    {
        const string input = "Let me think about it. The user wants Vietnamese.</think>Xin chào";
        var filter = new StreamingReasoningFilter();
        var visible = new StringBuilder();
        bool sawRetraction = false;

        for (int i = 0; i < input.Length; i += chunkSize)
        {
            int len = Math.Min(chunkSize, input.Length - i);
            filter.Append(input.AsSpan(i, len), visible, out bool retracted);
            sawRetraction |= retracted;
        }

        filter.Flush(visible);

        Assert.True(sawRetraction);
        Assert.Equal("Xin chào", visible.ToString());
        Assert.DoesNotContain("Let me think", visible.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Orphan_closing_think_tag_followed_by_newlines_and_second_block_returns_clean_caption()
    {
        const string input = "Draft reasoning before tag.</think>\n\n<think>second thought</think>Chào bạn.";
        Assert.Equal("Chào bạn.", FilterOneCharAtATime(input));
    }

    private static string FilterOneCharAtATime(string input)
    {
        var filter = new StreamingReasoningFilter();
        var sb = new StringBuilder();
        for (int i = 0; i < input.Length; i++)
        {
            filter.Append(input.AsSpan(i, 1), sb);
        }

        filter.Flush(sb);
        return sb.ToString();
    }
}
