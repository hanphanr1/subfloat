using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using SubFloat.Core.Settings;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Engines.Translation.Remote;
using Xunit;

namespace SubFloat.Engines.Tests.Translation.Remote;

public sealed class MiniMaxRegionResolutionTests
{
    private const string SecretCanary = "minimax-china-secret-canary-9876543210";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private static string OkJson(string content = "Xin chào.") =>
        $$$"""{"choices":[{"message":{"role":"assistant","content":{{{JsonSerializer.Serialize(content)}}}},"finish_reason":"stop"}],"base_resp":{"status_code":0,"status_msg":""}}""";

    private static string SseOk(string content = "Xin chào.") =>
        "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":" + JsonSerializer.Serialize(content) + "}}]}\n\n" +
        "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";

    private static InMemorySecretStore StoreWithCanary()
    {
        var store = new InMemorySecretStore();
        store.Set(SecretNames.TranslationApiKey, new Secret(SecretCanary));
        return store;
    }

    [Fact]
    public async Task Auto_probe_resolves_China_when_International_returns_401()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using var intl = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(401, "Unauthorized", """{"error":{"message":"invalid api key"}}""")));
        await using var china = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(200, "OK", OkJson("OK"))));

        var resolvedEvents = new ConcurrentQueue<MiniMaxRegion>();
        OpenAiCompatibleTranslatorOptions options = OpenAiCompatibleTranslatorOptions
            .CreateMiniMax(region: MiniMaxRegion.Auto, onRegionResolved: resolvedEvents.Enqueue)
            .WithMiniMaxRegionEndpointsForTesting(intl.BaseUrl, china.BaseUrl);

        using var translator = new OpenAiCompatibleTranslator(options, StoreWithCanary());
        RemoteConnectionTestResult result = await translator.TestConnectionAsync(ct).WaitAsync(Bound, ct);

        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal(MiniMaxRegion.China, result.ResolvedRegion);
        Assert.Equal(MiniMaxRegion.China, translator.ActiveRegion);
        Assert.Equal([MiniMaxRegion.China], resolvedEvents.ToArray());
        Assert.Equal(1, china.RequestCount);
        Assert.Equal($"Bearer {SecretCanary}", china.Requests[0].Headers["Authorization"]);
    }

    [Fact]
    public async Task Auto_probe_resolves_International_when_China_returns_401()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using var intl = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(200, "OK", OkJson("OK"))));
        await using var china = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(401, "Unauthorized", """{"error":{"message":"invalid api key"}}""")));

        var resolvedEvents = new ConcurrentQueue<MiniMaxRegion>();
        OpenAiCompatibleTranslatorOptions options = OpenAiCompatibleTranslatorOptions
            .CreateMiniMax(region: MiniMaxRegion.Auto, onRegionResolved: resolvedEvents.Enqueue)
            .WithMiniMaxRegionEndpointsForTesting(intl.BaseUrl, china.BaseUrl);

        using var translator = new OpenAiCompatibleTranslator(options, StoreWithCanary());
        RemoteConnectionTestResult result = await translator.TestConnectionAsync(ct).WaitAsync(Bound, ct);

        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal(MiniMaxRegion.International, result.ResolvedRegion);
        Assert.Equal(MiniMaxRegion.International, translator.ActiveRegion);
        Assert.Equal([MiniMaxRegion.International], resolvedEvents.ToArray());
    }

    [Theory]
    [InlineData(1004, "login fail: Please carry the API secret key")]
    [InlineData(2049, "invalid api key")]
    public async Task Auto_probe_detects_HTTP_200_MiniMax_base_resp_auth_error_and_succeeds_on_China(
        int statusCode,
        string statusMsg)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string baseRespError = $$$"""{"choices":null,"base_resp":{"status_code":{{{statusCode}}},"status_msg":{{{JsonSerializer.Serialize(statusMsg)}}}}}""";

        await using var intl = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(200, "OK", baseRespError)));
        await using var china = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(200, "OK", OkJson("OK"))));

        OpenAiCompatibleTranslatorOptions options = OpenAiCompatibleTranslatorOptions
            .CreateMiniMax(region: MiniMaxRegion.Auto)
            .WithMiniMaxRegionEndpointsForTesting(intl.BaseUrl, china.BaseUrl);

        using var translator = new OpenAiCompatibleTranslator(options, StoreWithCanary());
        RemoteConnectionTestResult result = await translator.TestConnectionAsync(ct).WaitAsync(Bound, ct);

        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal(MiniMaxRegion.China, result.ResolvedRegion);
    }

    [Fact]
    public async Task Auto_probe_cancels_slow_loser_immediately_when_China_succeeds()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        await using var intl = new LoopbackTestServer(async (_, serverCt) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), serverCt).ConfigureAwait(false);
            return new TestHttpResponse(401, "Unauthorized");
        });
        await using var china = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(200, "OK", OkJson("OK"))));

        OpenAiCompatibleTranslatorOptions options = OpenAiCompatibleTranslatorOptions
            .CreateMiniMax(region: MiniMaxRegion.Auto, requestTimeout: TimeSpan.FromSeconds(8))
            .WithMiniMaxRegionEndpointsForTesting(intl.BaseUrl, china.BaseUrl);

        using var translator = new OpenAiCompatibleTranslator(options, StoreWithCanary(), time);
        RemoteConnectionTestResult result = await translator.TestConnectionAsync(ct).WaitAsync(Bound, ct);

        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal(MiniMaxRegion.China, result.ResolvedRegion);
        Assert.Equal(0, time.ActiveTimerCount);
    }

    [Fact]
    public async Task Auto_probe_returns_KeyRejected_when_both_hosts_reject_key_and_never_leaks_secret()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string leakyErrorBody = $$$"""{"base_resp":{"status_code":2049,"status_msg":"invalid api key: {{{SecretCanary}}}"}}""";
        var logs = new ConcurrentQueue<RemoteTranslatorLogEntry>();

        await using var intl = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(401, "Unauthorized", leakyErrorBody)));
        await using var china = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(200, "OK", leakyErrorBody)));

        OpenAiCompatibleTranslatorOptions options = OpenAiCompatibleTranslatorOptions
            .CreateMiniMax(region: MiniMaxRegion.Auto, log: logs.Enqueue)
            .WithMiniMaxRegionEndpointsForTesting(intl.BaseUrl, china.BaseUrl);

        using var translator = new OpenAiCompatibleTranslator(options, StoreWithCanary());
        RemoteConnectionTestResult result = await translator.TestConnectionAsync(ct).WaitAsync(Bound, ct);

        Assert.False(result.IsSuccess);
        Assert.Equal(RemoteTranslationErrorKind.KeyRejected, result.ErrorKind);
        Assert.DoesNotContain(SecretCanary, result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(SecretCanary, result.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(SecretCanary, translator.ToString(), StringComparison.Ordinal);
        Assert.All(logs, entry => Assert.DoesNotContain(SecretCanary, entry.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task Auto_probe_returns_Timeout_on_fake_time_when_both_hosts_stall()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        await using var intl = new LoopbackTestServer(async (_, serverCt) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), serverCt).ConfigureAwait(false);
            return new TestHttpResponse(200, "OK", OkJson("OK"));
        });
        await using var china = new LoopbackTestServer(async (_, serverCt) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), serverCt).ConfigureAwait(false);
            return new TestHttpResponse(200, "OK", OkJson("OK"));
        });

        OpenAiCompatibleTranslatorOptions options = OpenAiCompatibleTranslatorOptions
            .CreateMiniMax(region: MiniMaxRegion.Auto, requestTimeout: TimeSpan.FromSeconds(2))
            .WithMiniMaxRegionEndpointsForTesting(intl.BaseUrl, china.BaseUrl);

        using var translator = new OpenAiCompatibleTranslator(options, StoreWithCanary(), time);
        Task<RemoteConnectionTestResult> probeTask = translator.TestConnectionAsync(ct);

        await intl.WaitForRequestCountAsync(1, ct).WaitAsync(Bound, ct);
        await china.WaitForRequestCountAsync(1, ct).WaitAsync(Bound, ct);
        Assert.True(SpinWait.SpinUntil(() => time.ActiveTimerCount == 2, Bound));
        time.Advance(TimeSpan.FromSeconds(2));

        RemoteConnectionTestResult result = await probeTask.WaitAsync(Bound, ct);
        Assert.False(result.IsSuccess);
        Assert.Equal(RemoteTranslationErrorKind.Timeout, result.ErrorKind);
        Assert.Equal(0, time.ActiveTimerCount);
    }

    [Theory]
    [InlineData(MiniMaxRegion.China)]
    [InlineData(MiniMaxRegion.International)]
    public async Task Explicit_region_contacts_only_selected_host_and_never_falls_back(MiniMaxRegion explicitRegion)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using var intl = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(explicitRegion == MiniMaxRegion.International ? 401 : 200, "Status", OkJson("OK"))));
        await using var china = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(explicitRegion == MiniMaxRegion.China ? 401 : 200, "Status", OkJson("OK"))));

        OpenAiCompatibleTranslatorOptions options = OpenAiCompatibleTranslatorOptions
            .CreateMiniMax(region: explicitRegion, maxRetries: 0)
            .WithMiniMaxRegionEndpointsForTesting(intl.BaseUrl, china.BaseUrl);

        using var translator = new OpenAiCompatibleTranslator(options, StoreWithCanary());
        RemoteConnectionTestResult probe = await translator.TestConnectionAsync(ct).WaitAsync(Bound, ct);

        Assert.False(probe.IsSuccess);
        Assert.Equal(RemoteTranslationErrorKind.KeyRejected, probe.ErrorKind);

        if (explicitRegion == MiniMaxRegion.China)
        {
            Assert.Equal(0, intl.RequestCount);
            Assert.Equal(1, china.RequestCount);
        }
        else
        {
            Assert.Equal(1, intl.RequestCount);
            Assert.Equal(0, china.RequestCount);
        }
    }

    [Fact]
    public async Task Live_streaming_translation_falls_back_once_on_401_caches_China_and_notifies_callback_once()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using var intl = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(401, "Unauthorized", """{"base_resp":{"status_code":2049,"status_msg":"invalid api key"}}""")));
        await using var china = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(200, "OK", SseOk("Xin chào thế giới."), ContentType: "text/event-stream; charset=utf-8")));

        var resolvedCallbacks = new ConcurrentQueue<MiniMaxRegion>();
        OpenAiCompatibleTranslatorOptions options = OpenAiCompatibleTranslatorOptions
            .CreateMiniMax(region: MiniMaxRegion.Auto, maxRetries: 0, onRegionResolved: resolvedCallbacks.Enqueue)
            .WithMiniMaxRegionEndpointsForTesting(intl.BaseUrl, china.BaseUrl);

        using var translator = new OpenAiCompatibleTranslator(options, StoreWithCanary());
        var deltas = new List<TranslationStreamChunk>();

        // First call: tries International -> 401 -> falls back ONCE to China -> succeeds and caches China.
        TranslationResult first = await translator
            .TranslateStreamingAsync(new TranslationRequest("Hello world.", "en", "vi"), deltas.Add, ct)
            .AsTask()
            .WaitAsync(Bound, ct);

        Assert.True(first.IsSuccess, first.ToString());
        Assert.Equal("Xin chào thế giới.", first.Text);
        Assert.Equal(MiniMaxRegion.China, translator.ActiveRegion);
        Assert.Equal(1, intl.RequestCount);
        Assert.Equal(1, china.RequestCount);
        Assert.Equal([MiniMaxRegion.China], resolvedCallbacks.ToArray());

        // Second call: goes DIRECTLY to China without touching International again; callback not spammed.
        TranslationResult second = await translator
            .TranslateAsync(new TranslationRequest("Hello again.", "en", "vi"), ct)
            .AsTask()
            .WaitAsync(Bound, ct);

        Assert.True(second.IsSuccess, second.ToString());
        Assert.Equal(1, intl.RequestCount);
        Assert.Equal(2, china.RequestCount);
        Assert.Single(resolvedCallbacks);
    }

    [Fact]
    public async Task Live_translation_detects_HTTP_200_base_resp_auth_error_in_SSE_and_falls_back_to_China()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using var intl = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(
                200,
                "OK",
                """{"base_resp":{"status_code":1004,"status_msg":"login fail"}}""",
                ContentType: "text/event-stream; charset=utf-8")));
        await using var china = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(200, "OK", SseOk("Đã kết nối Trung Quốc."), ContentType: "text/event-stream; charset=utf-8")));

        OpenAiCompatibleTranslatorOptions options = OpenAiCompatibleTranslatorOptions
            .CreateMiniMax(region: MiniMaxRegion.Auto, maxRetries: 0)
            .WithMiniMaxRegionEndpointsForTesting(intl.BaseUrl, china.BaseUrl);

        using var translator = new OpenAiCompatibleTranslator(options, StoreWithCanary());
        TranslationResult result = await translator
            .TranslateAsync(new TranslationRequest("Connected to China.", "en", "vi"), ct)
            .AsTask()
            .WaitAsync(Bound, ct);

        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal("Đã kết nối Trung Quốc.", result.Text);
        Assert.Equal(MiniMaxRegion.China, translator.ActiveRegion);
    }

    [Fact]
    public async Task Live_401_on_both_hosts_is_strictly_bounded_to_one_fallback_and_never_leaks_secret()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using var intl = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(401, "Unauthorized", $$$"""{"error":{"message":"bad key {{{SecretCanary}}}"}}""")));
        await using var china = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(401, "Unauthorized", $$$"""{"base_resp":{"status_code":2049,"status_msg":"bad key {{{SecretCanary}}}"}}""")));

        OpenAiCompatibleTranslatorOptions options = OpenAiCompatibleTranslatorOptions
            .CreateMiniMax(region: MiniMaxRegion.Auto, maxRetries: 2)
            .WithMiniMaxRegionEndpointsForTesting(intl.BaseUrl, china.BaseUrl);

        using var translator = new OpenAiCompatibleTranslator(options, StoreWithCanary());
        RemoteTranslationException ex = await Assert.ThrowsAsync<RemoteTranslationException>(async () =>
            await translator.TranslateAsync(new TranslationRequest("Hello.", "en", "vi"), ct).AsTask().WaitAsync(Bound, ct));

        Assert.Equal(RemoteTranslationErrorKind.KeyRejected, ex.ErrorKind);
        Assert.Equal(1, intl.RequestCount);
        Assert.Equal(1, china.RequestCount);
        Assert.DoesNotContain(SecretCanary, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(SecretCanary, ex.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Model_fallback_steps_from_M2_5_highspeed_through_M2_7_to_M3_1_Flash_and_caches_working_model()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var seenModels = new ConcurrentQueue<string>();

        await using var china = new LoopbackTestServer((req, _) =>
        {
            using JsonDocument doc = JsonDocument.Parse(req.Body);
            string requestedModel = doc.RootElement.GetProperty("model").GetString()!;
            seenModels.Enqueue(requestedModel);

            if (requestedModel == "MiniMax-M2.5-highspeed")
            {
                return Task.FromResult(new TestHttpResponse(
                    400,
                    "Bad Request",
                    """{"error":{"code":"model_not_found","message":"The model MiniMax-M2.5-highspeed does not exist"}}"""));
            }

            if (requestedModel == "MiniMax-M2.7-highspeed")
            {
                return Task.FromResult(new TestHttpResponse(
                    200,
                    "OK",
                    """{"base_resp":{"status_code":2013,"status_msg":"invalid params, model not found"}}"""));
            }

            return Task.FromResult(new TestHttpResponse(200, "OK", OkJson("Xin chào.")));
        });

        OpenAiCompatibleTranslatorOptions options = OpenAiCompatibleTranslatorOptions.CreateMiniMax(
            baseUrl: china.BaseUrl,
            model: "MiniMax-M2.5-highspeed",
            enableStreaming: false,
            maxRetries: 0);

        using var translator = new OpenAiCompatibleTranslator(options, StoreWithCanary());
        TranslationResult first = await translator
            .TranslateAsync(new TranslationRequest("Hello.", "en", "vi"), ct)
            .AsTask()
            .WaitAsync(Bound, ct);

        Assert.True(first.IsSuccess, first.ToString());
        Assert.Equal("Xin chào.", first.Text);
        Assert.Equal("MiniMax-M3.1-Flash", translator.ActiveModel);
        Assert.Equal(["MiniMax-M2.5-highspeed", "MiniMax-M2.7-highspeed", "MiniMax-M3.1-Flash"], seenModels.ToArray());

        // Subsequent request uses the cached working model directly (no repeated fallback probes).
        TranslationResult second = await translator
            .TranslateAsync(new TranslationRequest("Hello again.", "en", "vi"), ct)
            .AsTask()
            .WaitAsync(Bound, ct);

        Assert.True(second.IsSuccess, second.ToString());
        Assert.Equal(4, china.RequestCount);
        Assert.Equal("MiniMax-M3.1-Flash", seenModels.Last());
    }

    [Fact]
    public async Task Model_fallback_is_bounded_and_surfaces_ModelNotFound_when_every_candidate_is_rejected()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(
                404,
                "Not Found",
                """{"error":{"code":"model_not_found","message":"model not found"}}""")));

        OpenAiCompatibleTranslatorOptions options = OpenAiCompatibleTranslatorOptions.CreateMiniMax(
            baseUrl: server.BaseUrl,
            model: "MiniMax-M2.5-highspeed",
            enableStreaming: false,
            maxRetries: 0);

        using var translator = new OpenAiCompatibleTranslator(options, StoreWithCanary());
        RemoteConnectionTestResult probe = await translator.TestConnectionAsync(ct).WaitAsync(Bound, ct);

        Assert.False(probe.IsSuccess);
        Assert.Equal(RemoteTranslationErrorKind.ModelNotFound, probe.ErrorKind);
        // 1 initial + 4 catalog fallbacks = 5 total bounded requests.
        Assert.Equal(5, server.RequestCount);
    }

    [Theory]
    [InlineData(2022, "invalid params")]
    [InlineData(2061, "your current token plan not support this")]
    [InlineData(2068, "plan restriction")]
    [InlineData(2069, "deprecated endpoint")]
    public async Task Documented_MiniMax_numeric_model_error_codes_advance_fallback_chain(int statusCode, string statusMsg)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var seenModels = new ConcurrentQueue<string>();

        await using var china = new LoopbackTestServer((req, _) =>
        {
            using JsonDocument doc = JsonDocument.Parse(req.Body);
            string requestedModel = doc.RootElement.GetProperty("model").GetString()!;
            seenModels.Enqueue(requestedModel);

            if (requestedModel == "MiniMax-M2.5-highspeed")
            {
                string envelope = $$$"""{"choices":null,"base_resp":{"status_code":{{{statusCode}}},"status_msg":{{{JsonSerializer.Serialize(statusMsg)}}}}}""";
                return Task.FromResult(new TestHttpResponse(200, "OK", envelope));
            }

            return Task.FromResult(new TestHttpResponse(200, "OK", OkJson("Xin chào.")));
        });

        OpenAiCompatibleTranslatorOptions options = OpenAiCompatibleTranslatorOptions.CreateMiniMax(
            baseUrl: china.BaseUrl,
            model: "MiniMax-M2.5-highspeed",
            enableStreaming: false,
            maxRetries: 0);

        using var translator = new OpenAiCompatibleTranslator(options, StoreWithCanary());
        TranslationResult result = await translator
            .TranslateAsync(new TranslationRequest("Hello.", "en", "vi"), ct)
            .AsTask()
            .WaitAsync(Bound, ct);

        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal("Xin chào.", result.Text);
        Assert.Equal("MiniMax-M2.7-highspeed", translator.ActiveModel);
        Assert.Equal(["MiniMax-M2.5-highspeed", "MiniMax-M2.7-highspeed"], seenModels.ToArray());
    }

    [Fact]
    public async Task Single_host_consent_cannot_send_live_caption_text_to_alternate_region_on_401()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using var intl = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(401, "Unauthorized", """{"base_resp":{"status_code":2049,"status_msg":"invalid api key"}}""")));
        await using var china = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(200, "OK", OkJson("Không được phép"))));

        // Pre-upgrade / single-host grant: DualRegionConsentGiven == false => SupportsRegionFallback == false.
        var preUpgradeEndpoint = new TranslationEndpoint
        {
            Preset = RemoteTranslationPreset.MiniMax,
            Region = MiniMaxRegion.Auto,
            BaseUrl = RemoteTranslationPresets.MiniMaxDefaultBaseUrl,
            Model = RemoteTranslationPresets.MiniMaxDefaultModel,
            DualRegionConsentGiven = false,
        };
        OpenAiCompatibleTranslatorOptions fromEndpoint = OpenAiCompatibleTranslatorOptions.FromEndpoint(preUpgradeEndpoint);
        Assert.False(fromEndpoint.SupportsRegionFallback);

        OpenAiCompatibleTranslatorOptions options = fromEndpoint
            .WithMiniMaxRegionEndpointsForTesting(intl.BaseUrl, china.BaseUrl);
        Assert.False(options.SupportsRegionFallback);

        using var translator = new OpenAiCompatibleTranslator(options, StoreWithCanary());
        RemoteTranslationException ex = await Assert.ThrowsAsync<RemoteTranslationException>(async () =>
            await translator.TranslateAsync(new TranslationRequest("Private live caption.", "en", "vi"), ct).AsTask().WaitAsync(Bound, ct));

        Assert.Equal(RemoteTranslationErrorKind.KeyRejected, ex.ErrorKind);
        Assert.Equal(1, intl.RequestCount);
        Assert.Equal(0, china.RequestCount);
    }

    [Fact]
    public async Task Live_401_to_alternate_503_caps_alternate_host_at_exactly_one_POST()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using var intl = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(401, "Unauthorized", """{"base_resp":{"status_code":2049,"status_msg":"invalid api key"}}""")));
        await using var china = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(503, "Service Unavailable", """{"error":{"message":"unavailable"}}""")));

        OpenAiCompatibleTranslatorOptions options = OpenAiCompatibleTranslatorOptions
            .CreateMiniMax(region: MiniMaxRegion.Auto, maxRetries: 2, enableStreaming: false)
            .WithMiniMaxRegionEndpointsForTesting(intl.BaseUrl, china.BaseUrl);

        using var translator = new OpenAiCompatibleTranslator(options, StoreWithCanary());
        RemoteTranslationException ex = await Assert.ThrowsAsync<RemoteTranslationException>(async () =>
            await translator.TranslateAsync(new TranslationRequest("Hello.", "en", "vi"), ct).AsTask().WaitAsync(Bound, ct));

        Assert.Equal(RemoteTranslationErrorKind.ServerError, ex.ErrorKind);
        Assert.Equal(1, intl.RequestCount);
        Assert.Equal(1, china.RequestCount);
    }

    [Fact]
    public async Task Live_401_to_alternate_unknown_model_2022_caps_alternate_host_at_exactly_one_POST()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using var intl = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(401, "Unauthorized", """{"base_resp":{"status_code":2049,"status_msg":"invalid api key"}}""")));
        await using var china = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(200, "OK", """{"base_resp":{"status_code":2022,"status_msg":"invalid params"}}""")));

        OpenAiCompatibleTranslatorOptions options = OpenAiCompatibleTranslatorOptions
            .CreateMiniMax(model: "MiniMax-M2.5-highspeed", region: MiniMaxRegion.Auto, maxRetries: 2, enableStreaming: false)
            .WithMiniMaxRegionEndpointsForTesting(intl.BaseUrl, china.BaseUrl);

        using var translator = new OpenAiCompatibleTranslator(options, StoreWithCanary());
        RemoteTranslationException ex = await Assert.ThrowsAsync<RemoteTranslationException>(async () =>
            await translator.TranslateAsync(new TranslationRequest("Hello.", "en", "vi"), ct).AsTask().WaitAsync(Bound, ct));

        Assert.Equal(RemoteTranslationErrorKind.ModelNotFound, ex.ErrorKind);
        Assert.Equal(1, intl.RequestCount);
        Assert.Equal(1, china.RequestCount);
    }

    [Fact]
    public async Task Auto_probe_mixed_401_and_Timeout_preserves_both_outcomes_without_claiming_both_rejected()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        await using var intl = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(401, "Unauthorized", """{"base_resp":{"status_code":2049,"status_msg":"invalid api key"}}""")));
        await using var china = new LoopbackTestServer(async (_, serverCt) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), serverCt).ConfigureAwait(false);
            return new TestHttpResponse(200, "OK", OkJson("OK"));
        });

        OpenAiCompatibleTranslatorOptions options = OpenAiCompatibleTranslatorOptions
            .CreateMiniMax(region: MiniMaxRegion.Auto, requestTimeout: TimeSpan.FromSeconds(2))
            .WithMiniMaxRegionEndpointsForTesting(intl.BaseUrl, china.BaseUrl);

        using var translator = new OpenAiCompatibleTranslator(options, StoreWithCanary(), time);
        Task<RemoteConnectionTestResult> probeTask = translator.TestConnectionAsync(ct);

        await intl.WaitForRequestCountAsync(1, ct).WaitAsync(Bound, ct);
        await china.WaitForRequestCountAsync(1, ct).WaitAsync(Bound, ct);
        // Wait until International has processed its 401 and disposed its attempt timer, leaving only China's timer active.
        Assert.True(SpinWait.SpinUntil(() => time.ActiveTimerCount == 1, Bound));
        time.Advance(TimeSpan.FromSeconds(2));

        RemoteConnectionTestResult result = await probeTask.WaitAsync(Bound, ct);
        Assert.False(result.IsSuccess);
        Assert.Equal(RemoteTranslationErrorKind.Timeout, result.ErrorKind);
        Assert.Equal(RemoteTranslationErrorKind.KeyRejected, result.InternationalErrorKind);
        Assert.Equal(RemoteTranslationErrorKind.Timeout, result.ChinaErrorKind);
        Assert.Equal(0, time.ActiveTimerCount);
    }

    [Fact]
    public async Task Auto_probe_mixed_401_and_NetworkError_preserves_both_outcomes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using var intl = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(401, "Unauthorized", """{"base_resp":{"status_code":2049,"status_msg":"invalid api key"}}""")));

        // Deterministically close the China connection with zero bytes written so both Linux and Windows
        // immediately observe a transport NetworkError without OS-dependent TCP SYN retry timeouts.
        await using var china = new LoopbackTestServer((_, _, _) => Task.FromResult<TestHttpResponse?>(null));

        OpenAiCompatibleTranslatorOptions options = OpenAiCompatibleTranslatorOptions
            .CreateMiniMax(region: MiniMaxRegion.Auto, requestTimeout: TimeSpan.FromSeconds(5))
            .WithMiniMaxRegionEndpointsForTesting(intl.BaseUrl, china.BaseUrl);

        using var translator = new OpenAiCompatibleTranslator(options, StoreWithCanary());
        RemoteConnectionTestResult result = await translator.TestConnectionAsync(ct).WaitAsync(Bound, ct);

        Assert.False(result.IsSuccess);
        Assert.Equal(RemoteTranslationErrorKind.NetworkError, result.ErrorKind);
        Assert.Equal(RemoteTranslationErrorKind.KeyRejected, result.InternationalErrorKind);
        Assert.Equal(RemoteTranslationErrorKind.NetworkError, result.ChinaErrorKind);
    }

    [Fact]
    public async Task Base_resp_1008_insufficient_balance_does_not_trigger_cross_region_fallback_and_surfaces_in_probe()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string balanceBody = """{"choices":null,"base_resp":{"status_code":1008,"status_msg":"insufficient balance"}}""";

        await using var intl = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(200, "OK", balanceBody)));
        await using var china = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(200, "OK", OkJson("Should not be called"))));

        OpenAiCompatibleTranslatorOptions liveOptions = OpenAiCompatibleTranslatorOptions
            .CreateMiniMax(region: MiniMaxRegion.Auto, maxRetries: 0, enableStreaming: false)
            .WithMiniMaxRegionEndpointsForTesting(intl.BaseUrl, china.BaseUrl);

        using (var translator = new OpenAiCompatibleTranslator(liveOptions, StoreWithCanary()))
        {
            RemoteTranslationException ex = await Assert.ThrowsAsync<RemoteTranslationException>(async () =>
                await translator.TranslateAsync(new TranslationRequest("Hello.", "en", "vi"), ct).AsTask().WaitAsync(Bound, ct));

            Assert.Equal(RemoteTranslationErrorKind.InsufficientBalance, ex.ErrorKind);
            Assert.Equal(1, intl.RequestCount);
            Assert.Equal(0, china.RequestCount);
        }

        // In Auto probe, International 401 + China 1008 reports InsufficientBalance (not KeyRejected).
        await using var intlReject = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(401, "Unauthorized", """{"base_resp":{"status_code":2049,"status_msg":"invalid api key"}}""")));
        await using var chinaUnfunded = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(200, "OK", balanceBody)));

        OpenAiCompatibleTranslatorOptions probeOptions = OpenAiCompatibleTranslatorOptions
            .CreateMiniMax(region: MiniMaxRegion.Auto)
            .WithMiniMaxRegionEndpointsForTesting(intlReject.BaseUrl, chinaUnfunded.BaseUrl);

        using var probeTranslator = new OpenAiCompatibleTranslator(probeOptions, StoreWithCanary());
        RemoteConnectionTestResult probe = await probeTranslator.TestConnectionAsync(ct).WaitAsync(Bound, ct);

        Assert.False(probe.IsSuccess);
        Assert.Equal(RemoteTranslationErrorKind.InsufficientBalance, probe.ErrorKind);
        Assert.Equal(RemoteTranslationErrorKind.KeyRejected, probe.InternationalErrorKind);
        Assert.Equal(RemoteTranslationErrorKind.InsufficientBalance, probe.ChinaErrorKind);
    }

    [Fact]
    public async Task Auto_probe_surfaces_RateLimited_when_China_returns_1002_and_International_returns_401()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using var intl = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(401, "Unauthorized", """{"base_resp":{"status_code":2049,"status_msg":"invalid api key"}}""")));
        await using var china = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(200, "OK", """{"base_resp":{"status_code":1002,"status_msg":"rate limit"}}""")));

        OpenAiCompatibleTranslatorOptions options = OpenAiCompatibleTranslatorOptions
            .CreateMiniMax(region: MiniMaxRegion.Auto)
            .WithMiniMaxRegionEndpointsForTesting(intl.BaseUrl, china.BaseUrl);

        using var translator = new OpenAiCompatibleTranslator(options, StoreWithCanary());
        RemoteConnectionTestResult probe = await translator.TestConnectionAsync(ct).WaitAsync(Bound, ct);

        Assert.False(probe.IsSuccess);
        Assert.Equal(RemoteTranslationErrorKind.RateLimited, probe.ErrorKind);
        Assert.Equal(RemoteTranslationErrorKind.KeyRejected, probe.InternationalErrorKind);
        Assert.Equal(RemoteTranslationErrorKind.RateLimited, probe.ChinaErrorKind);
    }

    [Fact]
    public async Task Single_host_China_alias_preserves_api_minimax_cn_origin_on_first_request()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var aliasEndpoint = new TranslationEndpoint
        {
            Preset = RemoteTranslationPreset.MiniMax,
            Region = MiniMaxRegion.Auto,
            DualRegionConsentGiven = false,
            BaseUrl = "https://api.minimax.cn/v1",
            Model = RemoteTranslationPresets.MiniMaxDefaultModel,
        };

        OpenAiCompatibleTranslatorOptions fromEndpoint = OpenAiCompatibleTranslatorOptions.FromEndpoint(aliasEndpoint);
        Assert.Equal("api.minimax.cn", fromEndpoint.EndpointUri.Host);
        Assert.Equal("https://api.minimax.cn/v1", fromEndpoint.BaseUrl);
        Assert.False(fromEndpoint.SupportsRegionFallback);

        // Verify the actual initial socket resolution targets ONLY api.minimax.cn (never api.minimaxi.com or api.minimax.io).
        var resolvedHosts = new ConcurrentQueue<string>();
        var spyResolver = new RecordingFailingResolver(resolvedHosts);
        var spyOptions = new OpenAiCompatibleTranslatorOptions(
            baseUrl: aliasEndpoint.BaseUrl,
            model: aliasEndpoint.Model,
            secretName: SecretNames.TranslationApiKey,
            maxRetries: 0,
            addressResolver: spyResolver,
            preset: aliasEndpoint.Preset,
            region: aliasEndpoint.Region,
            resolvedRegion: aliasEndpoint.ResolvedRegion,
            allowCrossRegionFallback: aliasEndpoint.Region == MiniMaxRegion.Auto && aliasEndpoint.DualRegionConsentGiven);

        Assert.Equal("api.minimax.cn", spyOptions.EndpointUri.Host);
        Assert.False(spyOptions.SupportsRegionFallback);

        using var translator = new OpenAiCompatibleTranslator(spyOptions, StoreWithCanary());
        RemoteTranslationException ex = await Assert.ThrowsAsync<RemoteTranslationException>(async () =>
            await translator.TranslateAsync(new TranslationRequest("Hello.", "en", "vi"), ct).AsTask().WaitAsync(Bound, ct));

        Assert.Equal(RemoteTranslationErrorKind.NetworkError, ex.ErrorKind);
        Assert.Equal(["api.minimax.cn"], resolvedHosts.ToArray());
    }

    [Fact]
    public async Task Custom_endpoint_insufficient_quota_uses_provider_neutral_message()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using var customServer = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(
                402,
                "Payment Required",
                """{"error":{"code":"insufficient_quota","type":"insufficient_quota","message":"You exceeded your current quota."}}""")));

        var options = new OpenAiCompatibleTranslatorOptions(
            customServer.BaseUrl,
            "custom-model",
            maxRetries: 0,
            preset: RemoteTranslationPreset.Custom);

        using var translator = new OpenAiCompatibleTranslator(options, StoreWithCanary());
        RemoteTranslationException ex = await Assert.ThrowsAsync<RemoteTranslationException>(async () =>
            await translator.TranslateAsync(new TranslationRequest("Hello.", "en", "vi"), ct).AsTask().WaitAsync(Bound, ct));

        Assert.Equal(RemoteTranslationErrorKind.InsufficientBalance, ex.ErrorKind);
        Assert.DoesNotContain("MiniMax", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class RecordingFailingResolver(ConcurrentQueue<string> hosts) : IEndpointAddressResolver
    {
        public ValueTask<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken = default)
        {
            hosts.Enqueue(host);
            throw new SocketException((int)SocketError.ConnectionRefused);
        }
    }
}
