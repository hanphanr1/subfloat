using SubFloat.App.Features.About;
using SubFloat.Core.Catalog;
using SubFloat.Core.Localization;
using Xunit;

namespace SubFloat.App.Tests.About;

public sealed class AboutViewModelTests
{
    private static ThirdPartyNoticesDocument SampleDocument() => new(
        Packages:
        [
            new ThirdPartyNoticeEntry("CommunityToolkit.Mvvm", "8.4.2", "MIT", "Copyright .NET Foundation", "https://github.com/CommunityToolkit/dotnet", NoticeCategory.Package),
            new ThirdPartyNoticeEntry("WPF-UI", "4.3.0", "MIT", "Copyright WPF UI Contributors", "https://github.com/lepoco/wpfui", NoticeCategory.Package),
        ],
        ToolingPackages:
        [
            new ThirdPartyNoticeEntry("xunit.v3", "4.0.3", "Apache-2.0", "Copyright .NET Foundation", "https://github.com/xunit/xunit", NoticeCategory.ToolingPackage),
        ],
        NativeLibraries:
        [
            new ThirdPartyNoticeEntry("CTranslate2", "v4.9.2", "MIT", "Copyright OpenNMT", "https://github.com/OpenNMT/CTranslate2", NoticeCategory.NativeLibrary),
        ],
        Fonts:
        [
            new ThirdPartyNoticeEntry("Be Vietnam Pro", "Medium & SemiBold", "SIL OFL 1.1", "Copyright The Be Vietnam Pro Project Authors", "https://github.com/bettergui/BeVietnamPro", NoticeCategory.Font),
        ],
        Datasets:
        [
            new ThirdPartyNoticeEntry("VAIS-1000", "vi_VN-vais1000-medium", "CC BY 4.0", "VAIS-1000 Vietnamese Speech Synthesis Corpus", "https://ieee-dataport.org/documents/vais-1000-vietnamese-speech-synthesis-corpus", NoticeCategory.Dataset),
        ],
        FullLicenceTexts: "MIT License\nPermission is hereby granted, free of charge...",
        RawText: "# Third-party notices");

