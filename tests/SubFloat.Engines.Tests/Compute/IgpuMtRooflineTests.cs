using SubFloat.Core.Settings;
using SubFloat.Engines.Compute;
using Xunit;

namespace SubFloat.Engines.Tests.Compute;

/// <summary>
/// Deterministic hardware-roofline and footprint verification tests supporting <c>docs/IGPU-MT-SPIKE.md</c>.
/// Pure BCL math plus existing <see cref="ComputeSelector"/> fallback checks; zero external dependencies,
/// zero model downloads, and zero production changes under <c>src/</c>.
/// </summary>
public sealed class IgpuMtRooflineTests
{
    // Verified directly from opus-mt-tc-big-en-vi/model.bin (CT2 v4.9.2 int8, TransformerSpec rev 7).
    private const int HiddenDim = 1024;
    private const int FeedForwardDim = 4096;
    private const int EncoderLayers = 6;
    private const int DecoderLayers = 6;
    private const int SharedVocabSize = 57_538;
    private const int TargetSpmVocabSize = 32_000;
    private const int NonKhmerTargetVocabSize = 23_563;
    private const long PerStepMiscAndKvBytes = 1_500_000;

    // Intel Core i5-1145G7 Iris Xe Graphics (80 EU, 8 FP32 ALU/EU, FMA = 2 ops/clk).
    private const int IrisXeExecutionUnits = 80;
    private const double IrisXeSustainedClockGhz = 1.10;
    private const double IrisXeMaxBoostClockGhz = 1.30;
    private const double Ddr4SustainedBandwidthGbs = 36.0;
    private const double Lpddr4xSustainedBandwidthGbs = 48.0;

    // Measured Windows CI Dual + Standard active private memory and RULES-LIGHT hard cap.
    private const double MeasuredWindowsDualStandardPrivateMb = 609.9;
    private const double RulesLightDualStandardCeilingMb = 650.0;

    [Fact]
    public void Opus_mt_tc_big_per_step_decoder_weights_match_inspected_architecture()
    {
        long encoderMatrixWeights = EncoderLayers * ((4L * HiddenDim * HiddenDim) + (2L * HiddenDim * FeedForwardDim));
        long decoderSelfAttention = 4L * HiddenDim * HiddenDim;
        long decoderCrossAttentionQueryOut = 2L * HiddenDim * HiddenDim; // K/V cached after step 0
        long decoderFeedForward = 2L * HiddenDim * FeedForwardDim;
        long decoderLayerStepWeights = DecoderLayers * (decoderSelfAttention + decoderCrossAttentionQueryOut + decoderFeedForward);
        long lmHeadWeights = (long)SharedVocabSize * HiddenDim;
        long totalPerStepWeights = decoderLayerStepWeights + lmHeadWeights;

        Assert.Equal(75_497_472L, encoderMatrixWeights);
        Assert.Equal(88_080_384L, decoderLayerStepWeights);
        Assert.Equal(58_918_912L, lmHeadWeights);
        Assert.Equal(146_999_296L, totalPerStepWeights);

        double lmHeadShare = (double)lmHeadWeights / totalPerStepWeights;
        Assert.InRange(lmHeadShare, 0.400, 0.402);
    }

    [Fact]
    public void Batch_one_autoregressive_decode_is_strongly_memory_bandwidth_bound_on_iris_xe()
    {
        // FP16 throughput = 2 * FP32; INT8 DP4a = 4 * FP32.
        double fp32TflopsSustained = IrisXeExecutionUnits * 8.0 * 2.0 * IrisXeSustainedClockGhz / 1000.0;
        double fp16TflopsSustained = fp32TflopsSustained * 2.0;
        double fp16TflopsBoost = (IrisXeExecutionUnits * 8.0 * 2.0 * IrisXeMaxBoostClockGhz / 1000.0) * 2.0;

        double fp16RidgePointSustained = (fp16TflopsSustained * 1000.0) / Lpddr4xSustainedBandwidthGbs;
        double fp16RidgePointBoost = (fp16TflopsBoost * 1000.0) / Lpddr4xSustainedBandwidthGbs;

        // Batch=1 GEMV arithmetic intensity: 2 FLOPs per weight -> 1.0 FLOP/byte (FP16), 2.0 FLOPs/byte (INT8).
        const double fp16BatchOneIntensity = 1.0;
        const double int8BatchOneIntensity = 2.0;

        Assert.InRange(fp16TflopsSustained, 2.80, 2.84);
        Assert.InRange(fp16TflopsBoost, 3.31, 3.35);
        Assert.InRange(fp16RidgePointSustained, 58.0, 59.5);
        Assert.InRange(fp16RidgePointBoost, 68.5, 70.0);

        Assert.True(fp16RidgePointSustained / fp16BatchOneIntensity > 50.0);
        Assert.True((fp16RidgePointSustained * 2.0) / int8BatchOneIntensity > 50.0);
    }

