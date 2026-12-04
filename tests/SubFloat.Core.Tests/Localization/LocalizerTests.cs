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
}