    [Fact]
    public void ViewModel_lists_every_catalog_model_with_licence_and_link()
    {
        ModelCatalog catalog = ModelCatalog.LoadDefault();
        var localizer = new Localizer();
        var provider = new FakeNoticesProvider(() => NoticesLoadResult.Loaded(SampleDocument(), "THIRD_PARTY_NOTICES.md"));
        var opener = new RecordingLinkOpener();

        using var vm = new AboutViewModel("0.1.0", catalog, provider, localizer, opener);

        Assert.Equal(catalog.Entries.Count, vm.Models.Count);
        foreach (ModelCatalogEntry expected in catalog.Entries)
        {
            AboutModelViewItem? actual = vm.Models.FirstOrDefault(m => string.Equals(m.Id, expected.Id, StringComparison.Ordinal));
            Assert.NotNull(actual);
            Assert.Equal(expected.Licence, actual!.Licence);
            Assert.Equal(expected.LicenceUrl, actual.LicenceUrl);
            Assert.Equal(expected.Attribution, actual.Attribution);
            Assert.Equal(expected.IsDefault, actual.IsDefault);
            Assert.False(string.IsNullOrWhiteSpace(actual.RoleLabel));
            Assert.True(Uri.TryCreate(actual.LicenceUrl, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttps);
        }
    }

    [Fact]
    public void Notices_are_lazy_loaded_only_when_page_requests_them()
    {
        var provider = new FakeNoticesProvider(() => NoticesLoadResult.Loaded(SampleDocument(), "THIRD_PARTY_NOTICES.md"));
        using var vm = new AboutViewModel("0.1.0", ModelCatalog.LoadDefault(), provider, new Localizer(), new RecordingLinkOpener());

        // RAM-light rule: constructing the VM performs zero file I/O.
        Assert.Equal(0, provider.LoadCalls);
        Assert.Equal(NoticesLoadState.Idle, vm.NoticesState);
        Assert.Empty(vm.Packages);

        vm.EnsureNoticesLoaded();

        Assert.Equal(1, provider.LoadCalls);
        Assert.Equal(NoticesLoadState.Loaded, vm.NoticesState);
        Assert.Equal(2, vm.Packages.Count);
        Assert.DoesNotContain(vm.Packages, p => p.Name == "xunit.v3");
        Assert.Single(vm.NativeLibraries);
        Assert.Single(vm.Fonts);
        Assert.Single(vm.Datasets);

        // Repeated calls do not re-read disk.
        vm.EnsureNoticesLoaded();
        Assert.Equal(1, provider.LoadCalls);

        // Explicit reload command re-reads disk.
        vm.ReloadNoticesCommand.Execute(null);
        Assert.Equal(2, provider.LoadCalls);
    }

    [Fact]
    public void Missing_or_unreadable_notices_surface_clear_state_while_keeping_catalog_and_privacy()
    {
        bool fail = true;
        var provider = new FakeNoticesProvider(() => fail
            ? NoticesLoadResult.Missing()
            : NoticesLoadResult.Loaded(SampleDocument(), "THIRD_PARTY_NOTICES.md"));
        var localizer = new Localizer();
        localizer.SetCulture("en");

        using var vm = new AboutViewModel("0.1.0", ModelCatalog.LoadDefault(), provider, localizer, new RecordingLinkOpener());
        vm.EnsureNoticesLoaded();

        Assert.True(vm.IsNoticesMissing);
        Assert.False(vm.IsNoticesError);
        Assert.NotEmpty(vm.Models);
        Assert.Equal(4, vm.PrivacyPoints.Count);
        Assert.Equal(4, vm.Links.Count);

        fail = false;
        vm.ReloadNoticesCommand.Execute(null);

        Assert.False(vm.IsNoticesMissing);
        Assert.Equal(NoticesLoadState.Loaded, vm.NoticesState);
        Assert.NotEmpty(vm.Packages);
    }

    [Fact]
    public void Error_loading_notices_exposes_localized_error_message_without_raw_exception_text()
    {
        var provider = new FakeNoticesProvider(() => NoticesLoadResult.Error("Internal IO exception detail"));
        var localizer = new Localizer();

        using var vm = new AboutViewModel("0.1.0", ModelCatalog.LoadDefault(), provider, localizer, new RecordingLinkOpener());
        vm.EnsureNoticesLoaded();

        Assert.True(vm.IsNoticesError);
        Assert.Equal(localizer.GetString(AboutViewModel.Area, "Notices_LoadError"), vm.NoticesErrorMessage);
        Assert.DoesNotContain("Internal IO exception detail", vm.NoticesErrorMessage, StringComparison.Ordinal);

        localizer.SetCulture("en");
        Assert.Equal(localizer.GetString(AboutViewModel.Area, "Notices_LoadError"), vm.NoticesErrorMessage);
        Assert.DoesNotContain("Internal IO exception detail", vm.NoticesErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Culture_switch_updates_localized_labels_and_ignores_out_of_order_stale_notifications()
    {
        var localizer = new Localizer();
        var pendingUiWork = new List<Action>();
        var provider = new FakeNoticesProvider(() => NoticesLoadResult.Loaded(SampleDocument(), "THIRD_PARTY_NOTICES.md"));

        using var vm = new AboutViewModel(
            "0.1.0",
            ModelCatalog.LoadDefault(),
            provider,
            localizer,
            new RecordingLinkOpener(),
            dispatchToUi: action => pendingUiWork.Add(action));

        Assert.Equal("Giới thiệu về SubFloat", vm.PageTitle);
        Assert.Equal("Giấy phép MIT", vm.AppLicence);

        // Trigger culture switch v1 (vi -> en), then v2 (en -> vi), and deliver callbacks OUT OF ORDER (v2 then v1).
        localizer.SetCulture("en"); // version 1
        localizer.SetCulture("vi"); // version 2

        Assert.Equal(2, pendingUiWork.Count);

        // Apply newer version 2 first, then stale version 1.
        pendingUiWork[1]();
        Assert.Equal("Giới thiệu về SubFloat", vm.PageTitle);

        pendingUiWork[0](); // stale version 1 must be ignored!
        Assert.Equal("Giới thiệu về SubFloat", vm.PageTitle);
        Assert.Equal("Giấy phép MIT", vm.AppLicence);

        // A newer switch v3 (vi -> en) applies normally.
        localizer.SetCulture("en");
        Assert.Equal(3, pendingUiWork.Count);
        pendingUiWork[2]();
        Assert.Equal("About SubFloat", vm.PageTitle);
        Assert.Equal("MIT License", vm.AppLicence);
    }

    [Fact]
    public void Dispose_unsubscribes_from_localizer_events()
    {
        var localizer = new Localizer();
        int dispatchCount = 0;
        var provider = new FakeNoticesProvider(() => NoticesLoadResult.Loaded(SampleDocument(), "THIRD_PARTY_NOTICES.md"));

        var vm = new AboutViewModel(
            "0.1.0",
            ModelCatalog.LoadDefault(),
            provider,
            localizer,
            new RecordingLinkOpener(),
            dispatchToUi: action =>
            {
                dispatchCount++;
                action();
            });

        vm.Dispose();
        localizer.SetCulture("en");

        Assert.Equal(0, dispatchCount);
    }

    [Fact]
    public void Detach_releases_culture_subscription_and_OnPageLoaded_reattaches_and_syncs()
    {
        var localizer = new Localizer();
        int dispatchCount = 0;
        var provider = new FakeNoticesProvider(() => NoticesLoadResult.Loaded(SampleDocument(), "THIRD_PARTY_NOTICES.md"));

        using var vm = new AboutViewModel(
            "0.1.0",
            ModelCatalog.LoadDefault(),
            provider,
            localizer,
            new RecordingLinkOpener(),
            dispatchToUi: action =>
            {
                dispatchCount++;
                action();
            },
            copyText: _ => { });

        vm.CopyVersionCommand.Execute(null);
        Assert.True(vm.IsVersionCopied);

        // Simulate WPF Unloaded: must stop receiving CultureChanged from singleton Localizer.
        vm.Detach();
        localizer.SetCulture("en");
        Assert.Equal(0, dispatchCount);

        // Simulate WPF Loaded on revisit: re-attaches, catches up to active culture, resets copy flag, lazy-loads notices.
        vm.OnPageLoaded();
        Assert.Equal("About SubFloat", vm.PageTitle);
        Assert.False(vm.IsVersionCopied);
        Assert.Equal(NoticesLoadState.Loaded, vm.NoticesState);
        Assert.Equal(1, provider.LoadCalls);

        // Subsequent culture switches flow again.
        localizer.SetCulture("vi");
        Assert.Equal(1, dispatchCount);
        Assert.Equal("Giới thiệu về SubFloat", vm.PageTitle);
    }

    [Fact]
    public void Filtering_matches_models_packages_fonts_datasets_and_clear_restores_all()
    {
        var provider = new FakeNoticesProvider(() => NoticesLoadResult.Loaded(SampleDocument(), "THIRD_PARTY_NOTICES.md"));
        using var vm = new AboutViewModel("0.1.0", ModelCatalog.LoadDefault(), provider, new Localizer(), new RecordingLinkOpener());
        vm.EnsureNoticesLoaded();

        vm.FilterText = "vietnam";
        Assert.Single(vm.FilteredFonts);
        Assert.Empty(vm.FilteredPackages);
        Assert.False(vm.HasNoFilterMatches);

        vm.FilterText = "no-such-package-xyz-999";
        Assert.Empty(vm.FilteredModels);
        Assert.Empty(vm.FilteredPackages);
        Assert.Empty(vm.FilteredFonts);
        Assert.Empty(vm.FilteredNativeLibraries);
        Assert.Empty(vm.FilteredDatasets);
        Assert.True(vm.HasNoFilterMatches);
        Assert.Contains("no-such-package-xyz-999", vm.NoMatchesMessage, StringComparison.Ordinal);

        vm.ClearFilterCommand.Execute(null);
        Assert.Equal(string.Empty, vm.FilterText);
        Assert.False(vm.HasNoFilterMatches);
        Assert.Equal(2, vm.FilteredPackages.Count);
    }

    [Fact]
    public void OpenLink_validates_https_and_surfaces_localized_errors_without_raw_exception_text()
    {
        var opener = new RecordingLinkOpener();
        var provider = new FakeNoticesProvider(() => NoticesLoadResult.Loaded(SampleDocument(), "THIRD_PARTY_NOTICES.md"));
        var localizer = new Localizer();

        using var vm = new AboutViewModel(
            "0.1.0",
            ModelCatalog.LoadDefault(),
            provider,
            localizer,
            opener,
            copyText: _ => throw new InvalidOperationException("Raw clipboard failure"));
        vm.EnsureNoticesLoaded();

        vm.OpenLinkCommand.Execute("https://github.com/hanphanr1/subfloat");
        Assert.Equal(["https://github.com/hanphanr1/subfloat"], opener.OpenedUrls);
        Assert.Equal(string.Empty, vm.LinkErrorMessage);

        // Non-HTTPS link shows localized Link_NotHttps in vi, then updates to en on culture switch.
        vm.OpenLinkCommand.Execute("javascript:alert(1)");
        Assert.Single(opener.OpenedUrls);
        Assert.Equal(localizer.GetString(AboutViewModel.Area, "Link_NotHttps"), vm.LinkErrorMessage);
        Assert.DoesNotContain("Only HTTPS", vm.LinkErrorMessage, StringComparison.Ordinal);

        localizer.SetCulture("en");
        Assert.Equal(localizer.GetString(AboutViewModel.Area, "Link_NotHttps"), vm.LinkErrorMessage);

        // Opener exception shows localized Link_OpenError without raw ex.Message.
        opener.ThrowOnOpen = new InvalidOperationException("No browser registered");
        vm.OpenLinkCommand.Execute("https://spdx.org/licenses/MIT.html");
        Assert.Equal(localizer.GetString(AboutViewModel.Area, "Link_OpenError"), vm.LinkErrorMessage);
        Assert.DoesNotContain("No browser registered", vm.LinkErrorMessage, StringComparison.Ordinal);

        // Notices file open error shows localized Notices_OpenFileError.
        vm.OpenNoticesFileCommand.Execute(null);
        Assert.Equal(localizer.GetString(AboutViewModel.Area, "Notices_OpenFileError"), vm.LinkErrorMessage);
        Assert.DoesNotContain("No browser registered", vm.LinkErrorMessage, StringComparison.Ordinal);

        // Clipboard error shows localized Copy_Failed (not link error) and does not set IsVersionCopied.
        vm.CopyVersionCommand.Execute(null);
        Assert.False(vm.IsVersionCopied);
        Assert.Equal(localizer.GetString(AboutViewModel.Area, "Copy_Failed"), vm.LinkErrorMessage);
        Assert.DoesNotContain("Raw clipboard failure", vm.LinkErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void CopyVersion_resets_on_filter_change_and_toggle_full_licences_updates_state()
    {
        string? copied = null;
        var provider = new FakeNoticesProvider(() => NoticesLoadResult.Loaded(SampleDocument(), "THIRD_PARTY_NOTICES.md"));
        using var vm = new AboutViewModel(
            "0.1.0+abc1234",
            ModelCatalog.LoadDefault(),
            provider,
            new Localizer(),
            new RecordingLinkOpener(),
            copyText: text => copied = text);
        vm.EnsureNoticesLoaded();

        Assert.False(vm.IsVersionCopied);
        vm.CopyVersionCommand.Execute(null);
        Assert.Equal("0.1.0+abc1234", copied);
        Assert.True(vm.IsVersionCopied);

        vm.FilterText = "wpf";
        Assert.False(vm.IsVersionCopied);

        Assert.False(vm.IsFullLicenceTextExpanded);
        vm.ToggleFullLicenceTextsCommand.Execute(null);
        Assert.True(vm.IsFullLicenceTextExpanded);
        Assert.Contains("MIT License", vm.FullLicenceText, StringComparison.Ordinal);
    }

    private sealed class FakeNoticesProvider(Func<NoticesLoadResult> loader) : IThirdPartyNoticesProvider
    {
        public int LoadCalls { get; private set; }

        public NoticesLoadResult Load()
        {
            LoadCalls++;
            return loader();
        }
    }

    private sealed class RecordingLinkOpener : IAboutLinkOpener
    {
        public List<string> OpenedUrls { get; } = [];

        public List<string> OpenedFiles { get; } = [];

        public Exception? ThrowOnOpen { get; set; }

        public void OpenExternalUrl(string url)
        {
            if (ThrowOnOpen is not null)
            {
                throw ThrowOnOpen;
            }

            OpenedUrls.Add(url);
        }

        public void OpenLocalNoticesFile(string filePath)
        {
            if (ThrowOnOpen is not null)
            {
                throw ThrowOnOpen;
            }

            OpenedFiles.Add(filePath);
        }
    }
}
