using System.IO;
using System.Reflection;
using System.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SubFloat.App.Infrastructure.Crash;
using SubFloat.App.Infrastructure.Logging;
using SubFloat.Core.Localization;

namespace SubFloat.App.Hosting;

/// <summary>
/// <c>--self-test</c>: headless checks that the build can start (CI runs it on the unzipped portable build, AC19).
/// It builds the service container from every feature module (with headless shell services, see
/// <see cref="ShellServices.AddHeadlessShellServices"/>), checks localisation, log redaction and crash-report
/// privacy, and, when run as the app itself, the RAM-light runtime settings. It writes no files, takes no
/// single-instance lock, starts no hosted service and opens no connection.
/// </summary>
public static class SelfTest
{
    private static readonly TimeSpan HostStopBudget = TimeSpan.FromSeconds(10);

    /// <param name="enforceRuntimeSettings">
    /// <c>true</c> when running as the app itself: the RAM-light GC settings from its runtime config must be active.
    /// A test host has its own runtime config, so tests pass <c>false</c> and the values are only reported.
    /// </param>
    public static int Run(AppLaunchContext context, IReadOnlyList<Assembly> moduleAssemblies, TextWriter output, bool enforceRuntimeSettings = false)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(moduleAssemblies);
        ArgumentNullException.ThrowIfNull(output);

        var redactor = new LogRedactor();
        (string Name, Func<string> Check)[] checks =
        [
            ("version", () => string.IsNullOrWhiteSpace(context.Version) ? throw new InvalidOperationException("no version") : context.Version),
            ("data-folders", () => $"mode {context.Paths.Mode}"),
            ("runtime", () => CheckRuntime(enforceRuntimeSettings)),
            ("modules", () => CheckModules(context, moduleAssemblies)),
            ("localization", CheckLocalization),
            ("log-privacy", CheckLogPrivacy),
            ("crash-report-privacy", () => CheckCrashReport(context)),
        ];

        bool passed = true;
        foreach ((string name, Func<string> check) in checks)
        {
            try
            {
                output.WriteLine($"self-test: {name} ok ({check()})");
            }
            catch (Exception ex)
            {
                passed = false;
                output.WriteLine($"self-test: {name} FAILED: {redactor.Redact($"{ex.GetType().Name}: {ex.Message}")}");
            }
        }

        output.WriteLine(passed ? "self-test: passed" : "self-test: failed");
        return passed ? ShellExitCodes.Ok : ShellExitCodes.Failure;
    }

    /// <summary>RAM-light runtime settings (SPEC §4.8/§4.9, DECISIONS LC-47).</summary>
    private static string CheckRuntime(bool enforce)
    {
        string conserve = AppContext.GetData("System.GC.ConserveMemory")?.ToString() ?? "unset";
        string retainVm = AppContext.GetData("System.GC.RetainVM")?.ToString() ?? "unset";
        string summary = $"server GC {GCSettings.IsServerGC}, conserve memory {conserve}, retain VM {retainVm}";

        if (enforce && (GCSettings.IsServerGC || conserve != "9" || !string.Equals(retainVm, "false", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("expected workstation GC, conserve memory 9, retain VM false; got " + summary);
        }

        return enforce ? summary : summary + "; reported only";
    }

    private static string CheckModules(AppLaunchContext context, IReadOnlyList<Assembly> assemblies)
    {
        List<IFeatureModule> modules = [];
        foreach (Assembly assembly in assemblies)
        {
            modules.AddRange(FeatureModuleDiscovery.Discover(assembly));
        }

        AppHost host = AppHost.Build(context, modules, services => services.AddHeadlessShellServices(context.Version));
        int pages;
        try
        {
            pages = host.Services.GetRequiredService<NavPageCatalog>().Pages.Count;
        }
        finally
        {
            if (!host.StopAsync(HostStopBudget).GetAwaiter().GetResult())
            {
                throw new InvalidOperationException("the service container did not shut down cleanly");
            }
        }

        return $"{modules.Count} modules, {pages} pages";
    }

    private static string CheckLocalization()
    {
        var localizer = new Localizer();
        foreach (string culture in new[] { "vi", "en" })
        {
            localizer.SetCulture(culture);
            if (string.IsNullOrWhiteSpace(localizer.GetString("Common", "AppName")))
            {
                throw new InvalidOperationException($"Common/AppName is missing for '{culture}'");
            }
        }

        return "vi, en";
    }

    private static string CheckLogPrivacy()
    {
        string key = "sk-" + new string('x', 24) + "selftest";
        const string spoken = "self test spoken words";
        var sink = new MemoryLogSink();
        using (var provider = new RedactingLoggerProvider(sink, new LogPrivacy(), new LogRedactor(), LogLevel.Information, TimeProvider.System))
        {
            ILogger logger = provider.CreateLogger("SubFloat.SelfTest");
            logger.LogInformation("Final {TranscriptText}; key {ApiKey}; detail {Detail}", spoken, key, "Authorization: Bearer " + key);
        }

        string line = sink.Lines.Count == 1 ? sink.Lines[0] : throw new InvalidOperationException("no log line");
        if (line.Contains(key, StringComparison.Ordinal) || line.Contains(spoken, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("a secret or transcript reached the log line");
        }

        return "secrets redacted, transcript omitted";
    }

    private static string CheckCrashReport(AppLaunchContext context)
    {
        const string spoken = "self test spoken words";
        var error = new InvalidOperationException("self-test failure");
        error.Data["transcript"] = spoken;
        string report = new CrashReportWriter(context.Paths.LogsDirectory, context.Version, new LogRedactor(), TimeProvider.System)
            .Render(error, "self-test", isTerminating: false);
        if (report.Contains(spoken, StringComparison.Ordinal) || !report.Contains(nameof(InvalidOperationException), StringComparison.Ordinal))
        {
            throw new InvalidOperationException("the crash report is not transcript-free");
        }

        return "no transcript";
    }
}
