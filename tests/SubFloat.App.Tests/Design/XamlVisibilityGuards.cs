using System.IO;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace SubFloat.App.Tests.Design;

/// <summary>
/// Evaluates the static <c>Visibility</c> guards of XAML elements (own attribute plus every ancestor) against a
/// view-model state snapshot, so tests can prove "one visible button per intent" (SPEC §5.4 gate 6) headlessly.
/// Supports literal values and <c>{Binding Prop, Converter={StaticResource BoolToVisibility|InverseBoolToVisibility}}</c>;
/// any other expression or an unknown property fails loudly so the guard model never silently drifts from the XAML.
/// </summary>
internal static partial class XamlVisibilityGuards
{
    private static readonly XNamespace WpfNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    public static XDocument Load(params string[] appRelativeSegments)
    {
        string path = Path.Combine(DesignTestPaths.AppRoot, Path.Combine(appRelativeSegments));
        return XDocument.Load(path);
    }

    /// <summary>All <c>Button</c> elements whose <c>Command</c> binds to <paramref name="commandName"/>.</summary>
    public static IReadOnlyList<XElement> ButtonsBoundTo(XDocument doc, string commandName) =>
        [.. doc.Descendants(WpfNs + "Button")
            .Where(b => CommandBindingPath(b.Attribute("Command")?.Value) == commandName)];

    public static string? NameOf(XElement element) => element.Attribute(XamlNs + "Name")?.Value;

    public static IReadOnlyList<string> VisibleNames(IEnumerable<XElement> elements, IReadOnlyDictionary<string, bool> state) =>
        [.. elements.Where(e => IsVisible(e, state)).Select(e => NameOf(e) ?? "(unnamed)")];

    public static bool IsVisible(XElement element, IReadOnlyDictionary<string, bool> state)
    {
        for (XElement? current = element; current is not null; current = current.Parent)
        {
            string? raw = current.Attribute("Visibility")?.Value.Trim();
            if (raw is null || raw == "Visible")
            {
                continue;
            }

            if (raw is "Collapsed" or "Hidden")
            {
                return false;
            }

            Match match = VisibilityBinding().Match(raw);
            if (!match.Success)
            {
                throw new InvalidOperationException($"Unsupported Visibility expression '{raw}' on <{current.Name.LocalName}>.");
            }

            string property = match.Groups["path"].Value;
            bool invert = match.Groups["conv"].Value switch
            {
                "BoolToVisibility" => false,
                "InverseBoolToVisibility" => true,
                string other => throw new InvalidOperationException($"Unsupported visibility converter '{other}'."),
            };

            if (!state.TryGetValue(property, out bool value))
            {
                throw new KeyNotFoundException($"Visibility guard depends on '{property}', which the test state does not define.");
            }

            if (value == invert)
            {
                return false;
            }
        }

        return true;
    }

    private static string? CommandBindingPath(string? raw)
    {
        if (raw is null)
        {
            return null;
        }

        Match match = CommandBinding().Match(raw.Trim());
        return match.Success ? match.Groups["path"].Value : null;
    }

    [GeneratedRegex(@"^\{Binding\s+(?:Path=)?(?<path>[\w.]+)\s*,\s*Converter=\{StaticResource\s+(?<conv>[\w.]+)\}\s*\}$")]
    private static partial Regex VisibilityBinding();

    [GeneratedRegex(@"^\{Binding\s+(?:Path=)?(?<path>[\w.]+)\s*\}$")]
    private static partial Regex CommandBinding();
}
