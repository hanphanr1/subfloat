using System.Globalization;
using System.IO;
using System.Reflection;
using SubFloat.App.Features.Shell;
using SubFloat.App.Features.TranslationPreferences;
using SubFloat.App.Infrastructure.Secrets;
using SubFloat.App.Tests.Infrastructure;
using SubFloat.App.Tests.Infrastructure.Secrets;
using SubFloat.App.Tests.Shell;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.TranslationPreferences;

public sealed class TranslationSettingsViewModelTests
{
    private const string SampleKey = "fixture.page.key.0123456789.not-real";
    private const string RemoteUrl = "https://api.example.test/v1";
    private const string OtherRemoteUrl = "https://other.example.test/v1";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private sealed class Harness : IDisposable
    {
        public Harness(AppSettings? settings = null, ISecretStore? secrets = null, string culture = "en")
        {
            Controller = new FakeShellController(settings);
            Localizer = new Localizer();
            Localizer.SetCulture(culture);
            Secrets = secrets ?? new InMemorySecretStore();
            Tester = new ScriptedConnectionTester();
            Time = new FakeTimerTimeProvider();
            Dispatcher = new InlineUiDispatcher();
            ViewModel = new TranslationSettingsViewModel(Controller, Localizer, Secrets, Tester, Dispatcher, Time);
        }

        public FakeShellController Controller { get; }

        public Localizer Localizer { get; }

        public ISecretStore Secrets { get; }

        public ScriptedConnectionTester Tester { get; }

        public FakeTimerTimeProvider Time { get; }

        public InlineUiDispatcher Dispatcher { get; }

        public TranslationSettingsViewModel ViewModel { get; }

        public TranslationSettings Persisted => Controller.CurrentSettings.Translation;

        public async Task<Harness> LoadedAsync()
        {
            await ViewModel.LoadAsync().WaitAsync(Bound, TestContext.Current.CancellationToken);
            return this;
        }

        public void Dispose() => ViewModel.Dispose();
    }

    private static AppSettings RemoteSettings(string url, bool consent, TranslationProvider provider = TranslationProvider.OpenAiCompatible)
    {
        var settings = new AppSettings();
        settings.Translation.Provider = provider;
        settings.Translation.Endpoint.BaseUrl = url;
        settings.Translation.Endpoint.Model = "fictional-model";
        settings.Translation.ConsentGiven = consent;
        return settings;
    }

    // ---------------------------------------------------------------- Default Local realtime & demoted MiniMax copy

