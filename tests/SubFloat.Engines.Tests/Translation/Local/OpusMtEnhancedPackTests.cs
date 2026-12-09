using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using SubFloat.Core.Catalog;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Engines.Translation.Local;
using Xunit;

namespace SubFloat.Engines.Tests.Translation.Local;

/// <summary>
/// The enhanced <c>opus-mt-tc-big-en-vi</c> pack: it replaces <c>opus-mt-en-vi</c> on the en->vi leg when installed,
/// runs with the <c>&gt;&gt;vie&lt;&lt;</c> language token, and falls back to the light pack whenever it cannot run.
/// </summary>
public sealed class OpusMtEnhancedPackTests : IDisposable
{
    private const string Enhanced = "opus-mt-tc-big-en-vi";
    private const string Light = "opus-mt-en-vi";

    private readonly FakePackRoot _packs = FakePackRoot.All();
    private readonly FakeOpusMtNative _native = new();
    private readonly ConcurrentQueue<OpusMtLogEntry> _logs = new();

    public OpusMtEnhancedPackTests() => _packs.Add(Enhanced);

    public void Dispose() => _packs.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private OpusMtTranslator Create(bool preferEnhancedPacks = true) =>
        new(new OpusMtTranslatorOptions(_packs.Root, log: _logs.Enqueue, preferEnhancedPacks: preferEnhancedPacks), () => _native);

    private static TranslationRequest Request(string text, string source = "en", string target = "vi") => new(text, source, target);

    [Fact]
    public void Route_keeps_the_light_pack_as_the_required_pack_and_lists_the_enhanced_pack_first()
    {
        Assert.True(OpusMtRoute.TryCreate("en", "vi", out OpusMtRoute? route));

        Assert.Equal([Light], route!.PackIds);
        Assert.Equal(
            [new OpusMtPackSpec(Enhanced, ">>vie<<"), new OpusMtPackSpec(Light, null)],
            route.GetLegCandidates(0));
        Assert.Same(route.GetLegCandidates(0), route.GetLegCandidates(0));
        Assert.Equal([Enhanced], OpusMtRoute.EnhancedPackIds);
        Assert.DoesNotContain(Enhanced, OpusMtRoute.SupportedPackIds);
    }

    [Fact]
    public void Every_enhanced_pack_is_a_published_non_default_translation_catalog_entry()
    {
        ModelCatalog catalog = ModelCatalog.LoadDefault();

        foreach (string packId in OpusMtRoute.EnhancedPackIds)
        {
            ModelCatalogEntry entry = catalog.GetRequired(packId);
            Assert.Equal(ModelRole.Translation, entry.Role);
            Assert.True(entry.IsPublished);
            Assert.False(entry.IsDefault);
        }
    }

    [Theory]
    [InlineData("vi", "en")]
    [InlineData("ja", "en")]
    public void Legs_without_an_enhanced_pack_only_list_their_light_pack(string source, string target)
    {
        Assert.True(OpusMtRoute.TryCreate(source, target, out OpusMtRoute? route));

        Assert.Equal([new OpusMtPackSpec(route!.PackIds[0], null)], route.GetLegCandidates(0));
    }

