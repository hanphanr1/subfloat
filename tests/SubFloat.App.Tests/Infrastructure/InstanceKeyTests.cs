using SubFloat.App.Infrastructure.SingleInstance;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Infrastructure;

public sealed class InstanceKeyTests : IDisposable
{
    private readonly TestTempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string Profile(Environment.SpecialFolder folder) => _temp.Combine("profile", folder.ToString());

    [Fact]
    public void The_standard_install_uses_one_fixed_key()
    {
        AppPaths a = AppPaths.Resolve(_temp.Combine("app-a"), specialFolder: Profile);
        AppPaths b = AppPaths.Resolve(_temp.Combine("app-b"), specialFolder: Profile);

        Assert.Equal(InstanceKey.Standard, InstanceKey.For(a));
        Assert.Equal(InstanceKey.Standard, InstanceKey.For(b));
    }

    [Fact]
    public void Each_data_folder_gets_its_own_key_so_test_runs_do_not_collide()
    {
        string one = InstanceKey.For(AppPaths.Resolve(_temp.Path, _temp.Combine("one")));
        string two = InstanceKey.For(AppPaths.Resolve(_temp.Path, _temp.Combine("two")));
        string oneAgain = InstanceKey.For(AppPaths.Resolve(_temp.Path, _temp.Combine("one")));

        Assert.NotEqual(one, two);
        Assert.Equal(one, oneAgain);
        Assert.NotEqual(InstanceKey.Standard, one);
    }

    [Fact]
    public void A_key_is_a_valid_kernel_object_name_without_the_path()
    {
        string folder = _temp.Combine("some user", "data");
        string key = InstanceKey.For(AppPaths.Resolve(_temp.Path, folder));

        Assert.Matches("^SubFloat-[0-9a-f]{16}$", key);
        Assert.DoesNotContain("some user", key, StringComparison.Ordinal);
    }
}
