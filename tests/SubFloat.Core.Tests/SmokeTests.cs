using Xunit;

namespace SubFloat.Core.Tests;

public sealed class SmokeTests
{
    [Fact]
    public void Core_assembly_reports_version_0_1_0()
    {
        Assert.Equal(new Version(0, 1, 0, 0), typeof(CoreAssembly).Assembly.GetName().Version);
    }
}
