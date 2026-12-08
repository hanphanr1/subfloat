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
    [InlineData("...T3 code", "Thật")]
    [InlineData("T3 code", "T Ti")]
    [InlineData("T3 code", "T3-3-3")]
    [InlineData("T3 code", "3-3-3")]
    [InlineData("This is T3 code", "Đây là T3 3 3 3")]
    [InlineData("This is T3 code", "Đây là T3 đây là 3 3")]
    [InlineData("This is T3 code", "Đây là T3 đây là Til 3")]
    [InlineData("This is T3 code", "Đây là mã nguồn")]
    [InlineData("Check v2 release", "Kiểm tra bản phát hành")]
    [InlineData("Windows 24H2 update", "Cập nhật Windows")]
    [InlineData("COVID-19 vaccine", "Vắc xin phòng bệnh")]
    [InlineData("Check the microphone", "Kiểm tra mic kiểm tra loa")]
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
            OpusMtDegenerationReason.MissingSourceToken,
            OpusMtDegenerationGuard.Detect("...T3 code", "Thật"));

        Assert.Equal(
            OpusMtDegenerationReason.MissingSourceToken,
            OpusMtDegenerationGuard.Detect("T3 code", "T Ti"));

        Assert.Equal(
            OpusMtDegenerationReason.RestartLoop,
            OpusMtDegenerationGuard.Detect("This is T3 code", "Đây là T3 đây là Til 3"));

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
    [InlineData("This is my 1st time.", "Đây là lần đầu tiên của tôi.")]
    [InlineData("Meet at 3pm.", "Gặp lúc 3 giờ chiều.")]
    [InlineData("Wait 5s please.", "Đợi 5 giây nhé.")]
    [InlineData("It is 10x faster.", "Nó nhanh gấp 10 lần.")]
    [InlineData("It costs 20k.", "Nó có giá 20 nghìn.")]
    [InlineData("Either you or me.", "Hoặc là bạn hoặc là tôi.")]
    [InlineData("Either now or never.", "Hoặc là bây giờ hoặc là không bao giờ.")]
    [InlineData("We came, we saw, we conquered.", "Chúng ta đến, chúng ta thấy, chúng ta chinh phục.")]
    [InlineData("We go, we see, we win.", "Chúng ta đi, chúng ta thấy, chúng ta thắng.")]
    [InlineData("If we can try, we can learn, we can build, we can win.", "Nếu chúng ta có thể thử, chúng ta có thể học, chúng ta có thể xây, chúng ta có thể thắng.")]
    [InlineData("Good morning everyone, welcome back to the live stream.", "Chào buổi sáng mọi người, chào mừng trở lại với buổi phát trực tiếp.")]
    [InlineData("He said he will come, but he did not come.", "Anh ấy nói rằng anh ấy sẽ đến nhưng anh ấy không đến.")]
    [InlineData("I have a cat and a dog and a bird.", "Tôi có một con mèo và một con chó và một con chim.")]
    [InlineData("If you want, you can do it your way.", "Nếu bạn muốn thì bạn cứ làm theo cách của bạn.")]
    [InlineData("multi-agent orchestration, and", "Điều phối đa tác nhân, và")]
    [InlineData("This is T3 code.", "Đây là T3.")]
    [InlineData("working with T3 code.", "Làm việc với T3 code.")]
    [InlineData("...T3 code", "...T3 mã")]
    [InlineData("COVID-19 vaccine", "Vắc xin COVID-19")]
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

        // Warm up well past TieredJIT / OSR tier-up thresholds so one-time JIT promotions do not pollute steady-state allocation counts.
        for (int w = 0; w < 200; w++)
        {
            _ = OpusMtDegenerationGuard.Detect(source, clean);
            _ = OpusMtDegenerationGuard.Detect(source, bad);
        }

        _ = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp());
        _ = GC.GetAllocatedBytesForCurrentThread();

        // Measure 3 consecutive steady-state repetitions and take the minimum allocated bytes:
        // any real allocation in Detect allocates on every repetition (failing immediately), while a one-time
        // background JIT/OSR promotion in rep 1 under parallel test load never causes a false failure.
        const int iterationsPerRep = 1_000;
        long minAllocated = long.MaxValue;
        TimeSpan minElapsed = TimeSpan.MaxValue;

        for (int rep = 0; rep < 3; rep++)
        {
            long beforeBytes = GC.GetAllocatedBytesForCurrentThread();
            long started = Stopwatch.GetTimestamp();
            int cleanCount = 0;
            int badCount = 0;
            for (int i = 0; i < iterationsPerRep; i++)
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

            Assert.Equal(iterationsPerRep, cleanCount);
            Assert.Equal(iterationsPerRep, badCount);

            if (allocated < minAllocated)
            {
                minAllocated = allocated;
            }

            if (elapsed < minElapsed)
            {
                minElapsed = elapsed;
            }
        }

        Assert.Equal(0L, minAllocated);
        Assert.InRange(minElapsed, TimeSpan.Zero, TimeSpan.FromSeconds(2));
    }

    [Theory]
    [InlineData("T3 code? It's a free open source software.", "T3 code? It's a free open source software.", "en", "vi")]
    [InlineData("what people are owed", "what people are owed", "en", "vi")]
    [InlineData("So what people are owed is money", "Vậy what people are owed is money", "en", "vi")]
    [InlineData("Open the café menu now", "Open the café menu", "en", "vi")]
    [InlineData("Open source software", "Open source software!", "en", "vi")]
    [InlineData("This is open source software for developers", "This is open source software for dev", "en", "vi")]
    [InlineData("T3 code", "T3 code", "en", "vi")]
    [InlineData("Okay.", "Okay.", "en", "vi")]
    [InlineData("Thanks.", "Thanks.", "en", "vi")]
    [InlineData("Hello.", "Hello.", "en", "vi")]
    [InlineData("Make sure you save the file.", "Make sure you save the file.", "en", "vi")]
    [InlineData("Python is a great language.", "Python is a great language.", "en", "vi")]
    public void Detects_untranslated_source_passthrough_across_different_languages(
        string source,
        string output,
        string sourceLanguage,
        string targetLanguage)
    {
        OpusMtDegenerationReason reason = OpusMtDegenerationGuard.Detect(source, output, sourceLanguage, targetLanguage);
        Assert.Equal(OpusMtDegenerationReason.UntranslatedSourcePassthrough, reason);
    }

    [Theory]
    [InlineData("This is T3 code.", "Đây là mã T3.", "en", "vi")]
    [InlineData("working with T3 code.", "Làm việc với T3 code.", "en", "vi")]
    [InlineData("Use Docker and Git to deploy.", "Dùng Docker và Git để triển khai.", "en", "vi")]
    [InlineData("Docker Compose", "Docker Compose", "en", "vi")]
    [InlineData("Kubernetes, Docker, Rust.", "Kubernetes, Docker, Rust.", "en", "vi")]
    [InlineData("git push origin main", "git push origin main", "en", "vi")]
    [InlineData("Git push origin main.", "Git push origin main.", "en", "vi")]
    [InlineData("Docker compose up.", "Docker compose up.", "en", "vi")]
    [InlineData("OK", "OK", "en", "vi")]
    [InlineData("T3", "T3", "en", "vi")]
    [InlineData("GitHub", "GitHub", "en", "vi")]
    [InlineData("Okay.", "Được rồi.", "en", "vi")]
    [InlineData("Hello world", "Hello world", "en", "en")]
    [InlineData("100%", "100%", "en", "vi")]
    [InlineData("Xin chào mọi người.", "Hello everyone.", "vi", "en")]
    public void Does_not_false_positive_passthrough_on_valid_translations_or_same_language(
        string source,
        string output,
        string sourceLanguage,
        string targetLanguage)
    {
        OpusMtDegenerationReason reason = OpusMtDegenerationGuard.Detect(source, output, sourceLanguage, targetLanguage);
        Assert.Equal(OpusMtDegenerationReason.None, reason);
    }

    [Fact]
    public void Language_aware_guard_allocates_zero_bytes()
    {
        const string source = "T3 code? It's a free open source software.";
        const string clean = "T3 code? Đây là phần mềm mã nguồn mở miễn phí.";

        // Warm up well past TieredJIT / OSR tier-up thresholds so one-time JIT promotions do not pollute steady-state allocation counts.
        for (int w = 0; w < 200; w++)
        {
            _ = OpusMtDegenerationGuard.Detect(source, source, "en", "vi");
            _ = OpusMtDegenerationGuard.Detect(source, clean, "en", "vi");
        }

        _ = GC.GetAllocatedBytesForCurrentThread();

        const int iterationsPerRep = 500;
        long minAllocated = long.MaxValue;

        for (int rep = 0; rep < 3; rep++)
        {
            int passthroughCount = 0;
            int cleanCount = 0;
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < iterationsPerRep; i++)
            {
                if (OpusMtDegenerationGuard.Detect(source, source, "en", "vi") == OpusMtDegenerationReason.UntranslatedSourcePassthrough)
                {
                    passthroughCount++;
                }

                if (OpusMtDegenerationGuard.Detect(source, clean, "en", "vi") == OpusMtDegenerationReason.None)
                {
                    cleanCount++;
                }
            }

            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(iterationsPerRep, passthroughCount);
            Assert.Equal(iterationsPerRep, cleanCount);

            if (allocated < minAllocated)
            {
                minAllocated = allocated;
            }
        }

        Assert.Equal(0L, minAllocated);
    }

    [Fact]
    public void Non_vietnamese_latin1_characters_are_not_classified_as_vietnamese_diacritics()
    {
        Assert.False(OpusMtDegenerationGuard.HasVietnameseDiacritic("façade über naïve niño Straße"));
        Assert.True(OpusMtDegenerationGuard.HasVietnameseDiacritic("Xin chào thế giới"));
        Assert.True(OpusMtDegenerationGuard.HasVietnameseDiacritic("Điều phối đa tác nhân"));
    }
}
