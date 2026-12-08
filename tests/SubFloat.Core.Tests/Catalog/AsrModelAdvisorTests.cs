using SubFloat.Core.Catalog;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Catalog;

public sealed class AsrModelAdvisorTests
{
    private const long GiB = 1024L * 1024 * 1024;
    private static readonly ModelCatalog Catalog = ModelCatalog.LoadDefault();

    [Theory]
    // Low memory always gets the lightest model, GPU or not.
    [InlineData(4, GpuProbeResult.Unknown, false, "whisper-tiny")]
    [InlineData(8, GpuProbeResult.Passed, false, "whisper-tiny")]
    [InlineData(8, GpuProbeResult.Failed, false, "whisper-tiny")]
    [InlineData(0, GpuProbeResult.Passed, false, "whisper-tiny")]
    // CPU-only decoding (no Vulkan, or CPU forced) gets the fast base model even with plenty of memory.
    [InlineData(16, GpuProbeResult.Failed, false, "whisper-base")]
    [InlineData(32, GpuProbeResult.Passed, true, "whisper-base")]
    // A machine whose GPU probe has not passed yet decodes on the CPU: never the small model (field report: 16 GiB,
    // CPU-only laptop got whisper-small-q5_1 because the probe had not run before the recommendation).
    [InlineData(16, GpuProbeResult.Unknown, false, "whisper-base")]
    [InlineData(64, GpuProbeResult.Unknown, false, "whisper-base")]
    // A verified GPU with 16 GiB or more keeps the accurate default.
    [InlineData(16, GpuProbeResult.Passed, false, "whisper-small-q5_1")]
    // In between, the fast base model.
    [InlineData(12, GpuProbeResult.Passed, false, "whisper-base")]
    public void Recommends_a_model_the_machine_can_run_in_real_time(
        long memoryGiB, GpuProbeResult gpu, bool cpuOnly, string expected)
    {
        // Installed memory is reported a little short (firmware and GPU reservations).
        long reported = Math.Max(0, memoryGiB * GiB - 300L * 1024 * 1024);
        Assert.Equal(expected, AsrModelAdvisor.Recommend(Catalog, new HardwareProfile(reported, gpu, cpuOnly)));
    }

    [Theory]
    // Anything that decodes on the CPU gets the streaming English model: lighter and faster than any Whisper model.
    [InlineData(4, GpuProbeResult.Unknown, false, AsrModelAdvisor.StreamingEnglish)]
    [InlineData(16, GpuProbeResult.Failed, false, AsrModelAdvisor.StreamingEnglish)]
    [InlineData(16, GpuProbeResult.Unknown, false, AsrModelAdvisor.StreamingEnglish)]
    [InlineData(32, GpuProbeResult.Passed, true, AsrModelAdvisor.StreamingEnglish)]
    [InlineData(12, GpuProbeResult.Passed, false, AsrModelAdvisor.StreamingEnglish)]
    // A verified GPU with plenty of memory keeps the accurate English-only Whisper model.
    [InlineData(16, GpuProbeResult.Passed, false, "whisper-small.en-q5_1")]
    public void English_source_prefers_the_streaming_model_on_a_cpu(
        long memoryGiB, GpuProbeResult gpu, bool cpuOnly, string expected)
    {
        long reported = Math.Max(0, memoryGiB * GiB - 300L * 1024 * 1024);
        var profile = new HardwareProfile(reported, gpu, cpuOnly);
        Assert.Equal(expected, AsrModelAdvisor.Recommend(Catalog, profile, "en"));
        Assert.Equal(expected, AsrModelAdvisor.Recommend(Catalog, profile, "EN-us"));
    }

