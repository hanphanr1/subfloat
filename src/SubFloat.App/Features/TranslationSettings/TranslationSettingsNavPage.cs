using SubFloat.App.Features.Shell;
using SubFloat.App.Hosting;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.TranslationPreferences;

/// <summary>
/// Navigation descriptor for the Translation page (Order 40, id <c>translation</c>, the target of the
/// <c>OpenTranslationSettings</c> and <c>TestConnection</c> fixes). Builds its view lazily on navigation.
/// </summary>
public sealed class TranslationSettingsNavPage : INavPage
{
    public const string PageId = "translation";

    private readonly IShellController _controller;
    private readonly Localizer _localizer;
    private readonly ISecretStore _secrets;
    private readonly ITranslationConnectionTester _tester;
    private readonly IUiDispatcher _dispatcher;
    private readonly TimeProvider _timeProvider;

    public TranslationSettingsNavPage(
        IShellController controller,
        Localizer localizer,
        ISecretStore secrets,
        ITranslationConnectionTester tester,
        IUiDispatcher dispatcher,
        TimeProvider timeProvider)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _tester = tester ?? throw new ArgumentNullException(nameof(tester));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    public string Id => PageId;

    public int Order => 40;

    public string TitleArea => TranslationPageCopy.Area;

    public string TitleKey => "Nav_Title";

    public string Icon => "translation";

    public object CreateContent()
    {
        var viewModel = new TranslationSettingsViewModel(_controller, _localizer, _secrets, _tester, _dispatcher, _timeProvider);
        return new TranslationSettingsView(viewModel);
    }
}
