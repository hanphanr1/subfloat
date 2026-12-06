using System.IO;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using SubFloat.App.Tests.Design;
using Xunit;

namespace SubFloat.App.Tests.History;

/// <summary>
/// Structural XAML verification for <c>HistoryView.xaml</c> (runs headlessly on Linux and Windows):
/// verifies SPEC §5 token discipline, virtualisation on both session and entry lists, 40 px rows,
/// tabular timestamps in fixed-width containers, keyboard Esc cancellation on modal dialogs,
/// and resource-key / property-type resolution against <c>Design/*.xaml</c>.
/// </summary>
public sealed partial class HistoryXamlContractTests
{
    private static readonly XNamespace WpfNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void History_view_xaml_passes_token_and_motion_lint()
    {
        string path = Path.Combine(DesignTestPaths.AppRoot, "Features", "History", "HistoryView.xaml");
        Assert.True(File.Exists(path), $"Expected HistoryView.xaml at '{path}'.");

        IReadOnlyList<string> violations = XamlTokenLinter.LintXaml(
            File.ReadAllText(path),
            "Features/History/HistoryView.xaml",
            isDesignFile: false);

        Assert.True(
            violations.Count == 0,
            "HistoryView.xaml failed token lint:\n" + string.Join('\n', violations));
    }

    [Fact]
    public void Session_and_entry_lists_enable_recycling_virtualisation_and_40px_rows()
    {
        XDocument doc = LoadHistoryView();

        XElement sessionList = FindByName(doc, "SessionList");
        AssertVirtualised(sessionList, "SessionList");

        XElement entryList = FindByName(doc, "EntryList");
        AssertVirtualised(entryList, "EntryList");

        // Both lists must reference Layout.RowHeight (40 px) directly or via SubFloat.ListBoxItem.Row.
        string raw = doc.ToString();
        Assert.Contains("Layout.RowHeight", raw, StringComparison.Ordinal);
        Assert.Contains("SubFloat.ListBoxItem.Row", raw, StringComparison.Ordinal);
    }

    [Fact]
    public void Entry_timestamps_use_tabular_numerals_inside_fixed_width_container()
    {
        XDocument doc = LoadHistoryView();

        XElement? timestampBlock = doc.Descendants(WpfNs + "TextBlock")
            .FirstOrDefault(e => e.Attribute("Text")?.Value.Contains("TimestampText", StringComparison.Ordinal) == true);

        Assert.NotNull(timestampBlock);

        string styleAttr = timestampBlock!.Attribute("Style")?.Value ?? string.Empty;
        string numeralAttr = timestampBlock.Attribute("Typography.NumeralAlignment")?.Value ?? string.Empty;
        Assert.True(
            styleAttr.Contains("Text.Tabular", StringComparison.Ordinal)
            || string.Equals(numeralAttr, "Tabular", StringComparison.Ordinal),
            "Entry timestamps must use tabular figures (Text.Tabular / Text.TabularMuted or Typography.NumeralAlignment='Tabular').");

        // Verify fixed-width container (either on the TextBlock itself or its owning ColumnDefinition).
        bool hasFixedWidth = timestampBlock.Attribute("Width") is not null;
        if (!hasFixedWidth)
        {
            XElement? parentGrid = timestampBlock.Ancestors(WpfNs + "Grid").FirstOrDefault();
            XElement? firstCol = parentGrid?.Element(WpfNs + "Grid.ColumnDefinitions")?.Elements(WpfNs + "ColumnDefinition").FirstOrDefault();
            string? colWidth = firstCol?.Attribute("Width")?.Value;
            hasFixedWidth = !string.IsNullOrWhiteSpace(colWidth)
                && !string.Equals(colWidth, "Auto", StringComparison.OrdinalIgnoreCase)
                && !colWidth.Contains('*', StringComparison.Ordinal);
        }

        Assert.True(hasFixedWidth, "Entry timestamp must sit inside a fixed-width container so scrolling/filtering never shifts layout.");
    }

