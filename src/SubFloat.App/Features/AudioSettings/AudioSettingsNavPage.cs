using SubFloat.App.Hosting;

namespace SubFloat.App.Features.AudioPreferences;

/// <summary>Creates the UI content for the Audio settings page lazily on the UI thread.</summary>
public interface IAudioSettingsViewFactory
{
    object CreateView();
}

/// <summary>Navigation descriptor for the Audio settings page (Order 30). Creates view and monitor lazily on navigation.</summary>
public sealed class AudioSettingsNavPage(IAudioSettingsViewFactory viewFactory) : INavPage
{
    public const string PageId = "audio";
    public const int PageOrder = 30;

    private readonly IAudioSettingsViewFactory _viewFactory = viewFactory ?? throw new ArgumentNullException(nameof(viewFactory));

    public string Id => PageId;

    public int Order => PageOrder;

    public string TitleArea => AudioSettingsViewModel.ResourceArea;

    public string TitleKey => "Nav_Title";

    public string Icon => "audio";

    public object CreateContent() => _viewFactory.CreateView();
}
