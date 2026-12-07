using System.Globalization;

namespace SubFloat.App.Tests.UiSmoke;

/// <summary>Snapshot of one loaded OS/managed module inside a process (name + mapped image size).</summary>
public sealed record IdleModuleEntry(string Name, long MemoryBytes);

/// <summary>Per-category summary of loaded modules at idle.</summary>
public sealed record IdleModuleCategorySummary(
    int Count,
    double TotalImageMb,
    IReadOnlyList<string> TopModules);

/// <summary>Structured breakdown of all loaded process modules at tray-only idle (SPEC §4.9 / AC22).</summary>
public sealed record IdleModuleBreakdown(
    int TotalModules,
    double TotalImageMb,
    bool WpfUiLoaded,
    IReadOnlyList<string> WpfUiModules,
    IReadOnlyList<string> NativeAsrCt2AudioModules,
    IReadOnlyDictionary<string, IdleModuleCategorySummary> Categories);

/// <summary>
/// Categorizes loaded process modules for AC22 idle-RAM diagnostics and verifies zero ASR/CT2/LLama/NAudio
/// native libraries and zero WPF-UI assemblies are loaded while sitting idle in the system tray.
/// </summary>
public static class IdleModuleClassifier
{
    public const string NativeAsrCt2Audio = "nativeAsrCt2Audio";
    public const string WpfUi = "wpfUi";
    public const string SubFloat = "subFloat";
    public const string TrayAndMvvm = "trayAndMvvm";
    public const string WpfDirectXAndWarp = "wpfDirectXAndWarp";
    public const string DotnetRuntimeAndBcl = "dotnetRuntimeAndBcl";
    public const string WindowsOsAndOther = "windowsOsAndOther";

    private const int MaxTopModulesPerCategory = 8;
    private const string StartupManagedHeapPrefix = "Startup memory: managedHeap=";

    public static string Classify(string moduleName)
    {
        if (string.IsNullOrWhiteSpace(moduleName))
        {
            return WindowsOsAndOther;
        }

        string lower = moduleName.Trim().ToLowerInvariant();

        if (lower.Contains("whisper", StringComparison.Ordinal)
            || lower.Contains("ggml", StringComparison.Ordinal)
            || lower.Contains("sherpa-onnx", StringComparison.Ordinal)
            || lower.Contains("onnxruntime", StringComparison.Ordinal)
            || lower.Contains("subfloat_ct2", StringComparison.Ordinal)
            || lower.Contains("ctranslate2", StringComparison.Ordinal)
            || lower.Contains("llama", StringComparison.Ordinal)
            || lower.StartsWith("naudio", StringComparison.Ordinal))
        {
            return NativeAsrCt2Audio;
        }

        if (lower.StartsWith("wpf.ui", StringComparison.Ordinal))
        {
            return WpfUi;
        }

        if (lower.StartsWith("subfloat", StringComparison.Ordinal))
        {
            return SubFloat;
        }

        if (lower.StartsWith("h.notifyicon", StringComparison.Ordinal)
            || lower.StartsWith("communitytoolkit", StringComparison.Ordinal)
            || lower.StartsWith("velopack", StringComparison.Ordinal)
            || lower.StartsWith("nuget", StringComparison.Ordinal))
        {
            return TrayAndMvvm;
        }

        if (lower.StartsWith("presentation", StringComparison.Ordinal)
            || lower.StartsWith("windowsbase", StringComparison.Ordinal)
            || lower.StartsWith("wpfgfx", StringComparison.Ordinal)
            || lower.StartsWith("penimc", StringComparison.Ordinal)
            || lower.StartsWith("directwriteforwarder", StringComparison.Ordinal)
            || lower.StartsWith("d3d", StringComparison.Ordinal)
            || lower.StartsWith("dxgi", StringComparison.Ordinal)
            || lower.StartsWith("dwrite", StringComparison.Ordinal)
            || lower.StartsWith("windowscodecs", StringComparison.Ordinal)
            || lower.StartsWith("uiautomation", StringComparison.Ordinal)
            || lower.StartsWith("reachframework", StringComparison.Ordinal)
            || lower.StartsWith("milcore", StringComparison.Ordinal)
            || lower.StartsWith("system.xaml", StringComparison.Ordinal))
        {
            return WpfDirectXAndWarp;
        }

        if (lower.StartsWith("coreclr", StringComparison.Ordinal)
            || lower.StartsWith("clrjit", StringComparison.Ordinal)
            || lower.StartsWith("clrcompression", StringComparison.Ordinal)
            || lower.StartsWith("hostfxr", StringComparison.Ordinal)
            || lower.StartsWith("hostpolicy", StringComparison.Ordinal)
            || lower.StartsWith("system.", StringComparison.Ordinal)
            || lower.StartsWith("microsoft.", StringComparison.Ordinal)
            || lower.StartsWith("mscorlib", StringComparison.Ordinal)
            || lower.StartsWith("netstandard", StringComparison.Ordinal)
            || lower.StartsWith("vcruntime", StringComparison.Ordinal)
            || lower.StartsWith("ucrtbase", StringComparison.Ordinal)
            || lower.StartsWith("msvcp", StringComparison.Ordinal)
            || lower.StartsWith("concrt", StringComparison.Ordinal))
        {
            return DotnetRuntimeAndBcl;
        }

        return WindowsOsAndOther;
    }

