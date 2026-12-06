using SubFloat.App.Hosting;

namespace SubFloat.App.Features.About;

/// <summary>Creates the UI content for the About page on demand on the UI thread.</summary>
public interface IAboutViewFactory
{
    object CreateView();
}

/// <summary>
/// Navigation metadata for the About &amp; Licences page (LC-39).
/// Cheap to construct; creates the WPF page and reads <c>THIRD_PARTY_NOTICES.md</c> only when opened.
/// </summary>
public sealed class AboutNavPage(IAboutViewFactory viewFactory) : INavPage
{
    public const string PageId = "about";
    public const int DefaultOrder = 90;

    private readonly IAboutViewFactory _viewFactory = viewFactory ?? throw new ArgumentNullException(nameof(viewFactory));

    public string Id => PageId;

    public int Order => DefaultOrder;

    public string TitleArea => AboutViewModel.Area;

    public string TitleKey => "Nav_Title";

    public string Icon => "Info";

    public object CreateContent() => _viewFactory.CreateView();
}
