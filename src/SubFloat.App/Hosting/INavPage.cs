namespace SubFloat.App.Hosting;

/// <summary>
/// A page in the main window's navigation, registered as a singleton <see cref="INavPage"/> by a feature module.
/// The shell window (LC-34) lists pages from <see cref="NavPageCatalog"/>.
/// </summary>
/// <remarks>
/// Constructing the page object must stay cheap and must not create WPF elements: the content is built on the UI
/// thread by <see cref="CreateContent"/> only when the user opens the page, so idle RAM stays low.
/// </remarks>
public interface INavPage
{
    /// <summary>Stable, unique id (compared ignoring case), e.g. <c>overview</c>. Not shown to the user.</summary>
    string Id { get; }

    /// <summary>Position in the navigation; ties are broken by <see cref="Id"/>.</summary>
    int Order { get; }

    /// <summary>Localisation area of the title (a resx pair under <c>Core/Localization/Resources</c>).</summary>
    string TitleArea { get; }

    /// <summary>Localisation key of the title inside <see cref="TitleArea"/>.</summary>
    string TitleKey { get; }

    /// <summary>Icon name from the shell's icon set.</summary>
    string Icon { get; }

    /// <summary>Creates the page view. Called on the UI thread, at most once per navigation.</summary>
    object CreateContent();
}
