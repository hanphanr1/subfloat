using System.IO;
using SubFloat.App.Tests.Design;
using Xunit;

namespace SubFloat.App.Tests.Overlay.Captions;

/// <summary>
/// Source-level contract of the caption renderer: its XAML passes the design token lint with zero violations, and no
/// caption code polls or ticks per frame (idle overlay = no CPU).
/// </summary>
public sealed class CaptionSourceContractTests
{
    private static readonly string CaptionsDir = Path.Combine(DesignTestPaths.AppRoot, "Features", "Overlay", "Captions");

    private static readonly string[] ForbiddenInCode =
    [
        "CompositionTarget.Rendering",
        "DispatcherTimer",
        "System.Threading.Timer",
        "System.Timers",
        "PeriodicTimer",
        "Task.Delay",
        "Thread.Sleep",
        "RepeatBehavior.Forever",
        "SpeedRatio",
        "AutoReverse",
        ".From =",
        "From =",
    ];

    [Fact]
    public void Caption_xaml_passes_the_token_and_motion_lint_with_zero_violations()
    {
        string[] files = Directory.GetFiles(CaptionsDir, "*.xaml");
        Assert.NotEmpty(files);

        foreach (string file in files)
        {
            string relative = Path.GetRelativePath(DesignTestPaths.AppRoot, file).Replace('\\', '/');
            IReadOnlyList<string> violations = XamlTokenLinter.LintXaml(File.ReadAllText(file), relative, isDesignFile: false);
            Assert.True(violations.Count == 0, string.Join('\n', violations));
        }
    }

    [Fact]
    public void Caption_xaml_declares_no_storyboards_because_motion_runs_from_the_catalog()
    {
        foreach (string file in Directory.GetFiles(CaptionsDir, "*.xaml"))
        {
            string xaml = File.ReadAllText(file);
            Assert.DoesNotContain("Storyboard", xaml, StringComparison.Ordinal);
            Assert.DoesNotContain("Animation", xaml, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Painting_a_caption_line_allocates_no_transforms()
    {
        string code = File.ReadAllText(Path.Combine(CaptionsDir, "OutlinedCaptionLine.Wpf.cs"));

        Assert.DoesNotContain("new TranslateTransform(", code, StringComparison.Ordinal);
        Assert.DoesNotContain("new ScaleTransform(", code, StringComparison.Ordinal);
    }

    [Fact]
    public void Caption_code_has_no_polling_timers_per_frame_hooks_or_unbounded_timelines()
    {
        string[] files = Directory.GetFiles(CaptionsDir, "*.cs");
        Assert.NotEmpty(files);

        foreach (string file in files)
        {
            string code = File.ReadAllText(file);
            foreach (string forbidden in ForbiddenInCode)
            {
                Assert.False(code.Contains(forbidden, StringComparison.Ordinal), $"{Path.GetFileName(file)} contains '{forbidden}'");
            }
        }
    }
}
