using SubFloat.App.Features.Shell;
using SubFloat.App.Hosting;
using SubFloat.Core.Localization;

namespace SubFloat.App.Features.CaptionPreferences;

/// <summary>Navigation descriptor for the Captions settings page (Order 20). Builds its view lazily on navigation.</summary>
public sealed class CaptionSettingsNavPage : INavPage
{
    private readonly IShellController _controller;
    private readonly Localizer _localizer;
    private readonly IFontCatalogProvider _fontCatalog;
    private readonly IUiDispatcher _dispatcher;
    private readonly TimeProvider _timeProvider;

    public CaptionSettingsNavPage(
        IShellController controller,
        Localizer localizer,
        IFontCatalogProvider fontCatalog,
        IUiDispatcher dispatcher,
        TimeProvider timeProvider)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _fontCatalog = fontCatalog ?? throw new ArgumentNullException(nameof(fontCatalog));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    public string Id => "captions";

    public int Order => 20;

    public string TitleArea => ShellViewModel.ResourceArea;

    public string TitleKey => "Nav_Captions";

    public string Icon => "captions";

    public object CreateContent()
    {
        var viewModel = new CaptionSettingsViewModel(
            _controller,
            _localizer,
            _fontCatalog,
            _dispatcher,
            _timeProvider);
        return new CaptionSettingsView(viewModel);
    }
}
