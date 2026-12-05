using Microsoft.Extensions.DependencyInjection;
using SubFloat.App.Infrastructure.Crash;
using SubFloat.App.Infrastructure.Logging;
using SubFloat.App.Infrastructure.Motion;

namespace SubFloat.App.Hosting;

/// <summary>
/// The services the shell gives feature modules: the app shell, log redaction and privacy, the crash handler and
/// reduced motion. One list for the running app and for the headless <c>--self-test</c>, so a feature that takes any
/// of them builds in both.
/// </summary>
public static class ShellServices
{
    public static IServiceCollection AddShellServices<TAnimationSource>(
        this IServiceCollection services, IAppShell shell, LogRedactor redactor, LogPrivacy privacy, CrashHandler crash)
        where TAnimationSource : class, ISystemAnimationSource
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(shell);
        ArgumentNullException.ThrowIfNull(redactor);
        ArgumentNullException.ThrowIfNull(privacy);
        ArgumentNullException.ThrowIfNull(crash);

        services.AddSingleton(redactor);
        services.AddSingleton(privacy);
        services.AddSingleton(crash);
        services.AddSingleton(shell);
        services.AddSingleton<ISystemAnimationSource, TAnimationSource>();
        services.AddSingleton(sp => new ReducedMotionService(sp.GetRequiredService<ISystemAnimationSource>()));
        return services;
    }

    /// <summary>
    /// Stand-ins without a window or files: exit requests are ignored, animations are on, and crash reports are
    /// rendered but never written.
    /// </summary>
    public static IServiceCollection AddHeadlessShellServices(this IServiceCollection services, string version)
    {
        var redactor = new LogRedactor();
        var crash = new CrashHandler(CrashReportWriter.Discarding(version, redactor, TimeProvider.System), logger: null, TimeProvider.System);
        return services.AddShellServices<AnimationsOnSource>(new HeadlessAppShell(), redactor, new LogPrivacy(), crash);
    }

    private sealed class HeadlessAppShell : IAppShell
    {
        public event EventHandler? ActivationRequested
        {
            add { }
            remove { }
        }

        public void RequestExit(int exitCode = ShellExitCodes.Ok)
        {
        }
    }

    private sealed class AnimationsOnSource : ISystemAnimationSource
    {
        public bool AnimationsEnabled => true;

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }
    }
}