    [Fact]
    public void Confirmation_and_export_dialogs_support_escape_cancel_and_safe_cancel_button()
    {
        XDocument doc = LoadHistoryView();

        XElement confirmLayer = FindByName(doc, "ConfirmationLayer");
        Assert.Contains(
            confirmLayer.Descendants(WpfNs + "KeyBinding"),
            kb => string.Equals(kb.Attribute("Key")?.Value, "Escape", StringComparison.Ordinal)
                && (kb.Attribute("Command")?.Value.Contains("CancelConfirmationCommand", StringComparison.Ordinal) ?? false));
        Assert.NotNull(FindByName(doc, "ConfirmCancelButton"));

        XElement exportLayer = FindByName(doc, "ExportLayer");
        Assert.Contains(
            exportLayer.Descendants(WpfNs + "KeyBinding"),
            kb => string.Equals(kb.Attribute("Key")?.Value, "Escape", StringComparison.Ordinal)
                && (kb.Attribute("Command")?.Value.Contains("CancelExportDialogCommand", StringComparison.Ordinal) ?? false));

        // m2: export confirm button swaps copy while exporting.
        XElement exportConfirm = FindByName(doc, "ExportConfirmButton");
        Assert.Contains("ExportConfirmButtonText", exportConfirm.Attribute("Content")?.Value ?? string.Empty, StringComparison.Ordinal);

        // M1: dedicated loading and load-error cards exist and bind their state flags.
        XElement loadingCard = FindByName(doc, "SessionsLoadingCard");
        Assert.Contains("ShowSessionsLoadingCard", loadingCard.Attribute("Visibility")?.Value ?? string.Empty, StringComparison.Ordinal);
        XElement errorCard = FindByName(doc, "SessionsLoadErrorCard");
        Assert.Contains("IsSessionsLoadErrorState", errorCard.Attribute("Visibility")?.Value ?? string.Empty, StringComparison.Ordinal);
        Assert.NotNull(FindByName(doc, "SessionsLoadErrorRefreshButton"));

        // m4: entry list hides while loading a newly selected session.
        XElement entryList = FindByName(doc, "EntryList");
        Assert.Contains("ShowEntriesList", entryList.Attribute("Visibility")?.Value ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_static_and_dynamic_resource_key_resolves_against_design_or_local_resources_with_matching_type()
    {
        XDocument doc = LoadHistoryView();
        Dictionary<string, string> knownResources = LoadDesignResources();

        foreach (XElement res in doc.Descendants(WpfNs + "UserControl.Resources").Elements())
        {
            string? key = res.Attribute(XamlNs + "Key")?.Value;
            if (!string.IsNullOrEmpty(key))
            {
                knownResources[key] = res.Name.LocalName;
            }
        }

        List<string> missing = [];
        List<string> typeMismatches = [];

        foreach (XElement element in doc.Descendants())
        {
            foreach (XAttribute attr in element.Attributes())
            {
                Match match = ResourceRefRegex().Match(attr.Value);
                if (!match.Success)
                {
                    continue;
                }

                string key = match.Groups["key"].Value;
                if (!knownResources.TryGetValue(key, out string? resType))
                {
                    missing.Add($"{element.Name.LocalName}.{attr.Name.LocalName} -> '{key}'");
                    continue;
                }

                // Catch WPF's classic GridLength vs sys:Double mismatch (ColumnDefinition.Width / RowDefinition.Height).
                if ((element.Name.LocalName == "ColumnDefinition" && attr.Name.LocalName == "Width")
                    || (element.Name.LocalName == "RowDefinition" && attr.Name.LocalName == "Height"))
                {
                    if (string.Equals(resType, "Double", StringComparison.Ordinal))
                    {
                        typeMismatches.Add($"{element.Name.LocalName}.{attr.Name.LocalName} binds to sys:Double '{key}' instead of GridLength.");
                    }
                }
            }
        }

        Assert.True(missing.Count == 0, "Unresolved resource keys:\n" + string.Join('\n', missing));
        Assert.True(typeMismatches.Count == 0, "Resource type mismatches:\n" + string.Join('\n', typeMismatches));
    }

    private static void AssertVirtualised(XElement list, string name)
    {
        Assert.Equal("True", list.Attribute("VirtualizingPanel.IsVirtualizing")?.Value);
        Assert.Equal("Recycling", list.Attribute("VirtualizingPanel.VirtualizationMode")?.Value);
        Assert.Equal("True", list.Attribute("ScrollViewer.CanContentScroll")?.Value);
    }

    private static XDocument LoadHistoryView()
    {
        string path = Path.Combine(DesignTestPaths.AppRoot, "Features", "History", "HistoryView.xaml");
        return XDocument.Load(path);
    }

    private static XElement FindByName(XDocument doc, string xName)
    {
        XElement? element = doc.Descendants().FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == xName);
        Assert.True(element is not null, $"Expected x:Name='{xName}' in HistoryView.xaml.");
        return element!;
    }

    private static Dictionary<string, string> LoadDesignResources()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        string designDir = Path.Combine(DesignTestPaths.AppRoot, "Design");
        foreach (string file in Directory.EnumerateFiles(designDir, "*.xaml"))
        {
            XDocument doc = XDocument.Load(file);
            foreach (XElement el in doc.Root?.Elements() ?? [])
            {
                string? key = el.Attribute(XamlNs + "Key")?.Value;
                if (!string.IsNullOrEmpty(key))
                {
                    map[key] = el.Name.LocalName;
                }
            }
        }

        return map;
    }

    [GeneratedRegex(@"^\{(?:StaticResource|DynamicResource)\s+(?<key>[^}\s]+)\}$", RegexOptions.CultureInvariant)]
    private static partial Regex ResourceRefRegex();
}