    [Fact]
    public void English_source_falls_back_to_the_english_only_whisper_model_without_the_streaming_pack()
    {
        ModelCatalog withoutStreaming = WithoutStreaming();
        var profile = new HardwareProfile(16 * GiB, GpuProbeResult.Unknown);
        Assert.Equal("whisper-base.en-q5_1", AsrModelAdvisor.Recommend(withoutStreaming, profile, "en"));
        Assert.Equal("whisper-tiny.en-q5_1", AsrModelAdvisor.Recommend(withoutStreaming, new HardwareProfile(4 * GiB, GpuProbeResult.Unknown), "en"));
    }

    [Fact]
    public void The_streaming_pack_is_a_published_english_only_asr_model()
    {
        ModelCatalogEntry entry = Catalog.GetRequired(AsrModelAdvisor.StreamingEnglish);
        Assert.Equal(ModelRole.Asr, entry.Role);
        Assert.True(entry.IsPublished);
        Assert.True(entry.IsMultiFile);
        Assert.False(entry.IsDefault);
        Assert.True(AsrModelAdvisor.IsEnglishOnly(entry.Id));
        Assert.True(AsrModelAdvisor.IsStreaming(entry.Id));
        Assert.True(AsrModelAdvisor.IsStreaming(AsrModelAdvisor.StreamingEnglishLight));
        Assert.True(AsrModelAdvisor.IsEnglishOnly(AsrModelAdvisor.StreamingEnglishLight));
        Assert.False(AsrModelAdvisor.IsStreaming("whisper-base.en-q5_1"));
        Assert.False(AsrModelAdvisor.IsStreaming(null));
    }

    [Theory]
    // Under 8 GiB RAM with local Opus-MT active -> Light streaming pack.
    [InlineData(4, true, AsrModelAdvisor.StreamingEnglishLight)]
    [InlineData(6, true, AsrModelAdvisor.StreamingEnglishLight)]
    [InlineData(0, true, AsrModelAdvisor.StreamingEnglishLight)]
    // Under 8 GiB RAM without local translation (Source-only or MiniMax) -> default Giga pack.
    [InlineData(4, false, AsrModelAdvisor.StreamingEnglish)]
    // 8 GiB or more (including firmware reporting slack) with local Opus-MT -> default Giga pack.
    [InlineData(8, true, AsrModelAdvisor.StreamingEnglish)]
    [InlineData(16, true, AsrModelAdvisor.StreamingEnglish)]
    public void Recommends_light_streaming_model_under_8gb_only_when_local_translation_is_active(
        long memoryGiB, bool localTranslationActive, string expected)
    {
        long reported = memoryGiB == 0 ? 0 : memoryGiB * GiB - 300L * 1024 * 1024;
        var profile = new HardwareProfile(reported, GpuProbeResult.Unknown);
        Assert.Equal(expected, AsrModelAdvisor.Recommend(Catalog, profile, "en", localTranslationActive));
    }

    [Fact]
    public void ForSource_falls_back_to_light_on_existing_install_and_under_8gb_with_local_translation()
    {
        // Existing install with only Light on disk keeps working without forced re-download.
        Assert.Equal(
            AsrModelAdvisor.StreamingEnglishLight,
            AsrModelAdvisor.ForSource(
                Catalog,
                AsrModelAdvisor.StreamingEnglish,
                "en",
                id => id == AsrModelAdvisor.StreamingEnglishLight));

        // When Giga IS installed on >= 8 GiB, Giga wins.
        Assert.Equal(
            AsrModelAdvisor.StreamingEnglish,
            AsrModelAdvisor.ForSource(
                Catalog,
                AsrModelAdvisor.StreamingEnglish,
                "en",
                id => id is AsrModelAdvisor.StreamingEnglish or AsrModelAdvisor.StreamingEnglishLight,
                hardware: new HardwareProfile(16 * GiB, GpuProbeResult.Unknown),
                localTranslationActive: true));

        // Under 8 GiB with local Opus-MT active auto-picks Light even if Giga is configured.
        Assert.Equal(
            AsrModelAdvisor.StreamingEnglishLight,
            AsrModelAdvisor.ForSource(
                Catalog,
                AsrModelAdvisor.StreamingEnglish,
                "en",
                id => id is AsrModelAdvisor.StreamingEnglish or AsrModelAdvisor.StreamingEnglishLight,
                hardware: new HardwareProfile(4 * GiB, GpuProbeResult.Unknown),
                localTranslationActive: true));

        // Under 8 GiB without local translation stays on Giga.
        Assert.Equal(
            AsrModelAdvisor.StreamingEnglish,
            AsrModelAdvisor.ForSource(
                Catalog,
                AsrModelAdvisor.StreamingEnglish,
                "en",
                id => id == AsrModelAdvisor.StreamingEnglish,
                hardware: new HardwareProfile(4 * GiB, GpuProbeResult.Unknown),
                localTranslationActive: false));
    }

