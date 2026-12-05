using Microsoft.Extensions.DependencyInjection;
using SubFloat.App.Hosting;
using SubFloat.App.Infrastructure.Crash;
using SubFloat.App.Infrastructure.Logging;
using SubFloat.App.Infrastructure.Motion;

namespace SubFloat.App.Tests.Hosting;

/// <summary>A feature (tray, main window) whose services take the shell-provided services.</summary>
public sealed class ShellServicesTestModule : IFeatureModule
{
    public void ConfigureServices(IServiceCollection services, AppLaunchContext context) =>
        services.AddSingleton<INavPage, ShellServicesTestPage>();
}

/// <summary>Built when the page catalog is resolved; uses each shell service the way a feature would.</summary>
public sealed class ShellServicesTestPage : INavPage
{
    public ShellServicesTestPage(
        IAppShell shell,
        ISystemAnimationSource animations,
        ReducedMotionService motion,
        LogRedactor redactor,
        LogPrivacy privacy,
        CrashHandler crash)
    {
        ArgumentNullException.ThrowIfNull(shell);
        _ = animations.AnimationsEnabled;
        _ = motion.Duration(TimeSpan.FromMilliseconds(200), MotionKind.Transform);
        _ = redactor.Redact("nothing secret");
        _ = privacy.IncludeTranscripts;
        crash.OnUnhandledException(new InvalidOperationException("reported from a feature"), "test", isTerminating: false);
    }

    public string Id => "shell-services-page";

    public int Order => 90;

    public string TitleArea => "Common";

    public string TitleKey => "AppName";

    public string Icon => "Home24";

    public object CreateContent() => new object();
}

/// <summary>Found by reflection when the test assembly is scanned.</summary>
public sealed class DiscoverableTestModule : IFeatureModule
{
    public void ConfigureServices(IServiceCollection services, AppLaunchContext context)
    {
        services.AddSingleton<INavPage>(new TestNavPage("test-page", 50));
        services.AddSingleton<TestPipeline>();
    }
}

/// <summary>Non-public modules are discovered too: features keep their types internal.</summary>
internal sealed class InternalTestModule : IFeatureModule
{
    public void ConfigureServices(IServiceCollection services, AppLaunchContext context) =>
        services.AddSingleton<INavPage>(new TestNavPage("internal-page", 10));
}

public abstract class AbstractTestModule : IFeatureModule
{
    public abstract void ConfigureServices(IServiceCollection services, AppLaunchContext context);
}

public sealed class GenericTestModule<T> : IFeatureModule
{
    public void ConfigureServices(IServiceCollection services, AppLaunchContext context)
    {
    }
}

public sealed class TestNavPage(string id, int order) : INavPage
{
    public string Id { get; } = id;

    public int Order { get; } = order;

    public string TitleArea => "Common";

    public string TitleKey => "AppName";

    public string Icon => "Home24";

    public int ContentCreated { get; private set; }

    public object CreateContent()
    {
        ContentCreated++;
        return new object();
    }
}

/// <summary>Stands in for the caption pipeline: asynchronously disposable, owned by the container.</summary>
public sealed class TestPipeline : IAsyncDisposable
{
    public bool Disposed { get; private set; }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}
