using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Shell;
using SubFloat.App.Hosting;
using SubFloat.Core.Localization;

namespace SubFloat.App.Features.Overview;

/// <summary>Navigation descriptor for the Overview page (Order 10). Builds its view lazily on navigation.</summary>
public sealed class OverviewNavPage : INavPage
{
    private readonly IShellController _controller;
    private readonly LocalizedAppState _localizedState;
    private readonly Localizer _localizer;
    private readonly ILatencyReadoutSource _latencySource;
    private readonly IShellNavigator _navigator;
    private readonly IClipboardService _clipboard;
    private readonly IUiDispatcher _dispatcher;

    public OverviewNavPage(
        IShellController controller,
        LocalizedAppState localizedState,
        Localizer localizer,
        ILatencyReadoutSource latencySource,
        IShellNavigator navigator,
        IClipboardService clipboard,
        IUiDispatcher dispatcher)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _localizedState = localizedState ?? throw new ArgumentNullException(nameof(localizedState));
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _latencySource = latencySource ?? throw new ArgumentNullException(nameof(latencySource));
        _navigator = navigator ?? throw new ArgumentNullException(nameof(navigator));
        _clipboard = clipboard ?? throw new ArgumentNullException(nameof(clipboard));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    }

    public string Id => "overview";

    public int Order => 10;

    public string TitleArea => ShellViewModel.ResourceArea;

    public string TitleKey => "Nav_Overview";

    public string Icon => "overview";

    public object CreateContent()
    {
        var viewModel = new OverviewViewModel(
            _controller,
            _localizedState,
            _localizer,
            _latencySource,
            _navigator,
            _clipboard,
            _dispatcher);
        return new OverviewView(viewModel);
    }
}
