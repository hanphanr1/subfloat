using SubFloat.App.Features.Setup;
using SubFloat.App.Features.Shell;
using SubFloat.App.Hosting;
using SubFloat.Core.Catalog;
using SubFloat.Core.Localization;

namespace SubFloat.App.Features.ModelManager;

/// <summary>Navigation descriptor for the Model Manager page (Id: "models", Order: 50).</summary>
public sealed class ModelManagerNavPage : INavPage
{
    public const string PageId = "models";
    public const int DefaultOrder = 50;

    private readonly ModelCatalog _catalog;
    private readonly IModelTransferService _transferService;
    private readonly IShellController _controller;
    private readonly Localizer _localizer;
    private readonly IModelLinkOpener _linkOpener;
    private readonly IUiDispatcher _dispatcher;
    private readonly TimeProvider _timeProvider;
    private readonly ISetupWindowService? _setupWindow;

    public ModelManagerNavPage(
        ModelCatalog catalog,
        IModelTransferService transferService,
        IShellController controller,
        Localizer localizer,
        IModelLinkOpener linkOpener,
        IUiDispatcher dispatcher,
        TimeProvider timeProvider,
        ISetupWindowService? setupWindow = null)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _transferService = transferService ?? throw new ArgumentNullException(nameof(transferService));
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _linkOpener = linkOpener ?? throw new ArgumentNullException(nameof(linkOpener));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _setupWindow = setupWindow;
    }

    public string Id => PageId;

    public int Order => DefaultOrder;

    public string TitleArea => ModelManagerViewModel.ResourceArea;

    public string TitleKey => "Nav_Title";

    public string Icon => "models";

    public object CreateContent()
    {
        var viewModel = new ModelManagerViewModel(
            _catalog,
            _transferService,
            _controller,
            _localizer,
            _linkOpener,
            _dispatcher,
            _timeProvider,
            _setupWindow is not null ? _setupWindow.Show : null);
        return new ModelManagerView(viewModel);
    }
}
