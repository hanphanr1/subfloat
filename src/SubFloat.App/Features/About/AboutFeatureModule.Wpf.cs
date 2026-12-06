using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using SubFloat.App.Hosting;
using SubFloat.Core.Catalog;
using SubFloat.Core.Localization;

namespace SubFloat.App.Features.About;

public sealed partial class AboutFeatureModule
{
    partial void RegisterViewFactory(IServiceCollection services)
    {
        services.AddSingleton<IAboutViewFactory, WpfAboutViewFactory>();
    }

    private sealed class WpfAboutViewFactory(
        AppLaunchContext context,
        ModelCatalog catalog,
        IThirdPartyNoticesProvider noticesProvider,
        Localizer localizer,
        IAboutLinkOpener linkOpener) : IAboutViewFactory
    {
        public object CreateView()
        {
            AboutPage? page = null;
            var viewModel = new AboutViewModel(
                context.Version,
                catalog,
                noticesProvider,
                localizer,
                linkOpener,
                dispatchToUi: action =>
                {
                    if (page is not null && !page.Dispatcher.CheckAccess())
                    {
                        _ = page.Dispatcher.BeginInvoke(action);
                    }
                    else
                    {
                        action();
                    }
                },
                copyText: static text => Clipboard.SetText(text));

            page = new AboutPage(viewModel);
            return page;
        }
    }
}
