using System.Globalization;
using SubFloat.Core.Localization;
using Xunit;

namespace SubFloat.Core.Tests.Localization;

public sealed class LocalizerTests
{
    [Fact]
    public void DefaultCulture_IsVietnamese()
    {
        var localizer = new Localizer();
        Assert.Equal("vi", localizer.CurrentCulture.TwoLetterISOLanguageName);
    }

    [Fact]
    public void GetString_ReturnsLocalizedValueForAreaAndKey()
    {
        var localizer = new Localizer();
        Assert.Equal("SubFloat", localizer.GetString("Common", "AppName"));
        Assert.Equal("Tải mô hình", localizer.GetString("Common", "Action_DownloadModel"));

        localizer.SetCulture("en");
        Assert.Equal("Download model", localizer.GetString("Common", "Action_DownloadModel"));
    }

    [Fact]
    public void SetCulture_RaisesCultureChangedWhenCultureChanges()
    {
        var localizer = new Localizer();
        var raised = 0;
        localizer.CultureChanged += (_, _) => raised++;

        localizer.SetCulture("en");
        Assert.Equal(1, raised);
        Assert.Equal("en", localizer.CurrentCulture.TwoLetterISOLanguageName);

        // Setting the same culture again should not raise
        localizer.SetCulture(new CultureInfo("en"));
        Assert.Equal(1, raised);
    }

    [Fact]
    public void Format_SubstitutesArguments()
    {
        var localizer = new Localizer();
        localizer.SetCulture("en");
        var text = localizer.Format("Common", "Status_DownloadingModel", "base");
        Assert.Contains("base", text);
    }

    [Fact]
    public void MissingAreaOrKey_ReturnsEmptySafelyWithoutThrowingOrLeakingKey()
    {
        var localizer = new Localizer();

        string missingKey = localizer.GetString("Common", "Secret_Missing_Key");
        string missingArea = localizer.GetString("Unknown_Area", "Some_Key");
        string missingFormat = localizer.Format("Common", "Secret_Missing_Key", "arg");
        string emptyArgs = localizer.GetString("", "");

        Assert.Equal(string.Empty, missingKey);
        Assert.Equal(string.Empty, missingArea);
        Assert.Equal(string.Empty, missingFormat);
        Assert.Equal(string.Empty, emptyArgs);
    }

    [Fact]
    public void UnsupportedCulture_FallsBackToEnglishNeutralResource()
    {
        var localizer = new Localizer();
        localizer.SetCulture("ja");

        Assert.Equal("Download model", localizer.GetString("Common", "Action_DownloadModel"));
    }

    [Fact]
    public async Task SetCulture_IsAtomicAndRaisesCultureChangedOnceUnderConcurrency()
    {
        var localizer = new Localizer();
        int raised = 0;
        localizer.CultureChanged += (_, _) => Interlocked.Increment(ref raised);

        using var start = new ManualResetEventSlim(false);
        var tasks = Enumerable.Range(0, 64)
            .Select(_ => Task.Run(() =>
            {
                start.Wait(TestContext.Current.CancellationToken);
                for (int i = 0; i < 100; i++)
                {
                    localizer.SetCulture("en");
                }
            }, TestContext.Current.CancellationToken))
            .ToArray();

        start.Set();
        await Task.WhenAll(tasks);

        Assert.Equal(1, raised);
        Assert.Equal("en", localizer.CurrentCulture.TwoLetterISOLanguageName);
    }

    [Fact]
    public void Format_WithNullArgs_ReturnsTemplateSafelyWithoutThrowing()
    {
        var localizer = new Localizer();
        localizer.SetCulture("en");

        string result = localizer.Format("Common", "Status_DownloadingModel", null);

        Assert.Equal("Downloading model {0}...", result);
    }

    [Theory]
    [InlineData("not-a-culture-xyz")]
    [InlineData("xx-INVALID")]
    [InlineData("12345")]
    public void SetCulture_RejectsUnknownCultureNamesWithoutChangingCurrentCulture(string badCulture)
    {
        var localizer = new Localizer();
        int raised = 0;
        localizer.CultureChanged += (_, _) => raised++;

        Assert.Throws<CultureNotFoundException>(() => localizer.SetCulture(badCulture));
        Assert.Equal("vi", localizer.CurrentCulture.TwoLetterISOLanguageName);
        Assert.Equal(0, raised);
    }

    [Fact]
    public async Task SetCulture_DeliversCultureChangedEventsInStrictAlternatingOrderUnderConcurrency()
    {
        var localizer = new Localizer();
        string? lastObserved = localizer.CurrentCulture.Name;
        int adjacentDuplicates = 0;
        int totalDelivered = 0;
        localizer.CultureChanged += (_, _) =>
        {
            string current = localizer.CurrentCulture.Name;
            if (string.Equals(current, lastObserved, StringComparison.OrdinalIgnoreCase))
            {
                adjacentDuplicates++;
            }

            lastObserved = current;
            totalDelivered++;
        };

        using var start = new ManualResetEventSlim(false);
        var tasks = Enumerable.Range(0, 8)
            .Select(worker => Task.Run(() =>
            {
                start.Wait(TestContext.Current.CancellationToken);
                for (int i = 0; i < 500; i++)
                {
                    localizer.SetCulture(((worker + i) & 1) == 0 ? "en" : "vi");
                }
            }, TestContext.Current.CancellationToken))
            .ToArray();

        start.Set();
        await Task.WhenAll(tasks);

        Assert.True(totalDelivered > 0);
        Assert.Equal(0, adjacentDuplicates);
        Assert.Equal(localizer.CurrentCulture.Name, lastObserved);
    }
}
