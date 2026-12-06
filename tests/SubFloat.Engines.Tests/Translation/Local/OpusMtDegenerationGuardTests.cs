using System.Diagnostics;
using SubFloat.Engines.Translation.Local;
using Xunit;

namespace SubFloat.Engines.Tests.Translation.Local;

public sealed class OpusMtDegenerationGuardTests
{
    [Theory]
    [InlineData("multi-agent orchestration, and", "Đa đa chiều đa tỉ tỷ đa đa kích nhiều tổ hợp, và")]
    [InlineData("multi-agent orchestration, and", "Đa đa chiều đa đa tỉ tỷ đa đa kích nhiều tổ hợp, và")]
    [InlineData("multi-agent orchestration", "Khoảng có nhiều chiều đa khoảng cùng nhau giải nhiều chiều đơnCommentCommentComment")]
    [InlineData("...T3 code", "...T3-3")]
    [InlineData("T3 code", "T3-3-3")]
    [InlineData("T3 code", "3-3-3")]
    [InlineData("This is T3 code", "Đây là T3 3 3 3")]
    [InlineData("This is T3 code", "Đây là T3 đây là 3 3")]
    [InlineData("using v2 engine", "sử dụng v2-2")]
    [InlineData("working with T3 code", "có liên kết với T333l cục cục cục không cùng việc bị hỏng với T 3 bởi Til33 cục cục với TL")]
    [InlineData("Hello there", "xin chào xin chào xin chào")]
    [InlineData("Hello there", "tìm in vô tìm in bởi tìm in")]
    [InlineData("Please check this", "tôi muốn nói tôi muốn nói")]
    [InlineData("Please check this", "cùng với một cùng với hai cùng với ba cùng với bốn")]
    [InlineData("Short phrase", "một hai ba bốn năm sáu bảy tám chín mười mười một mười hai")]
    [InlineData("Quick test", "aaaaaaaaaaaaaaaaaaaa")]
    [InlineData("Quick test", "đây là abcabcabc")]
    public void Detects_known_degeneration_pathologies(string source, string output)
    {
        OpusMtDegenerationReason reason = OpusMtDegenerationGuard.Detect(source, output);
        Assert.NotEqual(OpusMtDegenerationReason.None, reason);
    }

    [Fact]
    public void Categorizes_specific_pathologies_accurately()
    {
        Assert.Equal(
            OpusMtDegenerationReason.RepeatedTokenRatio,
            OpusMtDegenerationGuard.Detect("multi-agent orchestration, and", "Đa đa chiều đa tỉ tỷ đa đa kích nhiều tổ hợp, và"));

        Assert.Equal(
            OpusMtDegenerationReason.HyphenDigitStutter,
            OpusMtDegenerationGuard.Detect("...T3 code", "...T3-3"));

        Assert.Equal(
            OpusMtDegenerationReason.ConsecutiveTokenRepeat,
            OpusMtDegenerationGuard.Detect("This is T3 code", "Đây là T3 3 3 3"));

        Assert.Equal(
            OpusMtDegenerationReason.RepeatedNgramLoop,
            OpusMtDegenerationGuard.Detect("Hello there", "xin chào xin chào xin chào"));

        Assert.Equal(
            OpusMtDegenerationReason.RepeatedSubstringRun,
            OpusMtDegenerationGuard.Detect("multi-agent", "đơnCommentCommentComment"));

        Assert.Equal(
            OpusMtDegenerationReason.RunawayLengthExpansion,
            OpusMtDegenerationGuard.Detect("Short phrase", "một hai ba bốn năm sáu bảy tám chín mười một hai ba bốn"));
    }

    [Theory]
    [InlineData("Slowly please.", "từ từ thôi")]
    [InlineData("Hurry up!", "nhanh nhanh lên")]
    [InlineData("Gently.", "nhè nhẹ")]
    [InlineData("Reddish.", "đo đỏ")]
    [InlineData("Beautiful.", "đẹp đẽ")]
    [InlineData("A little bit.", "một chút")]
    [InlineData("Walking back and forth.", "đi đi lại lại")]
    [InlineData("Getting better every day.", "mỗi ngày một tốt hơn")]
    [InlineData("Hello", "Xin chào")]
    [InlineData("Thank you", "Cảm ơn bạn")]
    [InlineData("The score is 3-3", "tỉ số 3-3")]
    [InlineData("The score is three to three", "tỉ số 3-3")]
    [InlineData("In year 2026", "năm 2026")]
    [InlineData("Date 2026-12-06", "ngày 2026-12-06")]
    [InlineData("Completed 100%", "Hoàn thành 100%")]
    [InlineData("Model T3-3 is ready", "Mẫu T3-3 đã sẵn sàng")]
    [InlineData("Good morning everyone, welcome back to the live stream.", "Chào buổi sáng mọi người, chào mừng trở lại với buổi phát trực tiếp.")]
    [InlineData("He said he will come, but he did not come.", "Anh ấy nói rằng anh ấy sẽ đến nhưng anh ấy không đến.")]
    [InlineData("I have a cat and a dog and a bird.", "Tôi có một con mèo và một con chó và một con chim.")]
    [InlineData("If you want, you can do it your way.", "Nếu bạn muốn thì bạn cứ làm theo cách của bạn.")]
    [InlineData("multi-agent orchestration, and", "Tiện đa- nhiều tổ hợp, và")]
    [InlineData("This is T3 code.", "Đây là T3.")]
    [InlineData("working with T3 code.", "đã làm việc với T3 code.")]
    [InlineData("おはようございます、今日の配信へようこそ。", "Chào buổi sáng, chào mừng bạn đến với buổi phát trực tiếp hôm nay.")]
    [InlineData("今天天气很好。", "Today the weather is very nice.")]
    [InlineData("ha ha ha ha ha ha", "ha ha ha ha ha ha")]
    [InlineData("Agent zero zero seven", "Điệp viên 0 0 7")]
    public void Does_not_false_positive_on_natural_translations_and_reduplicatives(string source, string output)
    {
        OpusMtDegenerationReason reason = OpusMtDegenerationGuard.Detect(source, output);
        Assert.Equal(OpusMtDegenerationReason.None, reason);
    }

    [Fact]
    public void Guard_allocates_zero_bytes_and_runs_in_microseconds()
    {
        const string source = "multi-agent orchestration, and";
        const string clean = "Điều phối đa tác nhân, và";
        const string bad = "Đa đa chiều đa tỉ tỷ đa đa kích nhiều tổ hợp, và";

        // Warm up JIT.
        _ = OpusMtDegenerationGuard.Detect(source, clean);
        _ = OpusMtDegenerationGuard.Detect(source, bad);

        long beforeBytes = GC.GetAllocatedBytesForCurrentThread();
        long started = Stopwatch.GetTimestamp();
        int cleanCount = 0;
        int badCount = 0;
        for (int i = 0; i < 1_000; i++)
        {
            if (OpusMtDegenerationGuard.Detect(source, clean) == OpusMtDegenerationReason.None)
            {
                cleanCount++;
            }

            if (OpusMtDegenerationGuard.Detect(source, bad) != OpusMtDegenerationReason.None)
            {
                badCount++;
            }
        }

        TimeSpan elapsed = Stopwatch.GetElapsedTime(started);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - beforeBytes;

        Assert.Equal(1_000, cleanCount);
        Assert.Equal(1_000, badCount);
        Assert.Equal(0, allocated);
        Assert.InRange(elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(2));
    }
}