    [Fact]
    public async Task Default_settings_select_local_realtime_and_label_minimax_slow_not_realtime()
    {
        using Harness vi = await new Harness(culture: "vi").LoadedAsync();
        Assert.True(vi.ViewModel.IsLocalSelected);
        Assert.False(vi.ViewModel.IsRemoteSelected);
        Assert.Contains("chậm, không realtime", vi.ViewModel.Copy.BadgeSlowNotRealtime, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("chậm, không realtime", vi.ViewModel.Copy.PresetMiniMax, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("không realtime", vi.ViewModel.Copy.ProviderRemote, StringComparison.OrdinalIgnoreCase);

        using Harness en = await new Harness(culture: "en").LoadedAsync();
        Assert.True(en.ViewModel.IsLocalSelected);
        Assert.False(en.ViewModel.IsRemoteSelected);
        Assert.Contains("slow, not realtime", en.ViewModel.Copy.BadgeSlowNotRealtime, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("slow, not realtime", en.ViewModel.Copy.PresetMiniMax, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not realtime", en.ViewModel.Copy.ProviderRemote, StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------- API key: never bound back, "saved" state only

    [Fact]
    public async Task Load_shows_saved_key_state_without_exposing_the_value()
    {
        var secrets = new InMemorySecretStore();
        secrets.Set(SecretNames.TranslationApiKey, new Secret(SampleKey));
        using Harness h = await new Harness(secrets: secrets).LoadedAsync();

        Assert.True(h.ViewModel.IsKeySaved);
        Assert.Equal(h.Localizer["Translation", "Key_StatusSaved"], h.ViewModel.KeyStatusText);
        AssertNoExposure(h.ViewModel, SampleKey);
    }

    [Fact]
    public async Task Saving_a_key_stores_it_shows_saved_and_never_keeps_the_value_on_the_view_model()
    {
        using Harness h = await new Harness().LoadedAsync();
        Assert.False(h.ViewModel.IsKeySaved);
        Assert.Equal(h.Localizer["Translation", "Key_StatusNotSet"], h.ViewModel.KeyStatusText);

        bool saved = await h.ViewModel.SaveApiKeyAsync("  " + SampleKey + "  ").WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.True(saved);
        Assert.True(h.Secrets.TryGet(SecretNames.TranslationApiKey, out Secret? secret));
        Assert.Equal(SampleKey, secret!.Reveal());
        Assert.True(h.ViewModel.IsKeySaved);
        Assert.Equal(1, h.Controller.OnlineKeyChanges);
        Assert.Equal(string.Empty, h.ViewModel.KeyError);
        AssertNoExposure(h.ViewModel, SampleKey);
        Assert.DoesNotContain(SampleKey, SettingsJson.Serialize(h.Controller.CurrentSettings), StringComparison.Ordinal);
        Assert.Equal(0, h.Controller.UpdateSettingsCount);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("key with space")]
    [InlineData("key\twith-tab")]
    [InlineData("key-non-ascii-ké")]
    public async Task Invalid_keys_are_rejected_with_copy_and_nothing_is_stored(string raw)
    {
        using Harness h = await new Harness().LoadedAsync();

        bool saved = await h.ViewModel.SaveApiKeyAsync(raw).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.False(saved);
        Assert.False(h.Secrets.Contains(SecretNames.TranslationApiKey));
        Assert.NotEqual(string.Empty, h.ViewModel.KeyError);
        Assert.False(h.ViewModel.IsKeySaved);
    }

    [Fact]
    public async Task Too_long_key_is_rejected()
    {
        using Harness h = await new Harness().LoadedAsync();

        bool saved = await h.ViewModel.SaveApiKeyAsync(new string('k', TranslationInputRules.MaxKeyChars + 1)).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.False(saved);
        Assert.Equal(h.Localizer["Translation", "Key_ErrorTooLong"], h.ViewModel.KeyError);
    }

    [Fact]
    public async Task Store_failure_shows_generic_copy_and_never_the_exception_message()
    {
        using Harness h = await new Harness(secrets: new FailingSecretStore()).LoadedAsync();

        bool saved = await h.ViewModel.SaveApiKeyAsync(SampleKey).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.False(saved);
        Assert.Equal(h.Localizer["Translation", "Key_SaveFailed"], h.ViewModel.KeyError);
        AssertNoExposure(h.ViewModel, SampleKey);
    }

    [Fact]
    public async Task Removing_the_key_deletes_the_secret_file_and_shows_not_set()
    {
        using var dir = new TestTempDirectory();
        string file = dir.Combine("secrets.dat");
        var store = new FileSecretStore(file, new FileSecretStoreTests.ReversibleTestProtector());
        using Harness h = await new Harness(secrets: store).LoadedAsync();
        await h.ViewModel.SaveApiKeyAsync(SampleKey).WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.True(File.Exists(file));

        await h.ViewModel.RemoveKeyCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.False(File.Exists(file));
        Assert.Equal(2, h.Controller.OnlineKeyChanges);
        Assert.False(h.ViewModel.IsKeySaved);
        Assert.Equal(h.Localizer["Translation", "Key_StatusNotSet"], h.ViewModel.KeyStatusText);
        Assert.False(h.ViewModel.RemoveKeyCommand.CanExecute(null));
    }

    [Fact]
    public async Task Slow_first_key_check_never_overwrites_a_newer_save()
    {
        var store = new GatedSecretStore { HoldFirstContains = true };
        using var h = new Harness(secrets: store);
        Task load = h.ViewModel.LoadAsync();
        await store.FirstContainsEntered.WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.True(await h.ViewModel.SaveApiKeyAsync(SampleKey).WaitAsync(Bound, TestContext.Current.CancellationToken));
        Assert.True(h.ViewModel.IsKeySaved);

        store.ReleaseFirstContains();
        await load.WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.True(h.ViewModel.IsKeySaved);
        Assert.Equal(h.Localizer["Translation", "Key_StatusSaved"], h.ViewModel.KeyStatusText);
    }

    [Fact]
    public async Task Failed_save_keeps_showing_a_key_that_is_still_stored()
    {
        var secrets = new InMemorySecretStore();
        secrets.Set(SecretNames.TranslationApiKey, new Secret(SampleKey));
        var store = new GatedSecretStore(secrets) { FailWrites = true };
        using Harness h = await new Harness(secrets: store).LoadedAsync();

        Assert.False(await h.ViewModel.SaveApiKeyAsync("fixture.other.key.not-real").WaitAsync(Bound, TestContext.Current.CancellationToken));

        Assert.True(h.ViewModel.IsKeySaved);
        Assert.Equal(h.Localizer["Translation", "Key_SaveFailed"], h.ViewModel.KeyError);
    }

    [Fact]
    public async Task Switching_the_key_slot_reads_the_new_slot_off_the_calling_thread()
    {
        var secrets = new InMemorySecretStore();
        secrets.Set(SecretNames.MiniMaxApiKey, new Secret(SampleKey));
        var store = new GatedSecretStore(secrets);
        using Harness h = await new Harness(secrets: store).LoadedAsync();
        Assert.False(h.ViewModel.IsKeySaved);

        AppSettings settings = h.Controller.CurrentSettings;
        settings.Translation.Provider = TranslationProvider.OpenAiCompatible;
        settings.Translation.ConsentGiven = true;
        settings.Translation.Endpoint.Preset = RemoteTranslationPreset.MiniMax;
        settings.Translation.Endpoint.BaseUrl = RemoteTranslationPresets.MiniMaxDefaultBaseUrl;
        settings.Translation.Endpoint.Model = RemoteTranslationPresets.MiniMaxDefaultModel;
        settings.Translation.Endpoint.UseDedicatedMiniMaxAccount = true;
        store.HoldFirstContains = true;

        // Returns while the store read is still held: the read never runs on the settings callback.
        h.Controller.PublishSettingsSnapshot(h.Controller.SettingsVersion + 100, settings);
        await store.FirstContainsEntered.WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.False(h.ViewModel.IsKeySaved);

        store.ReleaseFirstContains();
        string savedText = h.Localizer["Translation", "Key_StatusSaved"];
        Assert.True(SpinWait.SpinUntil(() => h.ViewModel.IsKeySaved && h.ViewModel.KeyStatusText == savedText, Bound));
    }

    [Fact]
    public async Task A_stale_load_does_not_overwrite_the_key_state_of_a_newer_key_slot()
    {
        var secrets = new InMemorySecretStore();
        secrets.Set(SecretNames.MiniMaxApiKey, new Secret(SampleKey));
        var store = new GatedSecretStore(secrets) { HoldFirstContains = true };
        var settings = new AppSettings();
        settings.Translation.Provider = TranslationProvider.OpenAiCompatible;
        settings.Translation.ConsentGiven = true;
        settings.Translation.Endpoint.Preset = RemoteTranslationPreset.MiniMax;
        settings.Translation.Endpoint.BaseUrl = RemoteTranslationPresets.MiniMaxDefaultBaseUrl;
        settings.Translation.Endpoint.Model = RemoteTranslationPresets.MiniMaxDefaultModel;
        settings.Translation.Endpoint.UseDedicatedMiniMaxAccount = true;
        using var h = new Harness(settings, store);

        Task load = h.ViewModel.LoadAsync();
        await store.FirstContainsEntered.WaitAsync(Bound, TestContext.Current.CancellationToken);
        h.Controller.PublishSettingsSnapshot(h.Controller.SettingsVersion + 100, new AppSettings());
        store.ReleaseFirstContains();
        await load.WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.False(h.ViewModel.IsMiniMaxPresetSelected);
        Assert.False(h.ViewModel.IsKeySaved);
    }

    [Fact]
    public async Task Load_after_the_controller_is_disposed_completes_quietly()
    {
        using var vm = new TranslationSettingsViewModel(
            new DisposedShellController(), new Localizer(), new InMemorySecretStore(), new ScriptedConnectionTester(), new InlineUiDispatcher(), new FakeTimerTimeProvider());

        await vm.LoadAsync().WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.False(vm.IsKeySaved);
    }

    [Fact]
    public async Task View_model_ToString_is_constant()
    {
        using Harness h = await new Harness().LoadedAsync();
        await h.ViewModel.SaveApiKeyAsync(SampleKey).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(nameof(TranslationSettingsViewModel), h.ViewModel.ToString());
    }

    // ---------------------------------------------------------------- consent and remote indicator

    [Theory]
    [InlineData("http://localhost:11434/v1")]
    [InlineData("http://127.0.0.1:1234/v1")]
    [InlineData("http://127.8.9.10:1234/v1")]
    [InlineData("http://[::1]:8080/v1")]
    public async Task Loopback_endpoint_is_activated_without_a_dialog_and_shows_no_remote_indicator(string url)
    {
        using Harness h = await new Harness().LoadedAsync();
        await h.ViewModel.SelectRemoteCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);
        h.ViewModel.EndpointUrl = url;
        h.ViewModel.EndpointModel = "local-model";

        await h.ViewModel.SaveEndpointCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.False(h.ViewModel.IsConsentDialogOpen);
        Assert.Equal(TranslationProvider.OpenAiCompatible, h.Persisted.Provider);
        Assert.Equal(url, h.Persisted.Endpoint.BaseUrl);
        Assert.Equal("local-model", h.Persisted.Endpoint.Model);
        Assert.True(h.Persisted.ConsentGiven, "The pipeline only uses a remote translator with ConsentGiven set.");
        Assert.False(h.ViewModel.IsRemoteIndicatorVisible);
        Assert.False(RemoteEndpointPolicy.IsNonLoopbackRemoteActive(h.Persisted));
    }

    [Fact]
    public async Task Non_loopback_endpoint_needs_consent_once_and_shows_the_remote_indicator_afterwards()
    {
        using Harness h = await new Harness().LoadedAsync();
        await h.ViewModel.SelectRemoteCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);
        h.ViewModel.EndpointUrl = RemoteUrl;
        h.ViewModel.EndpointModel = "fictional-model";

        await h.ViewModel.SaveEndpointCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.True(h.ViewModel.IsConsentDialogOpen);
        Assert.Contains("api.example.test", h.ViewModel.ConsentTitle, StringComparison.Ordinal);
        Assert.Equal(0, h.Controller.UpdateSettingsCount);
        Assert.Equal(TranslationProvider.Local, h.Persisted.Provider);
        Assert.False(h.ViewModel.IsRemoteIndicatorVisible);

        await h.ViewModel.AcceptConsentCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.False(h.ViewModel.IsConsentDialogOpen);
        Assert.Equal(1, h.Controller.UpdateSettingsCount);
        Assert.Equal(TranslationProvider.OpenAiCompatible, h.Persisted.Provider);
        Assert.Equal(RemoteUrl, h.Persisted.Endpoint.BaseUrl);
        Assert.True(h.Persisted.ConsentGiven);
        Assert.True(h.ViewModel.IsRemoteIndicatorVisible);
        Assert.Contains("api.example.test", h.ViewModel.RemoteIndicatorText, StringComparison.Ordinal);
        Assert.True(RemoteEndpointPolicy.IsNonLoopbackRemoteActive(h.Persisted));

        // Same host, new path and model: no second dialog.
        h.ViewModel.EndpointUrl = "https://api.example.test/v2";
        h.ViewModel.EndpointModel = "fictional-model-2";
        await h.ViewModel.SaveEndpointCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.False(h.ViewModel.IsConsentDialogOpen);
        Assert.Equal("https://api.example.test/v2", h.Persisted.Endpoint.BaseUrl);
        Assert.Equal("fictional-model-2", h.Persisted.Endpoint.Model);
        Assert.True(h.ViewModel.IsRemoteIndicatorVisible);
    }

    [Fact]
    public async Task Declining_consent_saves_nothing_and_keeps_the_local_translator()
    {
        using Harness h = await new Harness().LoadedAsync();
        await h.ViewModel.SelectRemoteCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);
        h.ViewModel.EndpointUrl = RemoteUrl;
        h.ViewModel.EndpointModel = "fictional-model";
        await h.ViewModel.SaveEndpointCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        h.ViewModel.DeclineConsentCommand.Execute(null);

        Assert.False(h.ViewModel.IsConsentDialogOpen);
        Assert.Equal(0, h.Controller.UpdateSettingsCount);
        Assert.Equal(TranslationProvider.Local, h.Persisted.Provider);
        Assert.Equal(string.Empty, h.Persisted.Endpoint.BaseUrl);
        Assert.False(h.ViewModel.IsRemoteIndicatorVisible);
        Assert.Equal(h.Localizer["Translation", "Endpoint_NotSavedConsent"], h.ViewModel.EndpointStatusText);
        Assert.True(h.ViewModel.HasUnsavedEndpointChanges);
    }

    [Fact]
    public async Task Changing_to_a_new_non_loopback_host_asks_again_and_keeps_the_old_host_until_accepted()
    {
        using Harness h = await new Harness(RemoteSettings(RemoteUrl, consent: true)).LoadedAsync();
        Assert.True(h.ViewModel.IsRemoteIndicatorVisible);

        h.ViewModel.EndpointUrl = OtherRemoteUrl;
        await h.ViewModel.SaveEndpointCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.True(h.ViewModel.IsConsentDialogOpen);
        Assert.Contains("other.example.test", h.ViewModel.ConsentTitle, StringComparison.Ordinal);
        Assert.Equal(RemoteUrl, h.Persisted.Endpoint.BaseUrl);

        h.ViewModel.DeclineConsentCommand.Execute(null);
        Assert.Equal(RemoteUrl, h.Persisted.Endpoint.BaseUrl);

        await h.ViewModel.SaveEndpointCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);
        await h.ViewModel.AcceptConsentCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Equal(OtherRemoteUrl, h.Persisted.Endpoint.BaseUrl);
        Assert.True(h.Persisted.ConsentGiven);
        Assert.Contains("other.example.test", h.ViewModel.RemoteIndicatorText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Port_change_asks_again_and_the_dialog_and_indicator_show_the_port()
    {
        using Harness h = await new Harness(RemoteSettings(RemoteUrl, consent: true)).LoadedAsync();

        h.ViewModel.EndpointUrl = "https://api.example.test:8443/v1";
        await h.ViewModel.SaveEndpointCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.True(h.ViewModel.IsConsentDialogOpen);
        Assert.Contains("api.example.test:8443", h.ViewModel.ConsentTitle, StringComparison.Ordinal);

        await h.ViewModel.AcceptConsentCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Contains("api.example.test:8443", h.ViewModel.RemoteIndicatorText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://api.example.test/v1", "api.example.test")]
    [InlineData("https://api.example.test:443/v1", "api.example.test")]
    [InlineData("http://api.example.test:80/v1", "api.example.test")]
    [InlineData("https://api.example.test:8443/v1", "api.example.test:8443")]
    [InlineData("http://192.168.1.10:8080/v1", "192.168.1.10:8080")]
    [InlineData("http://[fd00::1]:8080/v1", "[fd00::1]:8080")]
    [InlineData("not a url", "")]
    [InlineData(null, "")]
    public void Host_for_display_includes_a_non_default_port(string? url, string expected) =>
        Assert.Equal(expected, TranslationInputRules.HostOf(url));

    [Fact]
    public async Task Moving_from_a_loopback_endpoint_to_a_remote_host_asks_for_consent()
    {
        using Harness h = await new Harness(RemoteSettings("http://localhost:11434/v1", consent: true)).LoadedAsync();

        h.ViewModel.EndpointUrl = RemoteUrl;
        await h.ViewModel.SaveEndpointCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.True(h.ViewModel.IsConsentDialogOpen);
        Assert.Equal("http://localhost:11434/v1", h.Persisted.Endpoint.BaseUrl);
    }

    [Fact]
    public async Task Provider_switch_applies_live_through_the_controller_without_a_second_dialog()
    {
        using Harness h = await new Harness(RemoteSettings(RemoteUrl, consent: true, TranslationProvider.Local)).LoadedAsync();
        Assert.True(h.ViewModel.IsLocalSelected);
        Assert.False(h.ViewModel.IsRemoteIndicatorVisible);
        long before = h.Controller.SettingsVersion;

        await h.ViewModel.SelectRemoteCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.False(h.ViewModel.IsConsentDialogOpen);
        Assert.Equal(TranslationProvider.OpenAiCompatible, h.Persisted.Provider);
        Assert.True(h.ViewModel.IsRemoteSelected);
        Assert.True(h.ViewModel.IsRemoteIndicatorVisible);
        Assert.Equal(before + 1, h.Controller.SettingsVersion);

        await h.ViewModel.SelectLocalCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(TranslationProvider.Local, h.Persisted.Provider);
        Assert.True(h.ViewModel.IsLocalSelected);
        Assert.False(h.ViewModel.IsRemoteIndicatorVisible);
        Assert.Equal(RemoteUrl, h.Persisted.Endpoint.BaseUrl);
        Assert.Equal(before + 2, h.Controller.SettingsVersion);
    }

    [Fact]
    public async Task Selecting_remote_with_a_saved_but_unconsented_remote_endpoint_opens_the_dialog()
    {
        using Harness h = await new Harness(RemoteSettings(RemoteUrl, consent: false, TranslationProvider.Local)).LoadedAsync();

        await h.ViewModel.SelectRemoteCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.True(h.ViewModel.IsConsentDialogOpen);
        Assert.Equal(TranslationProvider.Local, h.Persisted.Provider);
    }

    [Fact]
    public async Task Selecting_remote_without_an_endpoint_only_shows_the_form()
    {
        using Harness h = await new Harness().LoadedAsync();

        await h.ViewModel.SelectRemoteCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.True(h.ViewModel.IsRemoteSelected);
        Assert.False(h.ViewModel.IsConsentDialogOpen);
        Assert.Equal(0, h.Controller.UpdateSettingsCount);
        Assert.Equal(TranslationProvider.Local, h.Persisted.Provider);
    }

    [Theory]
    [InlineData("", "m", "Endpoint_ErrorRequired")]
    [InlineData("ftp://files.example.test/v1", "m", "Endpoint_ErrorInvalid")]
    [InlineData("https://user:pass@api.example.test/v1", "m", "Endpoint_ErrorInvalid")]
    [InlineData("https://api.example.test/v1?api_key=abc", "m", "Endpoint_ErrorInvalid")]
    [InlineData("not a url", "m", "Endpoint_ErrorInvalid")]
    [InlineData("https://api.example.test/v1", "", "Endpoint_ErrorModel")]
    public async Task Invalid_endpoint_input_is_refused_before_any_dialog_or_write(string url, string model, string errorKey)
    {
        using Harness h = await new Harness().LoadedAsync();
        await h.ViewModel.SelectRemoteCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);
        h.ViewModel.EndpointUrl = url;
        h.ViewModel.EndpointModel = model;

        await h.ViewModel.SaveEndpointCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(h.Localizer["Translation", errorKey], h.ViewModel.EndpointError);
        Assert.False(h.ViewModel.IsConsentDialogOpen);
        Assert.Equal(0, h.Controller.UpdateSettingsCount);
    }

    [Fact]
    public async Task Plain_http_to_a_non_loopback_host_shows_the_https_note()
    {
        using Harness h = await new Harness().LoadedAsync();

        h.ViewModel.EndpointUrl = "http://api.example.test/v1";
        Assert.Equal(h.Localizer["Translation", "Endpoint_HttpNote"], h.ViewModel.EndpointHint);

        h.ViewModel.EndpointUrl = "http://localhost:11434/v1";
        Assert.Equal(string.Empty, h.ViewModel.EndpointHint);

        h.ViewModel.EndpointUrl = RemoteUrl;
        Assert.Equal(string.Empty, h.ViewModel.EndpointHint);
    }

    // ---------------------------------------------------------------- test connection

    [Theory]
    [InlineData(ConnectionTestState.Ok, "Test_Ok")]
    [InlineData(ConnectionTestState.KeyRejected, "Test_KeyRejected")]
    [InlineData(ConnectionTestState.HttpRefused, "Test_HttpRefused")]
    [InlineData(ConnectionTestState.NetworkError, "Test_NetworkError")]
    [InlineData(ConnectionTestState.InvalidEndpoint, "Test_InvalidEndpoint")]
    [InlineData(ConnectionTestState.EndpointError, "Test_EndpointError")]
    [InlineData(ConnectionTestState.Timeout, "Test_Timeout")]
    [InlineData(ConnectionTestState.ModelNotFound, "Test_ModelNotFound")]
    [InlineData(ConnectionTestState.InsufficientBalance, "Test_InsufficientBalance")]
    [InlineData(ConnectionTestState.RateLimited, "Test_RateLimited")]
    public async Task Test_connection_reports_each_outcome_with_its_own_copy(ConnectionTestState outcome, string key)
    {
        using Harness h = await new Harness(RemoteSettings(RemoteUrl, consent: true)).LoadedAsync();
        h.Tester.Outcome = outcome;

        await h.ViewModel.TestConnectionCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(outcome, h.ViewModel.ConnectionState);
        Assert.False(h.ViewModel.IsTesting);
        string expected = h.Localizer.Format("Translation", key, (int)TranslationSettingsViewModel.TestTimeout.TotalSeconds);
        Assert.Equal(expected, h.ViewModel.ConnectionStatusText);
        Assert.Equal(outcome == ConnectionTestState.Ok, h.ViewModel.IsConnectionOk);
        Assert.Equal(outcome != ConnectionTestState.Ok, h.ViewModel.IsConnectionProblem);
    }

    [Fact]
    public void Every_test_outcome_has_distinct_copy_in_both_languages()
    {
        foreach (string culture in new[] { "en", "vi" })
        {
            var localizer = new Localizer();
            localizer.SetCulture(culture);
            string[] texts = Enum.GetValues<ConnectionTestState>()
                .Where(s => s != ConnectionTestState.Idle)
                .Select(s => TranslationSettingsViewModel.DescribeConnectionState(localizer, s))
                .ToArray();

            Assert.All(texts, t => Assert.False(string.IsNullOrWhiteSpace(t)));
            Assert.Equal(texts.Length, texts.Distinct(StringComparer.Ordinal).Count());
        }
    }

    [Fact]
    public async Task Test_connection_probes_the_saved_endpoint_and_never_passes_the_key()
    {
        var secrets = new InMemorySecretStore();
        secrets.Set(SecretNames.TranslationApiKey, new Secret(SampleKey));
        using Harness h = await new Harness(RemoteSettings(RemoteUrl, consent: true), secrets).LoadedAsync();
        Assert.True(h.ViewModel.CanTestConnection);

        await h.ViewModel.TestConnectionCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.True(h.Tester.Requests.TryDequeue(out ConnectionTestRequest? request));
        Assert.Equal(RemoteUrl, request!.BaseUrl);
        Assert.Equal("fictional-model", request.Model);
        Assert.DoesNotContain(SampleKey, request.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, h.Controller.UpdateSettingsCount);
    }

    [Fact]
    public async Task Unsaved_address_cannot_be_tested_so_the_key_never_reaches_an_unconsented_host()
    {
        var secrets = new InMemorySecretStore();
        secrets.Set(SecretNames.TranslationApiKey, new Secret(SampleKey));
        using Harness h = await new Harness(RemoteSettings(RemoteUrl, consent: true), secrets).LoadedAsync();

        h.ViewModel.EndpointUrl = "https://unconsented.example.test/v1";

        Assert.False(h.ViewModel.CanTestConnection);
        Assert.False(h.ViewModel.TestConnectionCommand.CanExecute(null));
        Assert.Equal(h.Localizer["Translation", "Test_SaveFirst"], h.ViewModel.TestBlockedHint);
        await h.ViewModel.TestConnectionCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Empty(h.Tester.Requests);

        h.ViewModel.EndpointUrl = RemoteUrl;
        Assert.True(h.ViewModel.TestConnectionCommand.CanExecute(null));
        Assert.Equal(string.Empty, h.ViewModel.TestBlockedHint);
    }

    [Fact]
    public async Task Saved_remote_endpoint_without_consent_cannot_be_tested()
    {
        using Harness h = await new Harness(RemoteSettings(RemoteUrl, consent: false, TranslationProvider.Local)).LoadedAsync();

        Assert.False(h.ViewModel.CanTestConnection);
        await h.ViewModel.TestConnectionCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Empty(h.Tester.Requests);
    }

    [Fact]
    public async Task Nothing_saved_means_nothing_to_test()
    {
        using Harness h = await new Harness().LoadedAsync();

        Assert.False(h.ViewModel.CanTestConnection);
        await h.ViewModel.TestConnectionCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Empty(h.Tester.Requests);
        Assert.Equal(ConnectionTestState.Idle, h.ViewModel.ConnectionState);
    }

    [Fact]
    public async Task Loopback_endpoint_can_be_tested_right_after_saving()
    {
        using Harness h = await new Harness().LoadedAsync();
        h.ViewModel.EndpointUrl = "http://localhost:11434/v1";
        h.ViewModel.EndpointModel = "local-model";
        Assert.False(h.ViewModel.CanTestConnection);

        await h.ViewModel.SaveEndpointCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.True(h.ViewModel.CanTestConnection);
        await h.ViewModel.TestConnectionCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Single(h.Tester.Requests);
    }

    [Fact]
    public async Task Test_connection_times_out_on_fake_time_and_cancels_the_probe()
    {
        using Harness h = await new Harness(RemoteSettings(RemoteUrl, consent: true)).LoadedAsync();
        h.Tester.Hang = true;

        Task run = h.ViewModel.TestConnectionCommand.ExecuteAsync(null);
        await h.Tester.Started.WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.True(h.ViewModel.IsTesting);
        Assert.Equal(ConnectionTestState.Testing, h.ViewModel.ConnectionState);

        h.Time.Advance(TranslationSettingsViewModel.TestTimeout - TimeSpan.FromMilliseconds(1));
        Assert.False(run.IsCompleted);
        h.Time.Advance(TimeSpan.FromMilliseconds(1));
        await run.WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(ConnectionTestState.Timeout, h.ViewModel.ConnectionState);
        Assert.True(h.Tester.LastToken.IsCancellationRequested);
        Assert.False(h.ViewModel.IsTesting);
        Assert.Equal(0, h.Time.ActiveTimerCount);
    }

    [Fact]
    public async Task Stop_test_cancels_and_reports_stopped()
    {
        using Harness h = await new Harness(RemoteSettings(RemoteUrl, consent: true)).LoadedAsync();
        h.Tester.Hang = true;
        Task run = h.ViewModel.TestConnectionCommand.ExecuteAsync(null);
        await h.Tester.Started.WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.True(h.ViewModel.CancelTestCommand.CanExecute(null));

        h.ViewModel.CancelTestCommand.Execute(null);
        await run.WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(ConnectionTestState.Cancelled, h.ViewModel.ConnectionState);
        Assert.True(h.Tester.LastToken.IsCancellationRequested);
    }

    [Fact]
    public async Task Dispose_cancels_an_in_flight_test_without_throwing()
    {
        var h = await new Harness(RemoteSettings(RemoteUrl, consent: true)).LoadedAsync();
        h.Tester.Hang = true;
        Task run = h.ViewModel.TestConnectionCommand.ExecuteAsync(null);
        await h.Tester.Started.WaitAsync(Bound, TestContext.Current.CancellationToken);

        h.ViewModel.Dispose();
        await run.WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.True(h.Tester.LastToken.IsCancellationRequested);
        Assert.Equal(0, h.Time.ActiveTimerCount);
    }

    [Fact]
    public async Task Unexpected_tester_failure_surfaces_as_endpoint_error_copy_without_its_message()
    {
        using Harness h = await new Harness(RemoteSettings(RemoteUrl, consent: true)).LoadedAsync();
        h.Tester.Throw = new InvalidOperationException("boom " + SampleKey);

        await h.ViewModel.TestConnectionCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(ConnectionTestState.EndpointError, h.ViewModel.ConnectionState);
        AssertNoExposure(h.ViewModel, SampleKey);
    }

    [Fact]
    public async Task Saving_or_removing_the_key_resets_the_last_test_result()
    {
        using Harness h = await new Harness(RemoteSettings(RemoteUrl, consent: true)).LoadedAsync();
        h.Tester.Outcome = ConnectionTestState.KeyRejected;
        await h.ViewModel.TestConnectionCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        await h.ViewModel.SaveApiKeyAsync(SampleKey).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(ConnectionTestState.Idle, h.ViewModel.ConnectionState);
        Assert.Equal(string.Empty, h.ViewModel.ConnectionStatusText);
    }

    [Fact]
    public async Task Saving_another_endpoint_or_provider_clears_the_last_result_and_drops_a_probe_for_the_old_one()
    {
        using Harness h = await new Harness(RemoteSettings(RemoteUrl, consent: true)).LoadedAsync();
        await h.ViewModel.TestConnectionCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Equal(ConnectionTestState.Ok, h.ViewModel.ConnectionState);

        h.ViewModel.EndpointUrl = OtherRemoteUrl;
        await h.ViewModel.SaveEndpointCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);
        await h.ViewModel.AcceptConsentCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(OtherRemoteUrl, h.Persisted.Endpoint.BaseUrl);
        Assert.Equal(ConnectionTestState.Idle, h.ViewModel.ConnectionState);
        Assert.False(h.ViewModel.IsConnectionOk);
        Assert.Equal(string.Empty, h.ViewModel.ConnectionStatusText);

        // A probe still running for the previous model is cancelled and its result never lands on the new one.
        h.Tester.Hang = true;
        h.Tester.ResetStarted();
        Task run = h.ViewModel.TestConnectionCommand.ExecuteAsync(null);
        await h.Tester.Started.WaitAsync(Bound, TestContext.Current.CancellationToken);
        h.ViewModel.EndpointModel = "fictional-model-2";
        await h.ViewModel.SaveEndpointCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.True(h.Tester.LastToken.IsCancellationRequested);
        await run.WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Equal(ConnectionTestState.Idle, h.ViewModel.ConnectionState);
        Assert.False(h.ViewModel.IsTesting);
        Assert.Equal(0, h.Time.ActiveTimerCount);

        h.Tester.Hang = false;
        await h.ViewModel.TestConnectionCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Equal(ConnectionTestState.Ok, h.ViewModel.ConnectionState);
        await h.ViewModel.SelectLocalCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Equal(ConnectionTestState.Idle, h.ViewModel.ConnectionState);
    }

    [Fact]
    public async Task Unrelated_setting_changes_keep_the_last_test_result()
    {
        using Harness h = await new Harness(RemoteSettings(RemoteUrl, consent: true)).LoadedAsync();
        await h.ViewModel.TestConnectionCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        h.ViewModel.SelectedTargetCode = "en";
        await h.ViewModel.PendingWrite.WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(ConnectionTestState.Ok, h.ViewModel.ConnectionState);
    }

    // ---------------------------------------------------------------- glossary

    [Fact]
    public async Task Glossary_add_edit_remove_round_trips_through_settings()
    {
        using Harness h = await new Harness().LoadedAsync();
        Assert.True(h.ViewModel.IsGlossaryEmpty);

        h.ViewModel.NewGlossarySource = " Linh Tran ";
        h.ViewModel.NewGlossaryTarget = " Trần Linh ";
        await h.ViewModel.AddGlossaryEntryCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        GlossaryEntry added = Assert.Single(h.Persisted.Glossary);
        Assert.Equal("Linh Tran", added.Source);
        Assert.Equal("Trần Linh", added.Target);
        GlossaryRowViewModel row = Assert.Single(h.ViewModel.GlossaryEntries);
        Assert.Equal(string.Empty, h.ViewModel.NewGlossarySource);
        Assert.Equal(string.Empty, h.ViewModel.NewGlossaryTarget);
        Assert.False(h.ViewModel.IsGlossaryEmpty);

        h.ViewModel.BeginEditGlossaryCommand.Execute(row);
        Assert.True(row.IsEditing);
        row.EditTarget = "Linh Trần";
        await h.ViewModel.SaveGlossaryEditCommand.ExecuteAsync(row).WaitAsync(Bound, TestContext.Current.CancellationToken);

        GlossaryEntry edited = Assert.Single(h.Persisted.Glossary);
        Assert.Equal("Linh Tran", edited.Source);
        Assert.Equal("Linh Trần", edited.Target);
        Assert.False(Assert.Single(h.ViewModel.GlossaryEntries).IsEditing);

        await h.ViewModel.RemoveGlossaryEntryCommand.ExecuteAsync(h.ViewModel.GlossaryEntries[0]).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Empty(h.Persisted.Glossary);
        Assert.Empty(h.ViewModel.GlossaryEntries);
        Assert.True(h.ViewModel.IsGlossaryEmpty);
    }

    [Fact]
    public async Task Cancel_edit_restores_the_row_and_writes_nothing()
    {
        var settings = new AppSettings();
        settings.Translation.Glossary.Add(new GlossaryEntry { Source = "Mira", Target = "Mira" });
        using Harness h = await new Harness(settings).LoadedAsync();
        GlossaryRowViewModel row = Assert.Single(h.ViewModel.GlossaryEntries);

        h.ViewModel.BeginEditGlossaryCommand.Execute(row);
        row.EditTarget = "changed";
        h.ViewModel.CancelGlossaryEditCommand.Execute(row);

        Assert.False(row.IsEditing);
        Assert.Equal("Mira", row.Target);
        Assert.Equal(0, h.Controller.UpdateSettingsCount);
    }

    [Theory]
    [InlineData("", "x", "Glossary_ErrorRequired")]
    [InlineData("x", " ", "Glossary_ErrorRequired")]
    [InlineData("mira", "y", "Glossary_ErrorDuplicate")]
    public async Task Glossary_validation_blocks_bad_entries(string source, string target, string errorKey)
    {
        var settings = new AppSettings();
        settings.Translation.Glossary.Add(new GlossaryEntry { Source = "Mira", Target = "Mira" });
        using Harness h = await new Harness(settings).LoadedAsync();

        h.ViewModel.NewGlossarySource = source;
        h.ViewModel.NewGlossaryTarget = target;
        await h.ViewModel.AddGlossaryEntryCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(h.Localizer["Translation", errorKey], h.ViewModel.GlossaryError);
        Assert.Single(h.Persisted.Glossary);
        Assert.Equal(0, h.Controller.UpdateSettingsCount);
    }

    [Fact]
    public async Task Glossary_terms_over_the_length_limit_are_refused()
    {
        using Harness h = await new Harness().LoadedAsync();
        h.ViewModel.NewGlossarySource = new string('a', TranslationInputRules.MaxGlossaryTermChars + 1);
        h.ViewModel.NewGlossaryTarget = "b";

        await h.ViewModel.AddGlossaryEntryCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(
            h.Localizer.Format("Translation", "Glossary_ErrorTooLong", TranslationInputRules.MaxGlossaryTermChars),
            h.ViewModel.GlossaryError);
        Assert.Empty(h.Persisted.Glossary);
    }

    [Fact]
    public async Task Glossary_is_capped_and_the_count_is_shown()
    {
        var settings = new AppSettings();
        for (int i = 0; i < TranslationInputRules.MaxGlossaryEntries; i++)
        {
            settings.Translation.Glossary.Add(new GlossaryEntry { Source = $"term{i}", Target = $"dich{i}" });
        }

        using Harness h = await new Harness(settings).LoadedAsync();
        Assert.Equal(
            h.Localizer.Format("Translation", "Glossary_Count", TranslationInputRules.MaxGlossaryEntries, TranslationInputRules.MaxGlossaryEntries),
            h.ViewModel.GlossaryCountText);

        h.ViewModel.NewGlossarySource = "one more";
        h.ViewModel.NewGlossaryTarget = "thêm";
        await h.ViewModel.AddGlossaryEntryCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(
            h.Localizer.Format("Translation", "Glossary_ErrorFull", TranslationInputRules.MaxGlossaryEntries),
            h.ViewModel.GlossaryError);
        Assert.Equal(TranslationInputRules.MaxGlossaryEntries, h.Persisted.Glossary.Count);
    }

    [Fact]
    public async Task Glossary_edit_rejects_a_duplicate_of_another_row_but_allows_recasing_itself()
    {
        var settings = new AppSettings();
        settings.Translation.Glossary.Add(new GlossaryEntry { Source = "Mira", Target = "Mira" });
        settings.Translation.Glossary.Add(new GlossaryEntry { Source = "Orin", Target = "Orin" });
        using Harness h = await new Harness(settings).LoadedAsync();
        GlossaryRowViewModel orin = h.ViewModel.GlossaryEntries[1];

        h.ViewModel.BeginEditGlossaryCommand.Execute(orin);
        orin.EditSource = "MIRA";
        await h.ViewModel.SaveGlossaryEditCommand.ExecuteAsync(orin).WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Equal(h.Localizer["Translation", "Glossary_ErrorDuplicate"], orin.EditError);
        Assert.Equal("Orin", h.Persisted.Glossary[1].Source);

        orin.EditSource = "ORIN";
        await h.ViewModel.SaveGlossaryEditCommand.ExecuteAsync(orin).WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Equal("ORIN", h.Persisted.Glossary[1].Source);
    }

    [Fact]
    public async Task Duplicate_glossary_sources_from_settings_never_crash_and_each_row_edits_or_removes_only_itself()
    {
        var settings = new AppSettings();
        settings.Translation.Glossary.Add(new GlossaryEntry { Source = "Foo", Target = "Bar" });
        settings.Translation.Glossary.Add(new GlossaryEntry { Source = "Foo", Target = "Baz" });
        using Harness h = await new Harness(settings).LoadedAsync();
        Assert.Equal(2, h.ViewModel.GlossaryEntries.Count);

        // Any later snapshot rebuilds the rows; a duplicate source used to throw on the UI thread here.
        h.ViewModel.SelectedTargetCode = "en";
        await h.ViewModel.PendingWrite.WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Equal(2, h.ViewModel.GlossaryEntries.Count);

        h.ViewModel.BeginEditGlossaryCommand.Execute(h.ViewModel.GlossaryEntries[1]);
        h.ViewModel.GlossaryEntries[1].EditTarget = "Qux";
        h.ViewModel.SelectedTargetCode = "ja";
        await h.ViewModel.PendingWrite.WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.False(h.ViewModel.GlossaryEntries[0].IsEditing);
        Assert.True(h.ViewModel.GlossaryEntries[1].IsEditing);
        Assert.Equal("Qux", h.ViewModel.GlossaryEntries[1].EditTarget);

        await h.ViewModel.SaveGlossaryEditCommand.ExecuteAsync(h.ViewModel.GlossaryEntries[1]).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(["Bar", "Qux"], h.Persisted.Glossary.Select(e => e.Target).ToArray());

        await h.ViewModel.RemoveGlossaryEntryCommand.ExecuteAsync(h.ViewModel.GlossaryEntries[0]).WaitAsync(Bound, TestContext.Current.CancellationToken);

        GlossaryEntry left = Assert.Single(h.Persisted.Glossary);
        Assert.Equal("Qux", left.Target);
        Assert.Equal("Qux", Assert.Single(h.ViewModel.GlossaryEntries).Target);
    }

    [Fact]
    public async Task Glossary_writes_touch_only_the_glossary()
    {
        using Harness h = await new Harness().LoadedAsync();
        await h.Controller.UpdateSettingsAsync(s => s.Captions.Mode = CaptionMode.Source);
        await h.Controller.UpdateSettingsAsync(s => s.Languages.Target = "en");

        h.ViewModel.NewGlossarySource = "Orin";
        h.ViewModel.NewGlossaryTarget = "Orin";
        await h.ViewModel.AddGlossaryEntryCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(CaptionMode.Source, h.Controller.CurrentSettings.Captions.Mode);
        Assert.Equal("en", h.Controller.CurrentSettings.Languages.Target);
    }

    // ---------------------------------------------------------------- language pair pickers (AC8 app part, AC15)

    [Fact]
    public async Task Language_pickers_offer_the_catalog_and_write_the_pair()
    {
        using Harness h = await new Harness().LoadedAsync();

        Assert.Equal(["auto", "vi", "en", "ja", "ko", "zh"], h.ViewModel.SourceLanguages.Select(l => l.Code).ToArray());
        Assert.Equal(["vi", "en", "ja", "ko", "zh"], h.ViewModel.TargetLanguages.Select(l => l.Code).ToArray());
        Assert.Equal("auto", h.ViewModel.SelectedSourceCode);
        Assert.Equal("vi", h.ViewModel.SelectedTargetCode);
        Assert.Equal("Auto-detect", h.ViewModel.SourceLanguages[0].Label);

        h.ViewModel.SelectedSourceCode = "ja";
        await h.ViewModel.PendingWrite.WaitAsync(Bound, TestContext.Current.CancellationToken);
        h.ViewModel.SelectedTargetCode = "en";
        await h.ViewModel.PendingWrite.WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal("ja", h.Controller.CurrentSettings.Languages.Source);
        Assert.Equal("en", h.Controller.CurrentSettings.Languages.Target);
        Assert.False(h.ViewModel.IsSameLanguage);
    }

    [Fact]
    public async Task Same_source_and_target_shows_the_source_only_note()
    {
        using Harness h = await new Harness().LoadedAsync();

        h.ViewModel.SelectedSourceCode = "vi";
        await h.ViewModel.PendingWrite.WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.True(h.ViewModel.IsSameLanguage);
        Assert.Equal(h.Localizer["Translation", "Languages_SameNote"], h.ViewModel.Copy.LanguagesSameNote);
    }

    [Fact]
    public async Task Unknown_language_codes_are_ignored()
    {
        using Harness h = await new Harness().LoadedAsync();

        h.ViewModel.SelectedTargetCode = "xx";
        await h.ViewModel.PendingWrite.WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal("vi", h.Controller.CurrentSettings.Languages.Target);
        Assert.Equal(0, h.Controller.UpdateSettingsCount);
    }

    [Fact]
    public async Task Culture_change_relabels_and_out_of_order_events_are_ignored()
    {
        using Harness h = await new Harness(culture: "vi").LoadedAsync();
        Assert.Equal("Tự động", h.ViewModel.SourceLanguages[0].Label);
        string viHeading = h.ViewModel.Copy.PageHeading;

        h.Localizer.SetCulture("en");
        Assert.Equal("Auto-detect", h.ViewModel.SourceLanguages[0].Label);
        Assert.Equal(h.Localizer["Translation", "Page_Heading"], h.ViewModel.Copy.PageHeading);
        Assert.NotEqual(viHeading, h.ViewModel.Copy.PageHeading);

        // A stale event (older version) arriving late must not roll the labels back.
        h.ViewModel.ApplyCultureChanged(new CultureChangedEventArgs(CultureInfo.GetCultureInfo("vi"), 0));
        Assert.Equal("Auto-detect", h.ViewModel.SourceLanguages[0].Label);
    }

    [Fact]
    public void Copy_is_complete_in_both_languages()
    {
        foreach (string culture in new[] { "en", "vi" })
        {
            var localizer = new Localizer();
            localizer.SetCulture(culture);
            var copy = TranslationPageCopy.Create(localizer);
            foreach (PropertyInfo property in typeof(TranslationPageCopy).GetProperties())
            {
                string? value = property.GetValue(copy) as string;
                Assert.False(string.IsNullOrWhiteSpace(value), $"{culture}: {property.Name} is empty.");
            }
        }
    }

    // ---------------------------------------------------------------- external snapshots and lifecycle

    [Fact]
    public async Task External_snapshot_updates_the_page_and_stale_ones_are_ignored()
    {
        using Harness h = await new Harness().LoadedAsync();
        long version = h.Controller.SettingsVersion;

        h.Controller.PublishSettingsSnapshot(version + 5, RemoteSettings(RemoteUrl, consent: true));
        Assert.True(h.ViewModel.IsRemoteSelected);
        Assert.Equal(RemoteUrl, h.ViewModel.EndpointUrl);
        Assert.True(h.ViewModel.IsRemoteIndicatorVisible);

        h.Controller.PublishSettingsSnapshot(version + 4, new AppSettings());
        Assert.True(h.ViewModel.IsRemoteSelected);
        Assert.True(h.ViewModel.IsRemoteIndicatorVisible);
    }

    [Fact]
    public async Task External_snapshot_never_overwrites_unsaved_endpoint_typing()
    {
        using Harness h = await new Harness(RemoteSettings(RemoteUrl, consent: true)).LoadedAsync();
        h.ViewModel.EndpointUrl = "https://typing.example.test/v1";
        Assert.True(h.ViewModel.HasUnsavedEndpointChanges);

        AppSettings external = RemoteSettings(RemoteUrl, consent: true);
        external.Languages.Target = "en";
        h.Controller.PublishSettingsSnapshot(h.Controller.SettingsVersion + 1, external);

        Assert.Equal("https://typing.example.test/v1", h.ViewModel.EndpointUrl);
        Assert.Equal("en", h.ViewModel.SelectedTargetCode);
    }

    [Fact]
    public async Task Disposed_page_ignores_later_snapshots_and_culture_changes()
    {
        var h = await new Harness().LoadedAsync();
        h.ViewModel.Dispose();
        int dispatches = h.Dispatcher.DispatchCount;

        h.Controller.PublishSettingsSnapshot(h.Controller.SettingsVersion + 1, RemoteSettings(RemoteUrl, consent: true));
        h.Localizer.SetCulture("vi");

        Assert.Equal(dispatches, h.Dispatcher.DispatchCount);
        Assert.False(h.ViewModel.IsRemoteIndicatorVisible);
    }

    [Fact]
    public async Task Off_thread_snapshot_is_marshalled_to_the_ui_dispatcher()
    {
        var controller = new FakeShellController();
        var localizer = new Localizer();
        var dispatcher = new QueuedUiDispatcher();
        using var vm = new TranslationSettingsViewModel(
            controller, localizer, new InMemorySecretStore(), new ScriptedConnectionTester(), dispatcher, new FakeTimerTimeProvider());
        Task load = vm.LoadAsync();
        dispatcher.Pump();
        await load.WaitAsync(Bound, TestContext.Current.CancellationToken);
        dispatcher.Pump();

        controller.PublishSettingsSnapshot(controller.SettingsVersion + 1, RemoteSettings(RemoteUrl, consent: true));
        Assert.False(vm.IsRemoteIndicatorVisible);

        dispatcher.Pump();
        Assert.True(vm.IsRemoteIndicatorVisible);
    }

    // ---------------------------------------------------------------- MiniMax high-quality preset

    [Fact]
    public async Task Selecting_MiniMax_preset_prefills_verified_defaults_and_requires_explicit_consent_before_saving()
    {
        using Harness h = await new Harness().LoadedAsync();
        await h.ViewModel.SelectRemoteCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        h.ViewModel.SelectMiniMaxPresetCommand.Execute(null);

        Assert.Equal(RemoteTranslationPreset.MiniMax, h.ViewModel.SelectedPreset);
        Assert.True(h.ViewModel.IsMiniMaxPresetSelected);
        Assert.False(h.ViewModel.IsCustomPresetSelected);
        Assert.Equal(RemoteTranslationPresets.MiniMaxDefaultBaseUrl, h.ViewModel.EndpointUrl);
        Assert.Equal(RemoteTranslationPresets.MiniMaxDefaultModel, h.ViewModel.EndpointModel);
        Assert.Equal(RemoteTranslationPresets.MiniMaxDefaultModel, h.ViewModel.SelectedMiniMaxModelChoice);
        Assert.True(h.ViewModel.HasUnsavedEndpointChanges);

        // Saving a non-loopback MiniMax endpoint must open the privacy consent dialog first.
        await h.ViewModel.SaveEndpointCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.True(h.ViewModel.IsConsentDialogOpen);
        Assert.Contains("api.minimax.io", h.ViewModel.ConsentTitle, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(TranslationProvider.Local, h.Persisted.Provider);

        await h.ViewModel.AcceptConsentCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.False(h.ViewModel.IsConsentDialogOpen);
        Assert.Equal(TranslationProvider.OpenAiCompatible, h.Persisted.Provider);
        Assert.Equal(RemoteTranslationPreset.MiniMax, h.Persisted.Endpoint.Preset);
        Assert.Equal(RemoteTranslationPresets.MiniMaxDefaultBaseUrl, h.Persisted.Endpoint.BaseUrl);
        Assert.Equal(RemoteTranslationPresets.MiniMaxDefaultModel, h.Persisted.Endpoint.Model);
        Assert.True(h.Persisted.ConsentGiven);
        Assert.True(h.ViewModel.IsRemoteIndicatorVisible);
    }

    [Fact]
    public async Task MiniMax_preset_supports_selecting_models_custom_model_id_and_china_base_url()
    {
        using Harness h = await new Harness().LoadedAsync();
        await h.ViewModel.SelectRemoteCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);
        h.ViewModel.SelectMiniMaxPresetCommand.Execute(null);

        h.ViewModel.SelectedMiniMaxModelChoice = "MiniMax-M4";
        Assert.Equal("MiniMax-M4", h.ViewModel.EndpointModel);

        // Custom model ID clears the preset dropdown to the custom sentinel while keeping text editable.
        h.ViewModel.EndpointModel = "MiniMax-Custom-Preview";
        Assert.Equal(string.Empty, h.ViewModel.SelectedMiniMaxModelChoice);

        // Mainland China endpoint is editable and preserved when saving.
        h.ViewModel.EndpointUrl = RemoteTranslationPresets.MiniMaxChinaBaseUrl;
        await h.ViewModel.SaveEndpointCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);
        await h.ViewModel.AcceptConsentCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(RemoteTranslationPresets.MiniMaxChinaBaseUrl, h.Persisted.Endpoint.BaseUrl);
        Assert.Equal("MiniMax-Custom-Preview", h.Persisted.Endpoint.Model);
        Assert.Equal(RemoteTranslationPreset.MiniMax, h.Persisted.Endpoint.Preset);

        // TestConnection forwards the MiniMax preset.
        h.Tester.Outcome = ConnectionTestState.Ok;
        await h.ViewModel.TestConnectionCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);
        ConnectionTestRequest probed = Assert.Single(h.Tester.Requests);
        Assert.Equal(RemoteTranslationPreset.MiniMax, probed.Preset);
    }

    [Fact]
    public async Task MiniMax_preset_copy_switches_between_Vietnamese_and_English()
    {
        using Harness h = await new Harness(culture: "vi").LoadedAsync();
        Assert.Contains("MiniMax", h.ViewModel.Copy.PresetMiniMax, StringComparison.Ordinal);
        Assert.Contains("chậm, không realtime", h.ViewModel.Copy.PresetMiniMax, StringComparison.OrdinalIgnoreCase);
        string viCustomOption = h.ViewModel.MiniMaxModelOptions.Last().Label;
        Assert.Contains("tùy chỉnh", viCustomOption, StringComparison.OrdinalIgnoreCase);

        h.Localizer.SetCulture("en");
        Assert.Contains("slow, not realtime", h.ViewModel.Copy.PresetMiniMax, StringComparison.OrdinalIgnoreCase);
        string enCustomOption = h.ViewModel.MiniMaxModelOptions.Last().Label;
        Assert.Contains("Custom", enCustomOption, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Saving_MiniMax_key_in_Auto_mode_probes_caches_China_region_and_shows_localized_status()
    {
        var settings = new AppSettings();
        settings.Translation.Provider = TranslationProvider.OpenAiCompatible;
        settings.Translation.ConsentGiven = true;
        settings.Translation.Endpoint.Preset = RemoteTranslationPreset.MiniMax;
        settings.Translation.Endpoint.Region = MiniMaxRegion.Auto;
        settings.Translation.Endpoint.DualRegionConsentGiven = true;
        settings.Translation.Endpoint.BaseUrl = RemoteTranslationPresets.MiniMaxDefaultBaseUrl;
        settings.Translation.Endpoint.Model = RemoteTranslationPresets.MiniMaxDefaultModel;

        var secrets = new InMemorySecretStore();
        using Harness h = await new Harness(settings, secrets, culture: "vi").LoadedAsync();
        h.Tester.Outcome = ConnectionTestState.Ok;
        h.Tester.ResolvedRegion = MiniMaxRegion.China;

        bool saved = await h.ViewModel.SaveApiKeyAsync(SampleKey).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.True(saved);
        Assert.True(secrets.Contains(SecretNames.TranslationApiKey));
        ConnectionTestRequest probed = Assert.Single(h.Tester.Requests);
        Assert.Equal(RemoteTranslationPreset.MiniMax, probed.Preset);
        Assert.Equal(MiniMaxRegion.Auto, probed.Region);
        Assert.Equal(MiniMaxRegion.Auto, probed.ResolvedRegion);

        Assert.Equal(ConnectionTestState.Ok, h.ViewModel.ConnectionState);
        Assert.True(h.ViewModel.IsConnectionOk);
        Assert.Equal("Đã kết nối MiniMax (Trung Quốc)", h.ViewModel.ConnectionStatusText);
        Assert.Equal(MiniMaxRegion.China, h.Persisted.Endpoint.ResolvedRegion);
        Assert.Equal(RemoteTranslationPresets.MiniMaxChinaBaseUrl, h.Persisted.Endpoint.BaseUrl);
        Assert.Equal(RemoteTranslationPresets.MiniMaxChinaBaseUrl, h.ViewModel.EndpointUrl);
        Assert.False(h.ViewModel.HasUnsavedEndpointChanges);

        // Live culture switch updates status text and region option labels.
        h.Localizer.SetCulture("en");
        Assert.Equal("Connected to MiniMax (China)", h.ViewModel.ConnectionStatusText);
        Assert.Equal(["Auto", "International", "China"], h.ViewModel.MiniMaxRegionOptions.Select(o => o.Label).ToArray());

        AssertNoExposure(h.ViewModel, SampleKey);
    }

    [Fact]
    public async Task MiniMax_region_dropdown_switches_endpoint_and_reports_specific_region_errors()
    {
        using Harness h = await new Harness(culture: "vi").LoadedAsync();
        Assert.Equal(["Tự động (Auto)", "Quốc tế", "Trung Quốc"], h.ViewModel.MiniMaxRegionOptions.Select(o => o.Label).ToArray());

        await h.ViewModel.SelectRemoteCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);
        h.ViewModel.SelectMiniMaxPresetCommand.Execute(null);
        Assert.Equal(MiniMaxRegion.Auto, h.ViewModel.SelectedMiniMaxRegion);

        // Switching to China updates the default MiniMax URL to api.minimaxi.com.
        h.ViewModel.SelectedMiniMaxRegionCode = nameof(MiniMaxRegion.China);
        Assert.Equal(MiniMaxRegion.China, h.ViewModel.SelectedMiniMaxRegion);
        Assert.Equal(RemoteTranslationPresets.MiniMaxChinaBaseUrl, h.ViewModel.EndpointUrl);

        await h.ViewModel.SaveEndpointCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);
        await h.ViewModel.AcceptConsentCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(MiniMaxRegion.China, h.Persisted.Endpoint.Region);
        Assert.Equal(MiniMaxRegion.China, h.Persisted.Endpoint.ResolvedRegion);
        Assert.False(h.Persisted.Endpoint.DualRegionConsentGiven);
        Assert.Equal(RemoteTranslationPresets.MiniMaxChinaBaseUrl, h.Persisted.Endpoint.BaseUrl);

        // Explicit China key rejection suggests checking the key or switching Region to Auto.
        h.Tester.Outcome = ConnectionTestState.KeyRejected;
        h.Tester.ResolvedRegion = MiniMaxRegion.Auto;
        await h.ViewModel.TestConnectionCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Contains("Trung Quốc", h.ViewModel.ConnectionStatusText, StringComparison.Ordinal);
        Assert.Contains("Auto", h.ViewModel.ConnectionStatusText, StringComparison.Ordinal);

        // Switching from single-host China to dual-host Auto requires explicit dual-host consent naming both origins.
        h.ViewModel.SelectedMiniMaxRegionCode = nameof(MiniMaxRegion.Auto);
        await h.ViewModel.SaveEndpointCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.True(h.ViewModel.IsConsentDialogOpen);
        Assert.Contains("api.minimax.io", h.ViewModel.ConsentTitle, StringComparison.Ordinal);
        Assert.Contains("api.minimaxi.com", h.ViewModel.ConsentTitle, StringComparison.Ordinal);
        Assert.Contains("api.minimax.io", h.ViewModel.ConsentBody, StringComparison.Ordinal);
        Assert.Contains("api.minimaxi.com", h.ViewModel.ConsentBody, StringComparison.Ordinal);
        await h.ViewModel.AcceptConsentCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.True(h.Persisted.Endpoint.DualRegionConsentGiven);

        // Confirmed dual key rejection reports both regions rejected.
        h.Tester.Outcome = ConnectionTestState.KeyRejected;
        h.Tester.InternationalState = ConnectionTestState.KeyRejected;
        h.Tester.ChinaState = ConnectionTestState.KeyRejected;
        await h.ViewModel.TestConnectionCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Contains("api.minimax.io", h.ViewModel.ConnectionStatusText, StringComparison.Ordinal);
        Assert.Contains("api.minimaxi.com", h.ViewModel.ConnectionStatusText, StringComparison.Ordinal);

        // International success shows International status in both cultures.
        h.Tester.Outcome = ConnectionTestState.Ok;
        h.Tester.ResolvedRegion = MiniMaxRegion.International;
        h.Tester.InternationalState = null;
        h.Tester.ChinaState = null;
        await h.ViewModel.TestConnectionCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Equal("Đã kết nối MiniMax (Quốc tế)", h.ViewModel.ConnectionStatusText);

        h.Localizer.SetCulture("en");
        Assert.Equal("Connected to MiniMax (International)", h.ViewModel.ConnectionStatusText);
    }

    [Fact]
    public async Task Auto_probe_mixed_failures_insufficient_balance_and_rate_limit_show_specific_copy()
    {
        var settings = new AppSettings();
        settings.Translation.Provider = TranslationProvider.OpenAiCompatible;
        settings.Translation.ConsentGiven = true;
        settings.Translation.Endpoint.Preset = RemoteTranslationPreset.MiniMax;
        settings.Translation.Endpoint.Region = MiniMaxRegion.Auto;
        settings.Translation.Endpoint.DualRegionConsentGiven = true;
        settings.Translation.Endpoint.BaseUrl = RemoteTranslationPresets.MiniMaxDefaultBaseUrl;
        settings.Translation.Endpoint.Model = RemoteTranslationPresets.MiniMaxDefaultModel;

        using Harness h = await new Harness(settings, culture: "en").LoadedAsync();

        // Mixed 401 (International) + Timeout (China) must NOT tell the user both regions rejected the key.
        h.Tester.Outcome = ConnectionTestState.Timeout;
        h.Tester.InternationalState = ConnectionTestState.KeyRejected;
        h.Tester.ChinaState = ConnectionTestState.Timeout;
        await h.ViewModel.TestConnectionCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Equal(ConnectionTestState.Timeout, h.ViewModel.ConnectionState);
        Assert.Contains("International", h.ViewModel.ConnectionStatusText, StringComparison.Ordinal);
        Assert.Contains("China", h.ViewModel.ConnectionStatusText, StringComparison.Ordinal);
        Assert.DoesNotContain("both International", h.ViewModel.ConnectionStatusText, StringComparison.OrdinalIgnoreCase);

        // Mixed 401 (International) + NetworkError (China) reports unreachable China specifically.
        h.Tester.Outcome = ConnectionTestState.NetworkError;
        h.Tester.InternationalState = ConnectionTestState.KeyRejected;
        h.Tester.ChinaState = ConnectionTestState.NetworkError;
        await h.ViewModel.TestConnectionCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Equal(ConnectionTestState.NetworkError, h.ViewModel.ConnectionState);
        Assert.Contains("could not be reached", h.ViewModel.ConnectionStatusText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("both International", h.ViewModel.ConnectionStatusText, StringComparison.OrdinalIgnoreCase);

        // 1008 insufficient balance shows billing copy, not key rejection.
        h.Tester.Outcome = ConnectionTestState.InsufficientBalance;
        h.Tester.InternationalState = ConnectionTestState.KeyRejected;
        h.Tester.ChinaState = ConnectionTestState.InsufficientBalance;
        await h.ViewModel.TestConnectionCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Equal(ConnectionTestState.InsufficientBalance, h.ViewModel.ConnectionState);
        Assert.Contains("balance", h.ViewModel.ConnectionStatusText, StringComparison.OrdinalIgnoreCase);

        // 429 / 1002 rate limit shows retry copy.
        h.Tester.Outcome = ConnectionTestState.RateLimited;
        h.Tester.InternationalState = ConnectionTestState.KeyRejected;
        h.Tester.ChinaState = ConnectionTestState.RateLimited;
        await h.ViewModel.TestConnectionCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Equal(ConnectionTestState.RateLimited, h.ViewModel.ConnectionState);
        Assert.Contains("rate-limited", h.ViewModel.ConnectionStatusText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Pre_upgrade_single_host_MiniMax_grant_prompts_for_dual_host_Auto_consent_before_enabling()
    {
        var preUpgrade = new AppSettings();
        preUpgrade.Translation.Provider = TranslationProvider.OpenAiCompatible;
        preUpgrade.Translation.ConsentGiven = true;
        preUpgrade.Translation.Endpoint.Preset = RemoteTranslationPreset.MiniMax;
        preUpgrade.Translation.Endpoint.Region = MiniMaxRegion.Auto;
        preUpgrade.Translation.Endpoint.DualRegionConsentGiven = false;
        preUpgrade.Translation.Endpoint.BaseUrl = RemoteTranslationPresets.MiniMaxDefaultBaseUrl;
        preUpgrade.Translation.Endpoint.Model = RemoteTranslationPresets.MiniMaxDefaultModel;

        using Harness h = await new Harness(preUpgrade, culture: "en").LoadedAsync();
        Assert.False(h.Persisted.Endpoint.DualRegionConsentGiven);

        // Saving MiniMax Auto with only a pre-upgrade single-host grant opens the explicit dual-host consent dialog.
        await h.ViewModel.SaveEndpointCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.True(h.ViewModel.IsConsentDialogOpen);
        Assert.Contains("api.minimax.io", h.ViewModel.ConsentTitle, StringComparison.Ordinal);
        Assert.Contains("api.minimaxi.com", h.ViewModel.ConsentTitle, StringComparison.Ordinal);
        Assert.Contains("Auto mode", h.ViewModel.ConsentBody, StringComparison.Ordinal);
        Assert.False(h.Persisted.Endpoint.DualRegionConsentGiven);

        // Declining leaves dual-region consent disabled.
        h.ViewModel.DeclineConsentCommand.Execute(null);
        Assert.False(h.Persisted.Endpoint.DualRegionConsentGiven);

        // Accepting grants dual-region consent.
        await h.ViewModel.SaveEndpointCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);
        await h.ViewModel.AcceptConsentCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.True(h.Persisted.Endpoint.DualRegionConsentGiven);
    }

    [Fact]
    public async Task Legacy_single_host_grant_401_does_not_claim_both_regions_rejected()
    {
        var legacy = new AppSettings();
        legacy.Translation.Provider = TranslationProvider.OpenAiCompatible;
        legacy.Translation.ConsentGiven = true;
        legacy.Translation.Endpoint.Preset = RemoteTranslationPreset.MiniMax;
        legacy.Translation.Endpoint.Region = MiniMaxRegion.Auto;
        legacy.Translation.Endpoint.DualRegionConsentGiven = false;
        legacy.Translation.Endpoint.BaseUrl = RemoteTranslationPresets.MiniMaxDefaultBaseUrl;
        legacy.Translation.Endpoint.Model = RemoteTranslationPresets.MiniMaxDefaultModel;

        using Harness h = await new Harness(legacy, culture: "en").LoadedAsync();
        // Single-host probe returns KeyRejected with both regional outcomes null.
        h.Tester.Outcome = ConnectionTestState.KeyRejected;
        h.Tester.InternationalState = null;
        h.Tester.ChinaState = null;

        await h.ViewModel.TestConnectionCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(ConnectionTestState.KeyRejected, h.ViewModel.ConnectionState);
        Assert.Equal(h.Localizer["Translation", "Test_KeyRejected"], h.ViewModel.ConnectionStatusText);
        Assert.DoesNotContain("both International", h.ViewModel.ConnectionStatusText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("api.minimaxi.com", h.ViewModel.ConnectionStatusText, StringComparison.OrdinalIgnoreCase);

        h.Localizer.SetCulture("vi");
        Assert.Equal(h.Localizer["Translation", "Test_KeyRejected"], h.ViewModel.ConnectionStatusText);
        Assert.DoesNotContain("cả khu vực", h.ViewModel.ConnectionStatusText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Custom_endpoint_insufficient_balance_copy_is_provider_neutral_in_both_languages()
    {
        using Harness h = await new Harness(RemoteSettings(RemoteUrl, consent: true), culture: "en").LoadedAsync();
        h.Tester.Outcome = ConnectionTestState.InsufficientBalance;

        await h.ViewModel.TestConnectionCommand.ExecuteAsync(null).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(ConnectionTestState.InsufficientBalance, h.ViewModel.ConnectionState);
        Assert.DoesNotContain("MiniMax", h.ViewModel.ConnectionStatusText, StringComparison.OrdinalIgnoreCase);

        h.Localizer.SetCulture("vi");
        Assert.DoesNotContain("MiniMax", h.ViewModel.ConnectionStatusText, StringComparison.OrdinalIgnoreCase);

        // MiniMax preset still shows MiniMax-specific balance copy.
        string miniMaxEn = TranslationSettingsViewModel.DescribeConnectionState(
            new Localizer(),
            ConnectionTestState.InsufficientBalance,
            RemoteTranslationPreset.MiniMax,
            MiniMaxRegion.Auto,
            MiniMaxRegion.Auto);
        Assert.Contains("MiniMax", miniMaxEn, StringComparison.Ordinal);
    }

    private static void AssertNoExposure(TranslationSettingsViewModel vm, string secret)
    {
        Assert.DoesNotContain(secret, vm.ToString(), StringComparison.Ordinal);
        foreach (object target in new object[] { vm, vm.Copy })
        {
            foreach (PropertyInfo property in target.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (property.GetIndexParameters().Length == 0 && property.GetValue(target) is string value)
                {
                    Assert.DoesNotContain(secret, value, StringComparison.Ordinal);
                }
            }
        }

        foreach (FieldInfo field in typeof(TranslationSettingsViewModel).GetFields(BindingFlags.NonPublic | BindingFlags.Instance))
        {
            if (field.GetValue(vm) is string value)
            {
                Assert.DoesNotContain(secret, value, StringComparison.Ordinal);
            }
        }
    }
}
