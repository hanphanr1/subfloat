using System.IO;
using Microsoft.Extensions.DependencyInjection;
using SubFloat.App.Features.About;
using SubFloat.App.Hosting;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.About;

public sealed class AboutFeatureModuleTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "subfloat-about-module-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Module_is_discovered_and_registers_about_nav_page_without_errors()
    {
        IReadOnlyList<IFeatureModule> discovered = FeatureModuleDiscovery.Discover(typeof(AboutFeatureModule).Assembly);
        Assert.Contains(discovered, m => m is AboutFeatureModule);

        var context = new AppLaunchContext(
            CommandLineOptions.Default,
            AppPaths.Resolve(_tempDir, Path.Combine(_tempDir, "data")),
            "0.1.0-test");

        await using AppHost host = AppHost.Build(
            context,
            [new AboutFeatureModule()],
            services => services.AddHeadlessShellServices(context.Version));

        NavPageCatalog nav = host.Services.GetRequiredService<NavPageCatalog>();
        INavPage? aboutPage = nav.Find(AboutNavPage.PageId);
        Assert.NotNull(aboutPage);
        Assert.Equal("About", aboutPage!.TitleArea);
        Assert.Equal("Nav_Title", aboutPage.TitleKey);
        Assert.Equal(AboutNavPage.DefaultOrder, aboutPage.Order);

        Localizer localizer = host.Services.GetRequiredService<Localizer>();
        Assert.Equal("Giới thiệu", localizer.GetString(aboutPage.TitleArea, aboutPage.TitleKey));
        localizer.SetCulture("en");
        Assert.Equal("About", localizer.GetString(aboutPage.TitleArea, aboutPage.TitleKey));

        AboutViewModel vm = host.Services.GetRequiredService<AboutViewModel>();
        Assert.Equal("0.1.0-test", vm.Version);
        Assert.Equal(NoticesLoadState.Idle, vm.NoticesState);
        vm.Dispose();
    }

    [Theory]
    [InlineData("https://github.com/hanphanr1/subfloat", true)]
    [InlineData("https://spdx.org/licenses/MIT.html", true)]
    [InlineData("https://creativecommons.org/licenses/by/4.0/", true)]
    [InlineData("http://example.com", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("file:///etc/passwd", false)]
    [InlineData("cmd.exe", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    public void Link_opener_only_permits_https_urls(string url, bool expectedAllowed)
    {
        Assert.Equal(expectedAllowed, AboutShellLinkOpener.IsAllowedExternalUrl(url));
    }

    [Fact]
    public void Link_opener_normalizes_valid_https_uri()
    {
        Assert.True(AboutShellLinkOpener.TryGetAllowedExternalUri("  https://github.com/hanphanr1/subfloat  ", out Uri? uri));
        Assert.NotNull(uri);
        Assert.Equal("https://github.com/hanphanr1/subfloat", uri!.AbsoluteUri);
    }
}