    [Fact]
    public void Detect_supports_injected_memory_provider_for_deterministic_tests()
    {
        var profile = HardwareProfile.Detect(null, () => 6 * GiB);
        Assert.Equal(6 * GiB, profile.TotalMemoryBytes);
        Assert.True(AsrModelAdvisor.IsUnder8GiB(profile.TotalMemoryBytes));
    }

    [Theory]
    // A chosen Whisper model is kept for English even with the pack installed: the user picked it on purpose.
    [InlineData("whisper-small.en-q5_1", "en", new[] { AsrModelAdvisor.StreamingEnglish }, "whisper-small.en-q5_1")]
    [InlineData("whisper-base", "en-GB", new[] { AsrModelAdvisor.StreamingEnglish }, "whisper-base")]
    // The chosen pack streams English.
    [InlineData(AsrModelAdvisor.StreamingEnglish, "en-GB", new[] { AsrModelAdvisor.StreamingEnglish }, AsrModelAdvisor.StreamingEnglish)]
    // English without the pack keeps the configured Whisper model, or downloads the configured pack.
    [InlineData("whisper-base.en-q5_1", "en", new string[0], "whisper-base.en-q5_1")]
    [InlineData(AsrModelAdvisor.StreamingEnglish, "en", new string[0], AsrModelAdvisor.StreamingEnglish)]
    // Other sources and auto-detect never stream: the configured Whisper model, or an installed one for the source.
    [InlineData("whisper-base", "vi", new[] { AsrModelAdvisor.StreamingEnglish }, "whisper-base")]
    [InlineData("whisper-base", null, new[] { AsrModelAdvisor.StreamingEnglish }, "whisper-base")]
    [InlineData(AsrModelAdvisor.StreamingEnglish, "vi", new[] { AsrModelAdvisor.StreamingEnglish, "whisper-tiny" }, "whisper-tiny")]
    [InlineData(AsrModelAdvisor.StreamingEnglish, null, new[] { AsrModelAdvisor.StreamingEnglish, "whisper-base.en-q5_1" }, "whisper-base")]
    [InlineData(AsrModelAdvisor.StreamingEnglish, "ja", new[] { "whisper-small-q5_1" }, "whisper-small-q5_1")]
    public void Resolves_the_model_to_load_for_the_source(string configured, string? source, string[] installed, string expected)
        => Assert.Equal(expected, AsrModelAdvisor.ForSource(Catalog, configured, source, installed.Contains));

    [Theory]
    // A pack that failed to load this run is skipped for an installed Whisper model, else the one to download.
    [InlineData(AsrModelAdvisor.StreamingEnglish, new[] { AsrModelAdvisor.StreamingEnglish, "whisper-tiny.en-q5_1" }, "whisper-tiny.en-q5_1")]
    [InlineData(AsrModelAdvisor.StreamingEnglish, new[] { AsrModelAdvisor.StreamingEnglish, "whisper-small-q5_1" }, "whisper-small-q5_1")]
    [InlineData(AsrModelAdvisor.StreamingEnglish, new[] { AsrModelAdvisor.StreamingEnglish }, "whisper-base.en-q5_1")]
    [InlineData("whisper-small.en-q5_1", new[] { AsrModelAdvisor.StreamingEnglish, "whisper-small.en-q5_1" }, "whisper-small.en-q5_1")]
    public void A_failed_streaming_load_falls_back_to_whisper(string configured, string[] installed, string expected)
        => Assert.Equal(expected, AsrModelAdvisor.ForSource(Catalog, configured, "en", installed.Contains, streamingUsable: false));

