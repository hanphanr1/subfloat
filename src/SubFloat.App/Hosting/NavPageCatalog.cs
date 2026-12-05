namespace SubFloat.App.Hosting;

/// <summary>Every registered <see cref="INavPage"/>, validated and in display order.</summary>
public sealed class NavPageCatalog
{
    /// <exception cref="InvalidOperationException">A page has a blank id, or two pages share an id.</exception>
    public NavPageCatalog(IEnumerable<INavPage> pages)
    {
        ArgumentNullException.ThrowIfNull(pages);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<INavPage>();
        foreach (INavPage page in pages)
        {
            ArgumentNullException.ThrowIfNull(page);
            if (string.IsNullOrWhiteSpace(page.Id))
            {
                throw new InvalidOperationException($"Navigation page {page.GetType().FullName} has no id.");
            }

            if (!seen.Add(page.Id))
            {
                throw new InvalidOperationException($"Two navigation pages use the id '{page.Id}'.");
            }

            list.Add(page);
        }

        list.Sort(static (a, b) =>
        {
            int byOrder = a.Order.CompareTo(b.Order);
            return byOrder != 0 ? byOrder : StringComparer.OrdinalIgnoreCase.Compare(a.Id, b.Id);
        });
        Pages = list;
    }

    public IReadOnlyList<INavPage> Pages { get; }

    public INavPage? Find(string id)
    {
        foreach (INavPage page in Pages)
        {
            if (string.Equals(page.Id, id, StringComparison.OrdinalIgnoreCase))
            {
                return page;
            }
        }

        return null;
    }
}
