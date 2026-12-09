using SubFloat.Engines.Tests.Translation.Eval;
using SubFloat.Engines.Translation.Local;
using Xunit;

namespace SubFloat.Engines.Tests.Translation.Local;

public sealed class OpusMtFactGuardTests
{
    [Theory]
    // Digits and spelled-out English cardinals against Vietnamese digits and numerals.
    [InlineData("Once the image is under fifty megabytes.", "Khi hình ảnh dưới 50 megabyte.")]
    [InlineData("Once the image is under fifty megabytes.", "Khi image dưới năm mươi megabyte.")]
    [InlineData("It dropped from forty milliseconds down to three.", "Nó giảm từ bốn mươi mili giây xuống còn ba.")]
    [InlineData("It dropped from forty milliseconds down to three.", "Nó giảm từ 40 ms xuống còn 3.")]
    [InlineData("Ninety percent of the spike came from strings.", "Chín mươi phần trăm đợt tăng vọt là do chuỗi.")]
    [InlineData("It stalls for more than two and a half seconds.", "Nó bị treo hơn hai giây rưỡi.")]
    [InlineData("It stalls for more than two and a half seconds.", "Nó bị treo hơn 2,5 giây.")]
    [InlineData("Convert it to sixteen kilohertz mono PCM.", "Chuyển nó thành 16 kilohertz mono PCM.")]
    [InlineData("Your tray app quietly eats two gigabytes.", "Ứng dụng khay của bạn lặng lẽ ăn hai gigabyte.")]
    [InlineData("It turned a two-second scan into an instant lookup.", "Nó biến lần quét mất hai giây thành tra cứu tức thì.")]
    [InlineData("It takes only a few seconds.", "Chỉ mất vài giây.")]
    [InlineData("one hundred and five", "một trăm linh năm")]
    [InlineData("fifteen", "mười lăm")]
    [InlineData("twenty-one", "hai mươi mốt")]
    [InlineData("a million users", "một triệu người dùng")]
    [InlineData("100,000 users", "100.000 người dùng")]
    [InlineData("100,000 users", "100,000 người dùng")]
    [InlineData("It costs $5.", "Nó có giá 5 đô la.")]
    [InlineData("Keep idle CPU near zero with a zero-allocation ring buffer.", "Giữ CPU nhàn rỗi gần bằng không với bộ đệm vòng phân bổ bằng không.")]
    // Identifiers keep their digits but are never required as numbers.
    [InlineData("When HTTP 429 hits after the Windows 24H2 update at 1080p, check p95 and int8.", "Khi gặp HTTP 429 sau bản cập nhật Windows 24H2 ở 1080p, hãy kiểm tra p95 và int8.")]
    [InlineData("With HTTP/2 multiplexing, one connection carries several requests.", "Với HTTP/2 multiplexing, một kết nối mang nhiều yêu cầu.")]
    [InlineData("the 1990s", "những năm 1990")]
    // Vietnamese numerals that are everyday words are not added numbers.
    [InlineData("Wait a second.", "Chờ một giây.")]
    [InlineData("in ten years", "trong mười năm")]
    [InlineData("Second, check this.", "Thứ hai, kiểm tra cái này.")]
    [InlineData("millions of users", "hàng triệu người dùng")]
    [InlineData("Both of them agree.", "Cả hai đều đồng ý.")]
    [InlineData("A quick thanks to everyone.", "Một lời cảm ơn nhanh đến mọi người.")]
    [InlineData("Ask dad.", "Hỏi ba đi.")]
    [InlineData("Wait for a moment.", "Chờ giây lát.")]
    [InlineData("After a short break, let's move on.", "Sau một phút nghỉ ngắn, hãy chuyển sang phần tiếp theo.")]
    [InlineData("Take a minute to read it.", "Hãy dành một phút để đọc nó.")]
    [InlineData("Take a minute to read it.", "Hãy dành chút thời gian để đọc nó.")]
    [InlineData("Wait one second.", "Chờ 1 giây.")]
    [InlineData("It takes one and a half seconds.", "Nó mất một giây rưỡi.")] // LC-P0E-1a m1
    [InlineData("It takes one and a half minutes.", "Nó mất một phút rưỡi.")]
    [InlineData("It takes 1.5 seconds.", "Nó mất 1 giây rưỡi.")]
    [InlineData("It takes 3s.", "Nó mất 3s.")] // m2
    [InlineData("It takes 2.5s.", "Nó mất 2,5s.")]
    [InlineData("It refreshes 10 times a second.", "Nó làm mới 10 lần mỗi giây.")] // m3
    [InlineData("It takes 1 second.", "Nó mất một giây.")]
    [InlineData("It takes 1 second.", "Nó mất 1 giây.")]
    [InlineData("Wait a second, it takes 5 minutes.", "Chờ một chút, mất 5 phút.")]
    [InlineData("It is measured in MB.", "Nó được đo bằng MB.")] // m4
    [InlineData("Ask MS support.", "Hỏi bộ phận hỗ trợ MS.")]
    // ASR spells decades as a tens word plus "s" (real NASA replay seg 5 / Windows seg 10 failed on this every run).
    [InlineData("if you go back to the eighty s and in ninety s we had expert systems",
        "nếu bạn quay trở lại những năm 80 và 90, chúng ta đã có các hệ chuyên gia")]
    [InlineData("back in the twenty s", "hồi những năm hai mươi")]
    [InlineData("music from the 80s", "âm nhạc từ những năm 80")]
    [InlineData("Wait 30 s.", "Chờ 30 giây.")]
    [InlineData("Wait 30s.", "Chờ 30 giây.")]
    [InlineData("Wait 10s.", "Chờ 10 giây.")]
    public void Faithful_translations_pass(string english, string vietnamese) =>
        Assert.Equal(OpusMtDegenerationReason.None, OpusMtFactGuard.Check(english, vietnamese));