    [Fact]
    public async Task Installed_enhanced_pack_serves_en_vi_with_the_vie_language_token()
    {
        using OpusMtTranslator translator = Create();

        TranslationResult result = await translator.TranslateAsync(Request("Hello world."), Ct);

        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal([Enhanced], translator.LoadedPackIds);
        Assert.Equal([Path.Combine(_packs.Root, Enhanced)], _native.LoadedDirectories);
        Assert.Equal([(Enhanced, ">>vie<<")], _native.LanguageTokens);
        Assert.Equal(Marshal.SizeOf<OpusMtNativeTranslateOptions>(), _native.LastTranslateOptions!.Value.StructSize);
        Assert.Contains(_logs, e => e.EventName == "load.succeeded" && e.Message.Contains(Enhanced, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Light_packs_pass_no_language_token()
    {
        using OpusMtTranslator translator = Create();

        await translator.TranslateAsync(Request("Xin chào.", "vi", "en"), Ct);

        Assert.Equal([("opus-mt-vi-en", string.Empty)], _native.LanguageTokens);
    }

    [Fact]
    public async Task Pivot_routes_run_their_english_to_vietnamese_leg_on_the_enhanced_pack()
    {
        _native.Transform = static (pack, line) => pack == "opus-mt-ja-en" ? "Good morning." : "Chào buổi sáng.";
        using OpusMtTranslator translator = Create();

        TranslationResult result = await translator.TranslateAsync(Request("おはようございます。", "ja", "vi"), Ct);

        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal(["opus-mt-ja-en", Enhanced], translator.LoadedPackIds);
        Assert.Equal([("opus-mt-ja-en", string.Empty), (Enhanced, ">>vie<<")], _native.LanguageTokens);
    }

    [Fact]
    public async Task Missing_enhanced_pack_falls_back_to_the_light_pack()
    {
        Directory.Delete(Path.Combine(_packs.Root, Enhanced), recursive: true);
        using OpusMtTranslator translator = Create();

        TranslationResult result = await translator.TranslateAsync(Request("Hello."), Ct);

        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal([Light], translator.LoadedPackIds);
        Assert.Equal([(Light, string.Empty)], _native.LanguageTokens);
    }

    [Fact]
    public async Task Incomplete_enhanced_pack_is_not_loaded()
    {
        File.Delete(Path.Combine(_packs.Root, Enhanced, "target.spm"));
        using OpusMtTranslator translator = Create();

        await translator.TranslateAsync(Request("Hello."), Ct);

        Assert.Equal([Path.Combine(_packs.Root, Light)], _native.LoadedDirectories);
    }

    [Theory]
    [InlineData(OpusMtNativeStatus.LoadFailed, "unsupported model spec")]
    [InlineData(OpusMtNativeStatus.OutOfMemory, "out of memory while loading the model")]
    public async Task Enhanced_pack_that_fails_to_load_falls_back_once_and_is_not_retried(int status, string message)
    {
        _native.LoadFailure = directory => Path.GetFileName(directory) == Enhanced ? (status, message) : null;
        using OpusMtTranslator translator = Create();

        TranslationResult first = await translator.TranslateAsync(Request("Hello."), Ct);
        await translator.UnloadAsync(Ct);
        TranslationResult second = await translator.TranslateAsync(Request("Hello again."), Ct);

        Assert.True(first.IsSuccess, first.ToString());
        Assert.True(second.IsSuccess, second.ToString());
        Assert.Equal([Light], translator.LoadedPackIds);
        Assert.Equal(
            [Path.Combine(_packs.Root, Light), Path.Combine(_packs.Root, Light)],
            _native.LoadedDirectories);
        Assert.Single(_logs, e => e.EventName == "load.fallback" && e.Message.Contains(Enhanced, StringComparison.Ordinal));
        Assert.Equal(1, _native.LiveModels);
    }

    [Fact]
    public async Task Enhanced_pack_without_a_light_fallback_still_serves_the_leg()
    {
        Directory.Delete(Path.Combine(_packs.Root, Light), recursive: true);
        using OpusMtTranslator translator = Create();

        TranslationResult result = await translator.TranslateAsync(Request("Hello."), Ct);

        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal([Enhanced], translator.LoadedPackIds);
    }

    [Fact]
    public async Task Failed_enhanced_pack_without_a_light_fallback_reports_the_light_pack_missing()
    {
        Directory.Delete(Path.Combine(_packs.Root, Light), recursive: true);
        _native.LoadFailure = directory => Path.GetFileName(directory) == Enhanced ? (OpusMtNativeStatus.LoadFailed, "bad pack") : null;
        using OpusMtTranslator translator = Create();

        TranslationResult result = await translator.TranslateAsync(Request("Hello."), Ct);

        Assert.Equal(TranslationStatus.Unavailable, result.Status);
        Assert.Contains(Light, result.Reason);
        Assert.Empty(translator.LoadedPackIds);
        Assert.Equal(0, _native.LiveModels);
    }

    [Fact]
    public async Task Abi_1_library_keeps_en_vi_on_the_light_pack()
    {
        _native.AbiVersionValue = 1;
        using OpusMtTranslator translator = Create();

        TranslationResult result = await translator.TranslateAsync(Request("Hello."), Ct);

        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal([Light], translator.LoadedPackIds);
        Assert.Equal([(Light, string.Empty)], _native.LanguageTokens);
    }

    [Fact]
    public async Task Light_only_option_never_loads_the_enhanced_pack()
    {
        using OpusMtTranslator translator = Create(preferEnhancedPacks: false);

        await translator.TranslateAsync(Request("Hello."), Ct);

        Assert.Equal([Light], translator.LoadedPackIds);
    }

    [Fact]
    public async Task Switching_routes_releases_the_enhanced_pack_and_unload_releases_everything()
    {
        using OpusMtTranslator translator = Create();

        await translator.TranslateAsync(Request("Hello."), Ct);
        await translator.TranslateAsync(Request("Xin chào.", "vi", "en"), Ct);

        Assert.Equal(["opus-mt-vi-en"], translator.LoadedPackIds);
        Assert.Equal([Enhanced], _native.UnloadedDirectories);

        await translator.TranslateAsync(Request("Hello."), Ct);
        await translator.UnloadAsync(Ct);

        Assert.Empty(translator.LoadedPackIds);
        Assert.Equal(0, _native.LiveModels);
    }

    [Fact]
    public async Task Load_async_preloads_the_enhanced_pack_and_reuses_it()
    {
        using OpusMtTranslator translator = Create();

        await translator.LoadAsync("en", "vi", Ct);
        await translator.TranslateAsync(Request("Hello."), Ct);

        Assert.Equal([Enhanced], translator.LoadedPackIds);
        Assert.Single(_native.LoadedDirectories);
    }

    [Fact]
    public async Task Numeric_mismatch_retries_once_with_digits_and_publishes_the_faithful_retry()
    {
        _native.Transform = static (_, line) => line.Contains("50 megabytes", StringComparison.Ordinal)
            ? "Khi hình ảnh dưới 50 megabyte."
            : "Khi ảnh được đặt dưới một trăm ngàn đô-la.";
        using OpusMtTranslator translator = Create();

        TranslationResult result = await translator.TranslateAsync(Request("Once the image is under fifty megabytes."), Ct);

        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal("Khi hình ảnh dưới 50 megabyte.", result.Text);
        Assert.Equal(2, _native.TranslateCalls);
        Assert.Contains(_logs, e => e.EventName == "degeneration.retry" && e.Message.Contains("UnitMismatch", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Persistent_numeric_mismatch_fails_closed_without_publishing_a_number()
    {
        _native.Transform = static (_, _) => "Nó giảm từ bốn mươi giây xuống còn ba.";
        using OpusMtTranslator translator = Create();

        TranslationResult result = await translator.TranslateAsync(Request("It dropped from forty milliseconds down to three."), Ct);

        Assert.Equal(TranslationStatus.ValidationFailed, result.Status);
        Assert.Null(result.Text);
        Assert.Equal(2, _native.TranslateCalls);
        Assert.Contains("UnitMismatch", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Facts_are_checked_on_the_light_pack_too()
    {
        Directory.Delete(Path.Combine(_packs.Root, Enhanced), recursive: true);
        _native.Transform = static (_, _) => "Nó mất 3 giây.";
        using OpusMtTranslator translator = Create();

        TranslationResult result = await translator.TranslateAsync(Request("It takes 3 ms."), Ct);

        Assert.Equal(TranslationStatus.ValidationFailed, result.Status);
    }

    [Fact]
    public async Task Enhanced_pack_sees_names_it_keeps_while_the_light_pack_sees_placeholders()
    {
        const string source = "Compiling the decoder to WebAssembly lets our TypeScript frontend preview captions.";
        Glossary user = Glossary.Create([new GlossaryTerm("TypeScript", "TypeScript")]);
        using (OpusMtTranslator enhanced = Create())
        {
            await enhanced.TranslateAsync(new TranslationRequest(source, "en", "vi", glossary: user), Ct);
        }

        using (OpusMtTranslator light = Create(preferEnhancedPacks: false))
        {
            await light.TranslateAsync(new TranslationRequest(source, "en", "vi", glossary: user), Ct);
        }

        var batches = _native.Batches.ToArray();
        Assert.Equal(Enhanced, batches[0].Pack);
        Assert.Contains("TypeScript", batches[0].Lines[0], StringComparison.Ordinal);
        Assert.Contains("WebAssembly", batches[0].Lines[0], StringComparison.Ordinal);
        Assert.Equal(Light, batches[1].Pack);
        Assert.DoesNotContain("TypeScript", batches[1].Lines[0], StringComparison.Ordinal);
        Assert.DoesNotContain("WebAssembly", batches[1].Lines[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Spaced_csharp_from_the_model_is_repaired()
    {
        _native.Transform = static (_, _) => "Khi kênh C # đầy, hãy để producer chờ.";
        using OpusMtTranslator translator = Create();

        TranslationResult result = await translator.TranslateAsync(Request("When the C# channel fills up, let the producer wait."), Ct);

        Assert.Equal("Khi kênh C# đầy, hãy để producer chờ.", result.Text);
    }

    [Fact]
    public void Default_intra_threads_is_the_two_thread_cap()
    {
        var options = new OpusMtTranslatorOptions(_packs.Root);

        Assert.Equal(2, OpusMtTranslatorOptions.DefaultIntraThreads);
        Assert.Equal(2, options.IntraThreads);
        Assert.True(options.PreferEnhancedPacks);
    }

    [Theory]
    [InlineData("AI is a really large umbrella term.", true)]
    [InlineData("We transitioned into the transformer architecture.", true)]
    [InlineData("You can use them for downstream tasks.", true)]
    [InlineData("You need large amounts of training, data sets.", true)]
    [InlineData("Walk to the store to buy an umbrella.", false)]
    public void Enhanced_terms_recognizes_ai_ml_technical_sentences_without_false_positives(string sentence, bool expectedTechnical) =>
        Assert.Equal(expectedTechnical, OpusMtEnhancedTerms.IsTechnical(sentence, user: null));

    [Fact]
    public async Task Enhanced_pack_masks_eval_proven_ai_idioms_and_repairs_post_decode_calques()
    {
        _native.Transform = static (_, line) => line.Contains("neural networks", StringComparison.OrdinalIgnoreCase)
            ? "Bạn có thể cung cấp thông tin vào các mạng thần kinh này."
            : "Và khi chúng ta chuyển sang K1.";
        using OpusMtTranslator translator = Create();

        TranslationResult arch = await translator.TranslateAsync(Request("And we transitioned into the transformer architecture."), Ct);
        Assert.True(arch.IsSuccess, arch.ToString());
        Assert.Contains("kiến trúc Transformer", arch.Text, StringComparison.Ordinal);

        TranslationResult nn = await translator.TranslateAsync(Request("You can feed information into these neural networks."), Ct);
        Assert.True(nn.IsSuccess, nn.ToString());
        Assert.Contains("mạng nơ-ron", nn.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("mạng thần kinh", nn.Text, StringComparison.Ordinal);
    }
}
