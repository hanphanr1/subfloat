using SubFloat.App.Hosting;

namespace SubFloat.App.Features.HotkeyPreferences;

/// <summary>Creates the UI content for the Hotkeys settings page lazily on the UI thread.</summary>
public interface IHotkeySettingsViewFactory
{
    object CreateView();
}

/// <summary>Navigation descriptor for the Hotkeys settings page (Order 60). Builds its view lazily on navigation.</summary>
public sealed class HotkeySettingsNavPage(IHotkeySettingsViewFactory viewFactory) : INavPage
{
    public const string PageId = "hotkeys";
    public const int PageOrder = 60;

    private readonly IHotkeySettingsViewFactory _viewFactory = viewFactory ?? throw new ArgumentNullException(nameof(viewFactory));

    public string Id => PageId;

    public int Order => PageOrder;

    public string TitleArea => HotkeySettingsViewModel.ResourceArea;

    public string TitleKey => "Nav_Title";

    public string Icon => "hotkeys";

    public object CreateContent() => _viewFactory.CreateView();
}
