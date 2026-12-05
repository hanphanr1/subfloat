using SubFloat.App.Hosting;
using Xunit;

namespace SubFloat.App.Tests.Hosting;

public sealed class NavPageCatalogTests
{
    [Fact]
    public void Pages_are_ordered_by_order_then_id()
    {
        var catalog = new NavPageCatalog(
        [
            new TestNavPage("history", 40),
            new TestNavPage("overview", 0),
            new TestNavPage("audio", 20),
            new TestNavPage("about", 40),
        ]);

        Assert.Equal(["overview", "audio", "about", "history"], catalog.Pages.Select(p => p.Id));
    }

    [Fact]
    public void Building_the_catalog_does_not_create_page_content()
    {
        var page = new TestNavPage("overview", 0);

        _ = new NavPageCatalog([page]);

        Assert.Equal(0, page.ContentCreated);
    }

    [Fact]
    public void Duplicate_ids_are_rejected_ignoring_case()
    {
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(
            () => new NavPageCatalog([new TestNavPage("Audio", 1), new TestNavPage("audio", 2)]));

        Assert.Contains("audio", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void Blank_ids_are_rejected(string id) =>
        Assert.Throws<InvalidOperationException>(() => new NavPageCatalog([new TestNavPage(id, 1)]));

    [Fact]
    public void Find_looks_up_a_page_by_id()
    {
        var catalog = new NavPageCatalog([new TestNavPage("overview", 0)]);

        Assert.NotNull(catalog.Find("OVERVIEW"));
        Assert.Null(catalog.Find("missing"));
    }
}
