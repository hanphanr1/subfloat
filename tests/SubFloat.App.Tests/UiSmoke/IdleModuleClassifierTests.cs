using Xunit;

namespace SubFloat.App.Tests.UiSmoke;

public sealed class IdleModuleClassifierTests
{
    [Theory]
    [InlineData("ggml-cpu-whisper.dll", IdleModuleClassifier.NativeAsrCt2Audio)]
    [InlineData("whisper.dll", IdleModuleClassifier.NativeAsrCt2Audio)]
    [InlineData("Whisper.net.dll", IdleModuleClassifier.NativeAsrCt2Audio)]
    [InlineData("sherpa-onnx.dll", IdleModuleClassifier.NativeAsrCt2Audio)]
    [InlineData("sherpa-onnx-c-api.dll", IdleModuleClassifier.NativeAsrCt2Audio)]
    [InlineData("onnxruntime.dll", IdleModuleClassifier.NativeAsrCt2Audio)]
    [InlineData("subfloat_ct2.dll", IdleModuleClassifier.NativeAsrCt2Audio)]
    [InlineData("ctranslate2.dll", IdleModuleClassifier.NativeAsrCt2Audio)]
    [InlineData("llama.dll", IdleModuleClassifier.NativeAsrCt2Audio)]
    [InlineData("LLamaSharp.dll", IdleModuleClassifier.NativeAsrCt2Audio)]
    [InlineData("NAudio.Wasapi.dll", IdleModuleClassifier.NativeAsrCt2Audio)]
    [InlineData("Wpf.Ui.dll", IdleModuleClassifier.WpfUi)]
    [InlineData("SubFloat.exe", IdleModuleClassifier.SubFloat)]
    [InlineData("SubFloat.Core.dll", IdleModuleClassifier.SubFloat)]
    [InlineData("H.NotifyIcon.Wpf.dll", IdleModuleClassifier.TrayAndMvvm)]
    [InlineData("CommunityToolkit.Mvvm.dll", IdleModuleClassifier.TrayAndMvvm)]
    [InlineData("PresentationFramework.dll", IdleModuleClassifier.WpfDirectXAndWarp)]
    [InlineData("wpfgfx_cor3.dll", IdleModuleClassifier.WpfDirectXAndWarp)]
    [InlineData("d3d10warp.dll", IdleModuleClassifier.WpfDirectXAndWarp)]
    [InlineData("coreclr.dll", IdleModuleClassifier.DotnetRuntimeAndBcl)]
    [InlineData("System.Private.CoreLib.dll", IdleModuleClassifier.DotnetRuntimeAndBcl)]
    [InlineData("ntdll.dll", IdleModuleClassifier.WindowsOsAndOther)]
    public void Classifies_known_modules_into_expected_categories(string moduleName, string expectedCategory)
    {
        Assert.Equal(expectedCategory, IdleModuleClassifier.Classify(moduleName));
    }

    [Fact]
    public void Analyze_aggregates_sizes_flags_wpf_ui_and_native_asr_ct2_audio_modules()
    {
        IdleModuleEntry[] sample =
        [
            new("SubFloat.exe", 512 * 1024),
            new("SubFloat.dll", 2 * 1024 * 1024),
            new("coreclr.dll", 6 * 1024 * 1024),
            new("PresentationCore.dll", 8 * 1024 * 1024),
            new("H.NotifyIcon.Wpf.dll", 256 * 1024),
            new("ntdll.dll", 2 * 1024 * 1024),
        ];

        IdleModuleBreakdown clean = IdleModuleClassifier.Analyze(sample);
        Assert.Equal(6, clean.TotalModules);
        Assert.False(clean.WpfUiLoaded);
        Assert.Empty(clean.WpfUiModules);
        Assert.Empty(clean.NativeAsrCt2AudioModules);
        Assert.Equal(2, clean.Categories[IdleModuleClassifier.SubFloat].Count);
        Assert.Equal(2.5, clean.Categories[IdleModuleClassifier.SubFloat].TotalImageMb, precision: 2);

        IdleModuleBreakdown polluted = IdleModuleClassifier.Analyze(
            [.. sample, new("Wpf.Ui.dll", 6 * 1024 * 1024), new("subfloat_ct2.dll", 12 * 1024 * 1024), new("NAudio.Wasapi.dll", 512 * 1024)]);
        Assert.True(polluted.WpfUiLoaded);
        Assert.Equal(["Wpf.Ui.dll"], polluted.WpfUiModules);
        Assert.Equal(["NAudio.Wasapi.dll", "subfloat_ct2.dll"], polluted.NativeAsrCt2AudioModules);
    }

    [Fact]
    public void TryParseStartupManagedHeapMb_extracts_latest_logged_heap_size()
    {
        const string log = """
            2026-12-07T02:00:00Z [INF] SubFloat.Shell: SubFloat 0.1.0 started (Command=Run).
            2026-12-07T02:00:00Z [INF] SubFloat.Shell: Startup memory: managedHeap=6.42 MB.
            """;

        Assert.True(IdleModuleClassifier.TryParseStartupManagedHeapMb(log, out double mb));
        Assert.Equal(6.42, mb, precision: 2);
        Assert.False(IdleModuleClassifier.TryParseStartupManagedHeapMb("no heap line", out _));
    }
}