    [Fact]
    public void Whisper_fallback_never_picks_an_english_only_model_for_other_sources()
    {
        string[] englishOnly = ["whisper-base.en-q5_1", "whisper-tiny.en-q5_1", AsrModelAdvisor.StreamingEnglish];
        Assert.Equal("whisper-base", AsrModelAdvisor.WhisperFor(Catalog, "vi", englishOnly.Contains));
        Assert.Equal("whisper-base.en-q5_1", AsrModelAdvisor.WhisperFor(Catalog, "en", englishOnly.Contains));
        Assert.Equal("whisper-base.en-q5_1", AsrModelAdvisor.WhisperFor(Catalog, "en", static _ => false));
        Assert.Equal("whisper-base", AsrModelAdvisor.WhisperFor(Catalog, null, static _ => false));
    }

    [Fact]
    public void The_streaming_model_is_never_a_step_on_the_whisper_ladder()
    {
        string[] everything = [.. Catalog.GetByRole(ModelRole.Asr).Select(static e => e.Id)];
        Assert.Equal(AsrModelAdvisor.StreamingEnglish, AsrModelAdvisor.StreamingEnglish);
        Assert.Null(AsrModelAdvisor.Faster(Catalog, AsrModelAdvisor.StreamingEnglish, everything.Contains, false, "en"));
        Assert.Null(AsrModelAdvisor.Faster(Catalog, AsrModelAdvisor.StreamingEnglishLight, everything.Contains, false, "en"));
        foreach (string current in everything)
        {
            foreach (string? source in new[] { "en", "vi", null })
            {
                Assert.NotEqual(AsrModelAdvisor.StreamingEnglish, AsrModelAdvisor.Faster(Catalog, current, everything.Contains, false, source));
                Assert.NotEqual(AsrModelAdvisor.StreamingEnglish, AsrModelAdvisor.Faster(Catalog, current, everything.Contains, true, source));
                Assert.NotEqual(AsrModelAdvisor.StreamingEnglishLight, AsrModelAdvisor.Faster(Catalog, current, everything.Contains, false, source));
                Assert.NotEqual(AsrModelAdvisor.StreamingEnglishLight, AsrModelAdvisor.Faster(Catalog, current, everything.Contains, true, source));
            }
        }
    }

    private static ModelCatalog WithoutStreaming()
    {
        string json = System.Text.Json.JsonSerializer.Serialize(new
        {
            entries = Catalog.Entries.Where(static e => e.Role == ModelRole.Asr && !e.IsMultiFile).Select(static e => new
            {
                id = e.Id,
                role = e.Role.ToString(),
                fileName = e.FileName,
                downloadUrl = e.DownloadUrl,
                bytes = e.Bytes,
                sha256 = e.Sha256,
                licence = e.Licence,
                licenceUrl = e.LicenceUrl,
                attribution = e.Attribution,
                isDefault = e.IsDefault,
            }),
        });
        return ModelCatalog.LoadFromJson(json);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("auto")]
    [InlineData("vi")]
    [InlineData("ja")]
    public void Other_or_unknown_sources_never_get_an_english_only_model(string? source)
    {
        var profile = new HardwareProfile(16 * GiB, GpuProbeResult.Unknown);
        Assert.Equal("whisper-base", AsrModelAdvisor.Recommend(Catalog, profile, source));
    }

    [Fact]
    public void Cpu_decoding_never_gets_a_small_model_whatever_the_memory()
    {
        foreach (GpuProbeResult gpu in new[] { GpuProbeResult.Unknown, GpuProbeResult.Failed })
        {
            foreach (string? source in new[] { null, "en", "vi" })
            {
                for (long gib = 0; gib <= 128; gib += 4)
                {
                    string? id = AsrModelAdvisor.Recommend(Catalog, new HardwareProfile(gib * GiB, gpu), source);
                    Assert.NotNull(id);
                    Assert.DoesNotContain("small", id, StringComparison.Ordinal);
                }
            }
        }
    }