    public static IdleModuleBreakdown Analyze(IEnumerable<IdleModuleEntry> modules)
    {
        ArgumentNullException.ThrowIfNull(modules);

        string[] categoryOrder =
        [
            SubFloat,
            WpfUi,
            NativeAsrCt2Audio,
            TrayAndMvvm,
            WpfDirectXAndWarp,
            DotnetRuntimeAndBcl,
            WindowsOsAndOther,
        ];

        var grouped = new Dictionary<string, List<IdleModuleEntry>>(StringComparer.Ordinal);
        foreach (string key in categoryOrder)
        {
            grouped[key] = [];
        }

        int totalCount = 0;
        long totalBytes = 0;

        foreach (IdleModuleEntry entry in modules)
        {
            long bytes = Math.Max(0L, entry.MemoryBytes);
            string category = Classify(entry.Name);
            grouped[category].Add(new IdleModuleEntry(entry.Name, bytes));
            totalCount++;
            totalBytes += bytes;
        }

        var summaries = new Dictionary<string, IdleModuleCategorySummary>(StringComparer.Ordinal);
        foreach (string key in categoryOrder)
        {
            List<IdleModuleEntry> list = grouped[key];
            long catBytes = 0;
            foreach (IdleModuleEntry e in list)
            {
                catBytes += e.MemoryBytes;
            }

            List<string> top = list
                .OrderByDescending(e => e.MemoryBytes)
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .Take(MaxTopModulesPerCategory)
                .Select(e => string.Create(CultureInfo.InvariantCulture, $"{e.Name} ({e.MemoryBytes / (1024.0 * 1024.0):F2} MB)"))
                .ToList();

            summaries[key] = new IdleModuleCategorySummary(
                list.Count,
                Math.Round(catBytes / (1024.0 * 1024.0), 2),
                top);
        }

        List<string> wpfUiModules = grouped[WpfUi]
            .Select(e => e.Name)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        List<string> nativeModules = grouped[NativeAsrCt2Audio]
            .Select(e => e.Name)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new IdleModuleBreakdown(
            TotalModules: totalCount,
            TotalImageMb: Math.Round(totalBytes / (1024.0 * 1024.0), 2),
            WpfUiLoaded: wpfUiModules.Count > 0,
            WpfUiModules: wpfUiModules,
            NativeAsrCt2AudioModules: nativeModules,
            Categories: summaries);
    }

    public static bool TryParseStartupManagedHeapMb(string logText, out double managedHeapMb)
    {
        managedHeapMb = 0;
        if (string.IsNullOrWhiteSpace(logText))
        {
            return false;
        }

        int idx = logText.LastIndexOf(StartupManagedHeapPrefix, StringComparison.Ordinal);
        if (idx < 0)
        {
            return false;
        }

        int valueStart = idx + StartupManagedHeapPrefix.Length;
        int suffixIdx = logText.IndexOf(" MB", valueStart, StringComparison.Ordinal);
        if (suffixIdx <= valueStart)
        {
            return false;
        }

        string token = logText[valueStart..suffixIdx].Trim();
        return double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out managedHeapMb);
    }
}
