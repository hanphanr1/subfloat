using Microsoft.Extensions.DependencyInjection;

namespace SubFloat.App.Features.HotkeyPreferences;

internal sealed partial class HotkeySettingsModule
{
    partial void RegisterViewFactory(IServiceCollection services)
    {
        services.AddSingleton<IHotkeySettingsViewFactory, WpfHotkeySettingsViewFactory>();
    }

    private sealed class WpfHotkeySettingsViewFactory(IServiceProvider services) : IHotkeySettingsViewFactory
    {
        public object CreateView() => new HotkeySettingsView(services.GetRequiredService<HotkeySettingsViewModel>());
    }
}
