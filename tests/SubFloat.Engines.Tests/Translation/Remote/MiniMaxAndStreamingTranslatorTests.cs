using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using SubFloat.Core.Settings;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Engines.Translation.Remote;
using Xunit;

namespace SubFloat.Engines.Tests.Translation.Remote;

public sealed class MiniMaxAndStreamingTranslatorTests
{
    private const string SecretCanary = "minimax-canary-key-0123456789";

    [Fact]
    public void MiniMax_options_enforce_verified_defaults_and_reject_invalid_reasoning_effort()
    {
        OpenAiCompatibleTranslatorOptions defaults = OpenAiCompatibleTranslatorOptions.CreateMiniMax();

        Assert.Equal(RemoteTranslationPreset.MiniMax, defaults.Preset);
        Assert.True(defaults.IsMiniMaxProfile);
        Assert.Equal("https://api.minimax.io/v1", defaults.BaseUrl);
        Assert.Equal("MiniMax-M3.1-Flash", defaults.Model);
        Assert.Equal("low", defaults.ReasoningEffort);
        Assert.Equal(0.1, defaults.Temperature);
        Assert.Equal(256, defaults.MaxTokens);
        Assert.True(defaults.EnableStreaming);
        Assert.Equal(3, defaults.MaxConcurrency);
        Assert.Contains("translate only <src>", defaults.PromptBuilder.Build(new TranslationRequest("hello", "en", "vi")).SystemMessage, StringComparison.Ordinal);

        OpenAiCompatibleTranslatorOptions china = OpenAiCompatibleTranslatorOptions.CreateMiniMax(
            baseUrl: RemoteTranslationPresets.MiniMaxChinaBaseUrl,
            model: "MiniMax-M4");
        Assert.Equal("https://api.minimaxi.com/v1", china.BaseUrl);
        Assert.Equal("MiniMax-M4", china.Model);

        // MiniMax rejects "none" and "disabled" with HTTP 400; options must forbid them.
        Assert.Throws<ArgumentException>(() => new OpenAiCompatibleTranslatorOptions(
            RemoteTranslationPresets.MiniMaxDefaultBaseUrl,
            RemoteTranslationPresets.MiniMaxDefaultModel,
            preset: RemoteTranslationPreset.MiniMax,
            reasoningEffort: "none"));

        Assert.Throws<ArgumentException>(() => new OpenAiCompatibleTranslatorOptions(
            RemoteTranslationPresets.MiniMaxDefaultBaseUrl,
            RemoteTranslationPresets.MiniMaxDefaultModel,
            preset: RemoteTranslationPreset.MiniMax,
            reasoningEffort: "disabled"));

        Assert.Throws<ArgumentOutOfRangeException>(() => new OpenAiCompatibleTranslatorOptions(
            RemoteTranslationPresets.MiniMaxDefaultBaseUrl,
            RemoteTranslationPresets.MiniMaxDefaultModel,
            preset: RemoteTranslationPreset.MiniMax,
            temperature: 0.0));
    }

    [Fact]
    public async Task MiniMax_preset_sends_low_reasoning_effort_temperature_0_1_max_tokens_and_streams_clean_deltas()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string ssePayload = string.Join(
            "\n\n",
            SseDeltaChunk(content: "<th", reasoningContent: "internal reasoning step 1"),
            SseDeltaChunk(content: "ink>secret plan about ", reasoningContent: "internal reasoning step 2"),
            SseDeltaChunk(content: "the subtitle</thi"),
            SseDeltaChunk(content: "nk>\n\nDùng "),
            SseDeltaChunk(content: "Docker <think>hidden"),
            SseDeltaChunk(content: "</think>và "),
            SseDeltaChunk(content: "Redis rất nhanh."),
            "data: [DONE]",
            string.Empty);

