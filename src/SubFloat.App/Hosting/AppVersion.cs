using System.Reflection;

namespace SubFloat.App.Hosting;

public static class AppVersion
{
    /// <summary>Informational version of the app assembly (for example <c>0.1.0+abc1234</c>).</summary>
    public static string Current { get; } =
        typeof(AppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(AppVersion).Assembly.GetName().Version?.ToString()
        ?? "0.0.0";
}