    [Theory]
    [InlineData("Once the container image is under fifty megabytes.", "Khi ảnh được đặt dưới một trăm ngàn đô-la.", "UnitMismatch")]
    [InlineData("It dropped from forty milliseconds down to three.", "Nó giảm từ bốn mươi giây xuống còn ba.", "UnitMismatch")]
    [InlineData("It takes 3 ms.", "Nó mất 3 giây.", "UnitMismatch")]
    [InlineData("It takes 3ms.", "Nó mất 3 giây.", "UnitMismatch")]
    [InlineData("It uses fifty megabytes.", "Nó dùng năm mươi phần trăm.", "UnitMismatch")]
    [InlineData("Ninety percent of the latency.", "Chín mươi giây độ trễ.", "UnitMismatch")]
    [InlineData("The build is fast.", "Bản dựng có giá 100 đô la.", "UnitMismatch")]
    [InlineData("It uses fifty megabytes.", "Nó dùng bốn mươi megabyte.", "NumericMismatch")]
    [InlineData("It uses fifty megabytes.", "Nó dùng 15 megabyte.", "NumericMismatch")]
    [InlineData("It stalls for two and a half seconds.", "Nó bị treo hai giây.", "NumericMismatch")]
    [InlineData("Wait three seconds.", "Chờ ba mươi giây.", "NumericMismatch")]
    [InlineData("Wait three seconds.", "Chờ ba phút.", "UnitMismatch")]
    [InlineData("After a short break, let's move on.", "Sau hai phút nghỉ, hãy tiếp tục.", "UnitMismatch")]
    [InlineData("Restart the job.", "Khởi động lại 20 công việc.", "NumericMismatch")]
    [InlineData("Ninety percent of users.", "Phần lớn người dùng.", "UnitMismatch")]
    [InlineData("HTTP 429 means slow down.", "HTTP 428 nghĩa là chậm lại.", "NumericMismatch")]
    [InlineData("It takes 1 second.", "Nó mất 1 phút.", "UnitMismatch")] // LC-P0E-1a m3: explicit digit swap
    [InlineData("It takes 1 minute.", "Nó mất 1 giây.", "UnitMismatch")]
    [InlineData("It takes 1s.", "Nó mất 1 phút.", "UnitMismatch")]
    [InlineData("Restart 3 jobs.", "Khởi động lại 3s.", "UnitMismatch")] // m2: invented seconds suffix
    [InlineData("Wait 30 s.", "Chờ 30 phút.", "UnitMismatch")] // a decade-looking "s" never excuses another unit
    [InlineData("Wait 30 s.", "Chờ 30.", "UnitMismatch")] // space-separated "30 s" is seconds, not a decade
    [InlineData("Wait 30s.", "Chờ 30 phút.", "UnitMismatch")]
    [InlineData("Wait 10s.", "Chờ 10.", "UnitMismatch")] // 10s is seconds, not a decade
    [InlineData("back in the eighty s", "hồi những năm 70", "NumericMismatch")]
    [InlineData("It is measured in MB.", "Nó được đo bằng GB.", "UnitMismatch")] // m4
    public void Changed_or_invented_facts_are_caught(string english, string vietnamese, string expected) =>
        Assert.Equal(Enum.Parse<OpusMtDegenerationReason>(expected), OpusMtFactGuard.Check(english, vietnamese));

