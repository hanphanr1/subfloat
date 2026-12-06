using SubFloat.App.Features.Shell;
using SubFloat.App.Hosting;
using SubFloat.Core.Localization;

namespace SubFloat.App.Features.History;

/// <summary>
/// Navigation descriptor for the History page (Order 70, id <c>history</c>, icon <c>history</c>).
/// Constructs <see cref="HistoryViewModel"/> directly inside <see cref="CreateContent"/> so the root DI container
/// never retains per-navigation disposable instances.
/// </summary>
public sealed class HistoryNavPage : INavPage
{
    public const string PageId = "history";
    public const int DefaultOrder = 70;

    private readonly IHistoryRepository _repository;
    private readonly IShellController _controller;
    private readonly Localizer _localizer;
    private readonly IHistoryExportFileDialog _exportDialog;
    private readonly IShellNavigator _navigator;
    private readonly IUiDispatcher _dispatcher;
    private readonly TimeProvider _timeProvider;

    public HistoryNavPage(
        IHistoryRepository repository,
        IShellController controller,
        Localizer localizer,
        IHistoryExportFileDialog exportDialog,
        IShellNavigator navigator,
        IUiDispatcher dispatcher,
        TimeProvider timeProvider)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _exportDialog = exportDialog ?? throw new ArgumentNullException(nameof(exportDialog));
        _navigator = navigator ?? throw new ArgumentNullException(nameof(navigator));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    public string Id => PageId;

    public int Order => DefaultOrder;

    public string TitleArea => HistoryPageCopy.Area;

    public string TitleKey => "Nav_Title";

    public string Icon => "history";

    public object CreateContent()
    {
        var viewModel = new HistoryViewModel(
            _repository,
            _controller,
            _localizer,
            _exportDialog,
            _navigator,
            _dispatcher,
            _timeProvider);
        return new HistoryView(viewModel);
    }
}