    [Theory]
    [InlineData("whisper-tiny.en-q5_1", true)]
    [InlineData("whisper-base.en-q5_1", true)]
    [InlineData("whisper-small.en-q5_1", true)]
    [InlineData(AsrModelAdvisor.StreamingEnglish, true)]
    [InlineData("whisper-base", false)]
    [InlineData("whisper-small-q5_1", false)]
    public void Recognises_english_only_models(string id, bool expected)
        => Assert.Equal(expected, AsrModelAdvisor.IsEnglishOnly(id));

    [Fact]
    public void Detect_reads_the_probe_and_forced_cpu_mode()
    {
        var compute = new ComputeSettings { Mode = ComputeMode.Cpu, GpuProbe = new GpuProbeRecord { Result = GpuProbeResult.Passed } };
        var profile = HardwareProfile.Detect(compute);
        Assert.True(profile.CpuOnly);
        Assert.Equal(GpuProbeResult.Passed, profile.Gpu);
        Assert.True(profile.TotalMemoryBytes > 0);
        Assert.Equal(GpuProbeResult.Unknown, HardwareProfile.Detect(null).Gpu);
    }

    [Theory]
    [InlineData("whisper-small-q5_1", new[] { "whisper-base", "whisper-tiny" }, true, "whisper-base")]
    [InlineData("whisper-small-q5_1", new[] { "whisper-tiny" }, true, "whisper-tiny")]
    [InlineData("whisper-small-q5_1", new string[0], true, null)]
    [InlineData("whisper-small-q5_1", new string[0], false, "whisper-base")]
    [InlineData("whisper-base", new[] { "whisper-small-q5_1" }, true, null)]
    [InlineData("whisper-base", new string[0], false, "whisper-tiny")]
    [InlineData("whisper-tiny", new[] { "whisper-base" }, false, null)]
    public void Faster_steps_down_the_ladder_preferring_installed_models(
        string current, string[] installed, bool installedOnly, string? expected) =>
        Assert.Equal(expected, AsrModelAdvisor.Faster(Catalog, current, installed.Contains, installedOnly));

    [Theory]
    // English source: the English-only model of the next size down, installed first.
    [InlineData("whisper-small-q5_1", new string[0], false, "whisper-base.en-q5_1")]
    [InlineData("whisper-small-q5_1", new[] { "whisper-tiny.en-q5_1" }, false, "whisper-tiny.en-q5_1")]
    [InlineData("whisper-small-q5_1", new[] { "whisper-base" }, true, "whisper-base")]
    [InlineData("whisper-small-q5_1", new[] { "whisper-base", "whisper-tiny.en-q5_1" }, true, "whisper-tiny.en-q5_1")]
    [InlineData("whisper-small.en-q5_1", new string[0], false, "whisper-base.en-q5_1")]
    [InlineData("whisper-base.en-q5_1", new string[0], false, "whisper-tiny.en-q5_1")]
    [InlineData("whisper-tiny.en-q5_1", new string[0], false, null)]
    public void English_source_steps_down_to_english_only_models(
        string current, string[] installed, bool installedOnly, string? expected) =>
        Assert.Equal(expected, AsrModelAdvisor.Faster(Catalog, current, installed.Contains, installedOnly, "en"));

    [Theory]
    [InlineData(null)]
    [InlineData("vi")]
    public void Other_sources_never_step_down_to_an_english_only_model(string? source)
    {
        string[] everything = [.. Catalog.GetByRole(ModelRole.Asr).Select(static e => e.Id)];
        Assert.Equal("whisper-base", AsrModelAdvisor.Faster(Catalog, "whisper-small-q5_1", everything.Contains, true, source));
        Assert.Equal("whisper-tiny", AsrModelAdvisor.Faster(Catalog, "whisper-base", everything.Contains, false, source));
        Assert.Null(AsrModelAdvisor.Faster(Catalog, "whisper-tiny", everything.Contains, false, source));
    }