    [Fact]
    public void Every_human_reference_of_the_thirty_segment_eval_passes()
    {
        foreach (EvalSegment segment in TranslationEvalHarness.LoadDataset().Segments)
        {
            Assert.True(
                OpusMtFactGuard.Check(segment.Source, segment.ReferenceVi) == OpusMtDegenerationReason.None,
                $"Segment {segment.Id}: {OpusMtFactGuard.Check(segment.Source, segment.ReferenceVi)}");
        }
    }

    [Theory]
    [InlineData("Under fifty megabytes, it takes a few seconds.", "Under 50 megabytes, it takes a few seconds.")]
    [InlineData("From forty milliseconds down to three.", "From 40 milliseconds down to 3.")]
    [InlineData("More than two and a half seconds.", "More than 2.5 seconds.")]
    [InlineData("A two-second scan, ninety percent of it.", "A 2-second scan, 90 percent of it.")]
    [InlineData("one hundred and five, twenty-one", "105, 21")]
    [InlineData("It takes one and a half seconds.", "It takes 1.5 seconds.")]
    public void Spelled_numbers_are_digitized_for_the_retry(string text, string expected) =>
        Assert.Equal(expected, OpusMtFactGuard.DigitizeEnglishNumbers(text));

    [Theory]
    [InlineData("One connection is enough.")]
    [InlineData("No numbers here.")]
    [InlineData("Already 40 ms.")]
    public void Text_without_spelled_numbers_is_not_rewritten(string text) =>
        Assert.Null(OpusMtFactGuard.DigitizeEnglishNumbers(text));

    [Fact]
    public void Check_allocates_nothing_in_steady_state()
    {
        const string source = "Switching that parser dropped p95 latency from forty milliseconds down to three, about ninety percent.";
        const string faithful = "Chuyển trình phân tích cú pháp đã giảm độ trễ p95 từ bốn mươi mili giây xuống còn ba, khoảng chín mươi phần trăm.";
        const string invented = "Chuyển trình phân tích cú pháp đã giảm độ trễ p95 từ một trăm ngàn giây xuống còn ba, khoảng chín mươi đô-la.";
        for (int i = 0; i < 200; i++)
        {
            _ = OpusMtFactGuard.Check(source, faithful);
            _ = OpusMtFactGuard.Check(source, invented);
        }

        _ = GC.GetAllocatedBytesForCurrentThread();

        // Minimum over three repetitions: a real allocation shows up in every one, a background JIT promotion only once.
        long minAllocated = long.MaxValue;
        int clean = 0;
        int caught = 0;
        for (int rep = 0; rep < 3; rep++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1_000; i++)
            {
                clean += OpusMtFactGuard.Check(source, faithful) == OpusMtDegenerationReason.None ? 1 : 0;
                caught += OpusMtFactGuard.Check(source, invented) != OpusMtDegenerationReason.None ? 1 : 0;
            }

            minAllocated = Math.Min(minAllocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.Equal(3_000, clean);
        Assert.Equal(3_000, caught);
        Assert.Equal(0L, minAllocated);
    }

    [Fact]
    public void Number_tracking_is_bounded()
    {
        string many = string.Join(' ', Enumerable.Range(2, 100).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        Assert.Equal(OpusMtDegenerationReason.None, OpusMtFactGuard.Check(many, many));
    }
}
