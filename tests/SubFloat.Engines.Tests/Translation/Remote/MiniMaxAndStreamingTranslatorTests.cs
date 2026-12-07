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
        Assert.Equal(180, defaults.MaxTokens);
        Assert.True(defaults.EnableStreaming);
        Assert.Equal(PromptStyle.SubtitleHighQuality, defaults.PromptBuilder.Options.Style);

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
        var glossary = Glossary.Create([new GlossaryTerm("Docker", "Docker"), new GlossaryTerm("Redis", "Redis")]);
        var request = new TranslationRequest(
            "Using Docker and Redis is super fast.",
            "en",
            "vi",
            contextFinals: ["First line.", "Second line.", "Third line."],
            glossary: glossary);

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
        Assert.Equal(180, root.GetProperty("max_tokens").GetInt32());
        Assert.True(root.GetProperty("stream").GetBoolean());

        string userMsg = root.GetProperty("messages")[1].GetProperty("content").GetString()!;
        Assert.Contains("First line.", userMsg, StringComparison.Ordinal);
        Assert.Contains("Third line.", userMsg, StringComparison.Ordinal);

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
        Assert.Equal(32, doc.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.False(doc.RootElement.GetProperty("stream").GetBoolean());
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