    [Fact]
    public void Existing_four_file_light_install_stays_installed_in_ModelStore_and_is_selected_when_giga_is_missing()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "subfloat-light-upgrade-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ModelStore(tempRoot);
            ModelCatalogEntry lightEntry = Catalog.GetRequired(AsrModelAdvisor.StreamingEnglishLight);
            ModelCatalogEntry gigaEntry = Catalog.GetRequired(AsrModelAdvisor.StreamingEnglish);

            string lightDir = store.GetModelDirectory(lightEntry);
            Directory.CreateDirectory(lightDir);

            // Simulate an existing v1 install written before the GigaSpeech upgrade (original 4 files only, no bpe.model).
            const string v1ManifestJson = """
                {
                  "schemaVersion": 1,
                  "modelId": "sherpa-zipformer-en-int8",
                  "files": [
                    {
                      "name": "encoder-epoch-99-avg-1-chunk-16-left-128.int8.onnx",
                      "bytes": 71083163,
                      "sha256": "563fde436d16cf7607cf408cd6b30909819d03162652ef389c2450ced3f45ac1"
                    },
                    {
                      "name": "decoder-epoch-99-avg-1-chunk-16-left-128.int8.onnx",
                      "bytes": 1307236,
                      "sha256": "98da299f471e38bb4e1a8df579b8cc9122d6039576a77e357b3c60f17dd83b02"
                    },
                    {
                      "name": "joiner-epoch-99-avg-1-chunk-16-left-128.int8.onnx",
                      "bytes": 259335,
                      "sha256": "d944208d660d67c8d72cd2acaeac971fa5ceb8c80e76c1968148846fedd6e297"
                    },
                    {
                      "name": "tokens.txt",
                      "bytes": 5048,
                      "sha256": "49e3c2646595fd907228b3c6787069658f67b17377c60aeb8619c4551b2316fb"
                    }
                  ]
                }
                """;
            File.WriteAllText(Path.Combine(lightDir, ModelStore.ManifestFileName), v1ManifestJson);

            (string Name, long Bytes)[] v1Files =
            [
                ("encoder-epoch-99-avg-1-chunk-16-left-128.int8.onnx", 71_083_163L),
                ("decoder-epoch-99-avg-1-chunk-16-left-128.int8.onnx", 1_307_236L),
                ("joiner-epoch-99-avg-1-chunk-16-left-128.int8.onnx", 259_335L),
                ("tokens.txt", 5_048L),
            ];

            foreach ((string name, long bytes) in v1Files)
            {
                using var fs = new FileStream(Path.Combine(lightDir, name), FileMode.Create, FileAccess.Write, FileShare.None);
                fs.SetLength(bytes);
            }

            ModelInstallInfo lightInfo = store.GetInstallInfo(lightEntry);
            ModelInstallInfo gigaInfo = store.GetInstallInfo(gigaEntry);

            Assert.Equal(ModelInstallState.Installed, lightInfo.State);
            Assert.True(lightInfo.IsInstalled);
            Assert.Equal(ModelInstallState.NotInstalled, gigaInfo.State);

            bool IsInstalledOnDisk(string id) =>
                Catalog.FindById(id) is { } entry && store.GetInstallInfo(entry).IsInstalled;

            Assert.Equal(
                AsrModelAdvisor.StreamingEnglishLight,
                AsrModelAdvisor.ForSource(Catalog, AsrModelAdvisor.StreamingEnglish, "en", IsInstalledOnDisk));
            Assert.Equal(
                AsrModelAdvisor.StreamingEnglishLight,
                AsrModelAdvisor.InstalledStreamingModel(Catalog, IsInstalledOnDisk));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }
}
