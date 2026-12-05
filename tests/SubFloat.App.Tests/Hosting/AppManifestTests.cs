using System.IO;
using System.Xml.Linq;
using Xunit;

namespace SubFloat.App.Tests.Hosting;

/// <summary>Reviewer checks of LC-28: Per-Monitor-V2 DPI awareness and no elevation request.</summary>
public sealed class AppManifestTests
{
    private static readonly XNamespace Asm1 = "urn:schemas-microsoft-com:asm.v1";
    private static readonly XNamespace Asm3 = "urn:schemas-microsoft-com:asm.v3";
    private static readonly XNamespace Ws2016 = "http://schemas.microsoft.com/SMI/2016/WindowsSettings";
    private static readonly XNamespace Ws2005 = "http://schemas.microsoft.com/SMI/2005/WindowsSettings";

    private static XDocument Manifest()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "SubFloat.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return XDocument.Load(Path.Combine(dir.FullName, "src", "SubFloat.App", "app.manifest"));
    }

    [Fact]
    public void The_manifest_declares_per_monitor_v2_dpi_awareness()
    {
        XDocument manifest = Manifest();

        XElement awareness = Assert.Single(manifest.Descendants(Ws2016 + "dpiAwareness"));
        Assert.StartsWith("PerMonitorV2", awareness.Value.Trim(), StringComparison.Ordinal);
        XElement legacy = Assert.Single(manifest.Descendants(Ws2005 + "dpiAware"));
        Assert.Equal("true/pm", legacy.Value.Trim());
    }

    [Fact]
    public void The_manifest_runs_as_invoker_and_never_asks_for_admin()
    {
        XDocument manifest = Manifest();

        XElement level = Assert.Single(manifest.Descendants(Asm3 + "requestedExecutionLevel"));
        Assert.Equal("asInvoker", (string?)level.Attribute("level"));
        Assert.Equal("false", (string?)level.Attribute("uiAccess"));
        Assert.Equal(Asm1 + "assembly", manifest.Root!.Name);
    }
}
