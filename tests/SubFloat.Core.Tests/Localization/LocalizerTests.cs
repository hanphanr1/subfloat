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
}
