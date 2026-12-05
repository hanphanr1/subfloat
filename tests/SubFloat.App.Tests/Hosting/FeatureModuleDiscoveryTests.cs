using Microsoft.Extensions.DependencyInjection;
using SubFloat.App.Hosting;
using Xunit;

namespace SubFloat.App.Tests.Hosting;

public sealed class FeatureModuleDiscoveryTests
{
    [Fact]
    public void Scanning_an_assembly_finds_its_public_and_internal_modules()
    {
        IReadOnlyList<IFeatureModule> modules = FeatureModuleDiscovery.Discover(typeof(DiscoverableTestModule).Assembly);

        Assert.Contains(modules, m => m is DiscoverableTestModule);
        Assert.Contains(modules, m => m is InternalTestModule);
    }

    [Fact]
    public void Abstract_and_open_generic_modules_are_skipped()
    {
        IReadOnlyList<IFeatureModule> modules = FeatureModuleDiscovery.Discover(
            [typeof(AbstractTestModule), typeof(GenericTestModule<>), typeof(DiscoverableTestModule), typeof(string)]);

        IFeatureModule only = Assert.Single(modules);
        Assert.IsType<DiscoverableTestModule>(only);
    }

    [Fact]
    public void Modules_come_back_in_a_stable_order_by_full_type_name()
    {
        IReadOnlyList<IFeatureModule> modules = FeatureModuleDiscovery.Discover(
            [typeof(InternalTestModule), typeof(DiscoverableTestModule)]);

        Assert.Equal(
            [typeof(DiscoverableTestModule), typeof(InternalTestModule)],
            modules.Select(m => m.GetType()));
    }

    [Fact]
    public void A_module_without_a_parameterless_constructor_fails_with_its_name()
    {
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(
            () => FeatureModuleDiscovery.Discover([typeof(ModuleWithoutDefaultConstructor)]));

        Assert.Contains(nameof(ModuleWithoutDefaultConstructor), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_app_assembly_scan_does_not_throw()
    {
        IReadOnlyList<IFeatureModule> modules = FeatureModuleDiscovery.Discover(typeof(FeatureModuleDiscovery).Assembly);

        Assert.All(modules, m => Assert.NotNull(m));
    }

    [Fact]
    public void An_assembly_scan_ignores_nested_types()
    {
        IReadOnlyList<IFeatureModule> modules = FeatureModuleDiscovery.Discover(typeof(DiscoverableTestModule).Assembly);

        Assert.DoesNotContain(modules, m => m.GetType().IsNested);
    }

    /// <summary>Nested, so assembly scans skip it; discovery is given this type explicitly.</summary>
    public sealed class ModuleWithoutDefaultConstructor(string name) : IFeatureModule
    {
        public string Name { get; } = name;

        public void ConfigureServices(IServiceCollection services, AppLaunchContext context)
        {
        }
    }
}