    [Theory]
    [InlineData(2.0, Ddr4SustainedBandwidthGbs, 35, 285.0, 290.0)]
    [InlineData(2.0, Lpddr4xSustainedBandwidthGbs, 35, 213.0, 218.0)]
    [InlineData(1.0, Ddr4SustainedBandwidthGbs, 35, 142.0, 147.0)]
    [InlineData(1.0, Lpddr4xSustainedBandwidthGbs, 35, 106.0, 111.0)]
    [InlineData(2.0, Ddr4SustainedBandwidthGbs, 45, 366.0, 372.0)]
    [InlineData(1.0, Lpddr4xSustainedBandwidthGbs, 45, 137.0, 142.0)]
    public void Shared_dram_bandwidth_floor_scales_with_precision_and_token_count(
        double bytesPerWeight,
        double sustainedBandwidthGbs,
        int targetTokens,
        double expectedMinMs,
        double expectedMaxMs)
    {
        const long perStepWeights = 146_999_296L;
        double stepBytes = (perStepWeights * bytesPerWeight) + PerStepMiscAndKvBytes;
        double msPerToken = (stepBytes / (sustainedBandwidthGbs * 1e9)) * 1000.0;
        double totalFloorMs = msPerToken * targetTokens;

        Assert.InRange(totalFloorMs, expectedMinMs, expectedMaxMs);
    }

    [Fact]
    public void Vocabulary_shortlist_cuts_int8_per_step_weight_traffic_without_gpu_dependencies()
    {
        const long decoderLayerWeights = 88_080_384L;
        double unprunedStepBytes = decoderLayerWeights + ((long)SharedVocabSize * HiddenDim) + PerStepMiscAndKvBytes;
        double targetSpmStepBytes = decoderLayerWeights + ((long)TargetSpmVocabSize * HiddenDim) + PerStepMiscAndKvBytes;
        double nonKhmerStepBytes = decoderLayerWeights + ((long)NonKhmerTargetVocabSize * HiddenDim) + PerStepMiscAndKvBytes;

        double targetSpmSavings = 1.0 - (targetSpmStepBytes / unprunedStepBytes);
        double nonKhmerSavings = 1.0 - (nonKhmerStepBytes / unprunedStepBytes);

        Assert.InRange(targetSpmSavings, 0.174, 0.178);
        Assert.InRange(nonKhmerSavings, 0.232, 0.236);
    }

    [Theory]
    [InlineData(120.0)] // OpenVINO Intel GPU INT8 conservative steady-state RAM+shared-VRAM delta
    [InlineData(280.0)] // DirectML FP16 conservative steady-state RAM+shared-VRAM delta
    public void Igpu_memory_overhead_exceeds_remaining_rules_light_headroom(double estimatedExtraMemoryMb)
    {
        double remainingHeadroomMb = RulesLightDualStandardCeilingMb - MeasuredWindowsDualStandardPrivateMb;

        Assert.InRange(remainingHeadroomMb, 40.0, 40.2);
        Assert.True(MeasuredWindowsDualStandardPrivateMb + estimatedExtraMemoryMb > RulesLightDualStandardCeilingMb);
    }

    [Fact]
    public void Compute_selector_falls_back_to_cpu_when_gpu_probe_fails_or_platform_unsupported()
    {
        var unsupportedEnv = new FakeGpuEnvironment
        {
            IsPlatformSupported = false,
            IsVulkanRuntimePresent = false,
        };
        var selector = new ComputeSelector(
            probe: new FakeGpuProbe(_ => throw new InvalidOperationException("Probe should not run when unsupported.")),
            fingerprintProvider: new FakeRuntimeFingerprintProvider("fp-v1"),
            environment: unsupportedEnv,
            runtimeControl: new FakeWhisperRuntimeControl());

        ComputeSelection selection = selector.Evaluate(new ComputeSettings { Mode = ComputeMode.Auto });

        Assert.Equal(ComputeBackend.Cpu, selection.EffectiveBackend);
        Assert.Equal(ComputeSelectionReason.PlatformUnsupported, selection.Reason);
        Assert.False(selection.NeedsProbe);
    }
}