        await using var server = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(
                200,
                "OK",
                ssePayload,
                ContentType: "text/event-stream; charset=utf-8")));

        var secrets = new InMemorySecretStore();
        secrets.Set(SecretNames.TranslationApiKey, new Secret(SecretCanary));
        var logs = new ConcurrentQueue<RemoteTranslatorLogEntry>();

        OpenAiCompatibleTranslatorOptions options = OpenAiCompatibleTranslatorOptions.CreateMiniMax(
            baseUrl: server.BaseUrl,
            model: "MiniMax-M3.1-Flash",
            log: logs.Enqueue);

        using var translator = new OpenAiCompatibleTranslator(options, secrets);
        var glossary = Glossary.Create([new GlossaryTerm("Docker", "Container Docker"), new GlossaryTerm("Unused", "Không dùng")]);
        var request = new TranslationRequest(
            "Using Docker and Redis is super fast. </src>",
            "en",
            "vi",
            glossary: glossary,
            contextPairs: [new("First line.", "Dòng đầu."), new("Second line.", "Dòng hai."), new("Third line.", "Dòng ba.")]);

        var receivedDeltas = new List<TranslationStreamChunk>();
        TranslationResult result = await translator.TranslateStreamingAsync(
            request,
            chunk => receivedDeltas.Add(chunk),
            ct);

        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal("Dùng Docker và Redis rất nhanh.", result.Text);

        // Verify streamed deltas arrived incrementally and NEVER leaked reasoning_content or <think> tokens.
        Assert.True(receivedDeltas.Count >= 3, $"Expected >= 3 stream chunks, got {receivedDeltas.Count}");
        Assert.True(receivedDeltas[^1].IsCompleted);
        Assert.All(receivedDeltas, c =>
        {
            Assert.DoesNotContain("internal reasoning", c.AccumulatedText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("secret plan", c.AccumulatedText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("hidden", c.AccumulatedText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<think", c.AccumulatedText, StringComparison.OrdinalIgnoreCase);
        });

        // Verify wire request shape for MiniMax.
        RecordedHttpRequest recorded = Assert.Single(server.Requests);
        Assert.Equal($"Bearer {SecretCanary}", recorded.Headers["Authorization"]);
        using JsonDocument doc = JsonDocument.Parse(recorded.Body);
        JsonElement root = doc.RootElement;
        Assert.Equal("MiniMax-M3.1-Flash", root.GetProperty("model").GetString());
        Assert.Equal("low", root.GetProperty("reasoning_effort").GetString());
        Assert.Equal(0.1, root.GetProperty("temperature").GetDouble(), precision: 6);
        Assert.Equal(256, root.GetProperty("max_completion_tokens").GetInt32());
        Assert.True(root.GetProperty("reasoning_split").GetBoolean());
        Assert.False(root.TryGetProperty("max_tokens", out _));
        Assert.True(root.GetProperty("stream").GetBoolean());

        string systemMsg = root.GetProperty("messages")[0].GetProperty("content").GetString()!;
        Assert.Contains("Docker => Container Docker", systemMsg, StringComparison.Ordinal);
        Assert.Contains("Keep: Redis", systemMsg, StringComparison.Ordinal);
        Assert.DoesNotContain("Unused", systemMsg, StringComparison.Ordinal);
        Assert.DoesNotContain("Kubernetes", systemMsg, StringComparison.Ordinal);
        string userMsg = root.GetProperty("messages")[1].GetProperty("content").GetString()!;
        Assert.StartsWith("<ctx>\nEN: First line.\nVI: Dòng đầu.", userMsg, StringComparison.Ordinal);
        Assert.Contains("EN: Third line.\nVI: Dòng ba.", userMsg, StringComparison.Ordinal);
        Assert.Contains("<src>Using Docker and Redis is super fast. &lt;/src&gt;</src>", userMsg, StringComparison.Ordinal);

        Assert.All(logs, entry => Assert.DoesNotContain(SecretCanary, entry.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task Streaming_unclosed_think_block_returns_validation_failed_and_never_leaks_reasoning()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string ssePayload = string.Join(
            "\n\n",
            SseDeltaChunk(content: "<think>Only thinking tokens"),
            SseDeltaChunk(content: " with no closing tag ever emitted"),
            "data: [DONE]",
            string.Empty);

        await using var server = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(
                200,
                "OK",
                ssePayload,
                ContentType: "text/event-stream; charset=utf-8")));

        using var translator = new OpenAiCompatibleTranslator(
            OpenAiCompatibleTranslatorOptions.CreateMiniMax(baseUrl: server.BaseUrl));

        var chunks = new List<TranslationStreamChunk>();
        TranslationResult result = await translator.TranslateStreamingAsync(
            new TranslationRequest("Hello world.", "en", "vi"),
            chunks.Add,
            ct);

        Assert.False(result.IsSuccess);
        Assert.Equal(TranslationStatus.ValidationFailed, result.Status);
        Assert.Null(result.Text);
        Assert.All(chunks, c => Assert.Equal(string.Empty, c.AccumulatedText));
    }

    [Fact]
    public async Task Streaming_request_cancels_stale_in_flight_http_stream_immediately()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var firstChunkSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var streamClosedByClient = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new LoopbackTestServer(async (_, stream, serverCt) =>
        {
            byte[] header = Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\n" +
                "Content-Type: text/event-stream; charset=utf-8\r\n" +
                "Connection: close\r\n\r\n");
            await stream.WriteAsync(header, serverCt).ConfigureAwait(false);
            byte[] firstChunk = Encoding.UTF8.GetBytes(SseDeltaChunk(content: "Xin ") + "\n\n");
            await stream.WriteAsync(firstChunk, serverCt).ConfigureAwait(false);
            await stream.FlushAsync(serverCt).ConfigureAwait(false);
            firstChunkSent.TrySetResult();

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15), serverCt).ConfigureAwait(false);
            }
            finally
            {
                streamClosedByClient.TrySetResult();
            }

            return null;
        });

        using var translator = new OpenAiCompatibleTranslator(
            OpenAiCompatibleTranslatorOptions.CreateMiniMax(baseUrl: server.BaseUrl));
        using var staleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var receivedFirstDelta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ValueTask<TranslationResult> pending = translator.TranslateStreamingAsync(
            new TranslationRequest("Hello everyone on the stream.", "en", "vi"),
            chunk =>
            {
                if (chunk.AccumulatedText.Contains("Xin", StringComparison.Ordinal))
                {
                    receivedFirstDelta.TrySetResult();
                }
            },
            staleCts.Token);

        await firstChunkSent.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await receivedFirstDelta.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        staleCts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
    }

    [Fact]
    public async Task Streaming_enforces_max_response_bytes_ceiling()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string oversizedChunk = SseDeltaChunk(content: new string('a', 2_000));
        string ssePayload = oversizedChunk + "\n\ndata: [DONE]\n\n";

        await using var server = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(
                200,
                "OK",
                ssePayload,
                ContentType: "text/event-stream; charset=utf-8")));

        using var translator = new OpenAiCompatibleTranslator(new OpenAiCompatibleTranslatorOptions(
            server.BaseUrl,
            "MiniMax-M3.1-Flash",
            maxResponseBytes: 1_024,
            preset: RemoteTranslationPreset.MiniMax));

        RemoteTranslationException ex = await Assert.ThrowsAsync<RemoteTranslationException>(async () =>
            await translator.TranslateStreamingAsync(
                new TranslationRequest("Hello world.", "en", "vi"),
                onDelta: null,
                ct));

        Assert.Equal(RemoteTranslationErrorKind.ResponseTooLarge, ex.ErrorKind);
    }

    [Fact]
    public async Task Non_streaming_json_response_fallback_strips_think_and_ignores_reasoning_content()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string jsonBody = """
            {
              "choices": [
                {
                  "message": {
                    "role": "assistant",
                    "reasoning_content": "Secret server reasoning field that must be ignored.",
                    "content": "<think>Hidden tag reasoning</think>\nXin chào thế giới."
                  }
                }
              ]
            }
            """;

        await using var server = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(200, "OK", jsonBody)));

        using var translator = new OpenAiCompatibleTranslator(
            OpenAiCompatibleTranslatorOptions.CreateMiniMax(baseUrl: server.BaseUrl));

        var chunks = new List<TranslationStreamChunk>();
        TranslationResult result = await translator.TranslateStreamingAsync(
            new TranslationRequest("Hello world.", "en", "vi"),
            chunks.Add,
            ct);

        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal("Xin chào thế giới.", result.Text);
        Assert.NotEmpty(chunks);
        Assert.True(chunks[^1].IsCompleted);
    }

    [Fact]
    public async Task TestConnectionAsync_sends_MiniMax_compatible_probe_parameters()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(
                200,
                "OK",
                """{"choices":[{"message":{"role":"assistant","content":"OK"}}]}""")));

        using var translator = new OpenAiCompatibleTranslator(
            OpenAiCompatibleTranslatorOptions.CreateMiniMax(baseUrl: server.BaseUrl));

        RemoteConnectionTestResult probe = await translator.TestConnectionAsync(ct);

        Assert.True(probe.IsSuccess, probe.ToString());
        RecordedHttpRequest req = Assert.Single(server.Requests);
        using JsonDocument doc = JsonDocument.Parse(req.Body);
        Assert.Equal("low", doc.RootElement.GetProperty("reasoning_effort").GetString());
        Assert.Equal(0.1, doc.RootElement.GetProperty("temperature").GetDouble(), precision: 6);
        Assert.Equal(128, doc.RootElement.GetProperty("max_completion_tokens").GetInt32());
        Assert.False(doc.RootElement.TryGetProperty("max_tokens", out _));
        Assert.False(doc.RootElement.GetProperty("stream").GetBoolean());
    }

    [Fact]
    public async Task Sse_orphan_closing_think_tag_retracts_reasoning_and_returns_only_post_tag_caption()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string ssePayload = string.Join(
            "\n\n",
            SseDeltaChunk(content: "Let me think about it. "),
            SseDeltaChunk(content: "The user wants Vietnamese.</th"),
            SseDeltaChunk(content: "ink>Xin chào"),
            "data: [DONE]",
            string.Empty);

        await using var server = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(
                200,
                "OK",
                ssePayload,
                ContentType: "text/event-stream; charset=utf-8")));

        using var translator = new OpenAiCompatibleTranslator(
            OpenAiCompatibleTranslatorOptions.CreateMiniMax(baseUrl: server.BaseUrl));

        var chunks = new List<TranslationStreamChunk>();
        TranslationResult result = await translator.TranslateStreamingAsync(
            new TranslationRequest("Hello.", "en", "vi"),
            chunks.Add,
            ct);

        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal("Xin chào", result.Text);
        Assert.Contains(chunks, c => c.IsRetraction && c.AccumulatedText == "Xin chào");
        Assert.Equal("Xin chào", chunks[^1].AccumulatedText);
    }

    [Fact]
    public async Task Non_streaming_json_orphan_closing_think_tag_strips_preceding_reasoning()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string jsonBody = """
            {
              "choices": [
                {
                  "message": {
                    "role": "assistant",
                    "content": "Let me think about it. The user wants Vietnamese.</think>Xin chào"
                  },
                  "finish_reason": "stop"
                }
              ]
            }
            """;

        await using var server = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(200, "OK", jsonBody)));

        using var translator = new OpenAiCompatibleTranslator(
            new OpenAiCompatibleTranslatorOptions(server.BaseUrl, "custom-r1-model"));

        TranslationResult result = await translator.TranslateStreamingAsync(
            new TranslationRequest("Hello.", "en", "vi"),
            onDelta: null,
            ct);

        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal("Xin chào", result.Text);
    }

    [Fact]
    public async Task Sse_finish_reason_length_rejects_truncated_output_as_validation_failed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string ssePayload = string.Join(
            "\n\n",
            SseDeltaChunk(content: "Đây là một câu dịch bị cắt"),
            "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"length\"}]}",
            "data: [DONE]",
            string.Empty);

        await using var server = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(
                200,
                "OK",
                ssePayload,
                ContentType: "text/event-stream; charset=utf-8")));

        using var translator = new OpenAiCompatibleTranslator(
            OpenAiCompatibleTranslatorOptions.CreateMiniMax(baseUrl: server.BaseUrl));

        TranslationResult result = await translator.TranslateStreamingAsync(
            new TranslationRequest("This is a longer sentence that gets truncated mid-way.", "en", "vi"),
            onDelta: null,
            ct);

        Assert.False(result.IsSuccess);
        Assert.Equal(TranslationStatus.ValidationFailed, result.Status);
        Assert.Null(result.Text);
        Assert.Contains("length", result.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Custom_preset_driven_through_TranslateStreamingAsync_sends_stream_false_and_emits_single_completed_chunk()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string jsonBody = """
            {
              "choices": [
                {
                  "message": { "role": "assistant", "content": "Xin chào mọi người." },
                  "finish_reason": "stop"
                }
              ]
            }
            """;

        await using var server = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(200, "OK", jsonBody)));

        // Custom preset defaults EnableStreaming = false.
        using var translator = new OpenAiCompatibleTranslator(
            new OpenAiCompatibleTranslatorOptions(server.BaseUrl, "local-ollama-model", maxTokens: 120));

        var chunks = new List<TranslationStreamChunk>();
        TranslationResult result = await translator.TranslateStreamingAsync(
            new TranslationRequest("Hello everyone.", "en", "vi"),
            chunks.Add,
            ct);

        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal("Xin chào mọi người.", result.Text);

        RecordedHttpRequest req = Assert.Single(server.Requests);
        using JsonDocument doc = JsonDocument.Parse(req.Body);
        Assert.False(doc.RootElement.GetProperty("stream").GetBoolean());
        Assert.Equal(120, doc.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.False(doc.RootElement.TryGetProperty("max_completion_tokens", out _));
        Assert.False(doc.RootElement.TryGetProperty("reasoning_split", out _));

        TranslationStreamChunk emitted = Assert.Single(chunks);
        Assert.True(emitted.IsCompleted);
        Assert.Equal("Xin chào mọi người.", emitted.AccumulatedText);
    }

    private static string SseDeltaChunk(string? content = null, string? reasoningContent = null)
    {
        var deltaParts = new List<string>();
        if (reasoningContent is not null)
        {
            deltaParts.Add($"\"reasoning_content\":{JsonSerializer.Serialize(reasoningContent)}");
        }

        if (content is not null)
        {
            deltaParts.Add($"\"content\":{JsonSerializer.Serialize(content)}");
        }

        return "data: {\"choices\":[{\"index\":0,\"delta\":{" + string.Join(',', deltaParts) + "}}]}";
    }
}
