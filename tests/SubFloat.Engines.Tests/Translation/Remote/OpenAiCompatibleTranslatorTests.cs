using System.Net;
using System.Text;
using System.Text.Json;
using SubFloat.Core.Settings;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Engines.Translation.Remote;
using Xunit;

namespace SubFloat.Engines.Tests.Translation.Remote;

public sealed class OpenAiCompatibleTranslatorTests
{
    private const string SecretCanary = "bearer-canary-9f8e7d6c5b4a";
    private const string TranscriptCanary = "CONFIDENTIAL_TRANSCRIPT_PHRASE_42";

    [Fact]
    public void Capabilities_report_remote_partials_allowed_and_max_concurrency_two()
    {
        using SocketsHttpHandler handler = OpenAiCompatibleTranslator.CreateHttpHandler();
        using var httpClient = new HttpClient(handler);
        using var translator = new OpenAiCompatibleTranslator(
            httpClient,
            new OpenAiCompatibleTranslatorOptions("http://127.0.0.1:11434/v1", "test-model"));

        Assert.Equal(TranslatorKind.Remote, translator.Capabilities.Kind);
        Assert.True(translator.Capabilities.CanAffordPartials);
        Assert.Equal(2, translator.Capabilities.MaxConcurrency);
    }

    [Fact]
    public async Task TranslateAsync_sends_expected_chat_completions_request_shape_and_parses_extra_fields()
    {
        await using var server = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(
                200,
                "OK",
                """
                {
                  "id": "chatcmpl-1",
                  "object": "chat.completion",
                  "created": 1733400000,
                  "model": "qwen-remote",
                  "extra_top_level": { "nested": [1, 2, 3] },
                  "choices": [
                    {
                      "index": 0,
                      "extra_choice": true,
                      "message": {
                        "role": "assistant",
                        "content": "Xin chào mọi người.",
                        "refusal": null
                      },
                      "finish_reason": "stop"
                    }
                  ],
                  "usage": { "prompt_tokens": 20, "completion_tokens": 5 }
                }
                """)));

        var glossary = Glossary.Create([new GlossaryTerm("SubFloat", "SubFloat")]);
        var request = new TranslationRequest(
            "Hello everyone.",
            "en",
            "vi",
            contextFinals: ["Welcome to the stream."],
            glossary: glossary);
        TranslationPrompt expectedPrompt = PromptBuilder.Default.Build(request);

        using SocketsHttpHandler handler = OpenAiCompatibleTranslator.CreateHttpHandler();
        using var httpClient = new HttpClient(handler);
        using var translator = new OpenAiCompatibleTranslator(
            httpClient,
            new OpenAiCompatibleTranslatorOptions(server.BaseUrl, "qwen-remote"));

        TranslationResult result = await translator.TranslateAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(TranslationStatus.Success, result.Status);
        Assert.Equal("Xin chào mọi người.", result.Text);

        RecordedHttpRequest recorded = Assert.Single(server.Requests);
        Assert.Equal("POST", recorded.Method);
        Assert.Equal("/v1/chat/completions", recorded.Target);
        Assert.False(recorded.Headers.ContainsKey("Authorization"));
        Assert.Contains("application/json", recorded.Headers["Content-Type"], StringComparison.OrdinalIgnoreCase);

        using JsonDocument doc = JsonDocument.Parse(recorded.Body);
        JsonElement root = doc.RootElement;
        Assert.Equal("qwen-remote", root.GetProperty("model").GetString());
        Assert.Equal(0, root.GetProperty("temperature").GetInt32());
        Assert.False(root.GetProperty("stream").GetBoolean());

        JsonElement messages = root.GetProperty("messages");
        Assert.Equal(2, messages.GetArrayLength());
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal(expectedPrompt.SystemMessage, messages[0].GetProperty("content").GetString());
        Assert.Equal("user", messages[1].GetProperty("role").GetString());
        Assert.Equal(expectedPrompt.UserMessage, messages[1].GetProperty("content").GetString());
    }

    [Fact]
    public async Task TranslateAsync_sends_bearer_header_only_when_key_exists_in_secret_store()
    {
        await using var server = new LoopbackTestServer((_, _) =>
            Task.FromResult(OkCompletion("Xin chào thế giới.")));

        var secretStore = new InMemorySecretStore();
        using SocketsHttpHandler handler = OpenAiCompatibleTranslator.CreateHttpHandler();
        using var httpClient = new HttpClient(handler);
        using var translator = new OpenAiCompatibleTranslator(
            httpClient,
            new OpenAiCompatibleTranslatorOptions(server.BaseUrl, "test-model"),
            secretStore);

        var request = new TranslationRequest("Hello world.", "en", "vi");

        // 1. No key stored -> no Authorization header.
        await translator.TranslateAsync(request, TestContext.Current.CancellationToken);
        Assert.False(server.Requests[0].Headers.ContainsKey("Authorization"));
        Assert.DoesNotContain(SecretCanary, server.Requests[0].Target, StringComparison.Ordinal);
        Assert.DoesNotContain(SecretCanary, server.Requests[0].Body, StringComparison.Ordinal);

        // 2. Key stored -> Authorization: Bearer <key>, never in URL or body.
        secretStore.Set(SecretNames.TranslationApiKey, new Secret(SecretCanary));
        await translator.TranslateAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal($"Bearer {SecretCanary}", server.Requests[1].Headers["Authorization"]);
        Assert.DoesNotContain(SecretCanary, server.Requests[1].Target, StringComparison.Ordinal);
        Assert.DoesNotContain(SecretCanary, server.Requests[1].Body, StringComparison.Ordinal);

        // 3. Key removed -> Authorization header omitted again.
        secretStore.Remove(SecretNames.TranslationApiKey);
        await translator.TranslateAsync(request, TestContext.Current.CancellationToken);
        Assert.False(server.Requests[2].Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task TranslateAsync_skips_same_language_without_http_call()
    {
        await using var server = new LoopbackTestServer((_, _) =>
            Task.FromResult(OkCompletion("unused")));

        using SocketsHttpHandler handler = OpenAiCompatibleTranslator.CreateHttpHandler();
        using var httpClient = new HttpClient(handler);
        using var translator = new OpenAiCompatibleTranslator(
            httpClient,
            new OpenAiCompatibleTranslatorOptions(server.BaseUrl, "test-model"));

        TranslationResult result = await translator.TranslateAsync(
            new TranslationRequest("Xin chào", "vi", "vi"),
            TestContext.Current.CancellationToken);

        Assert.Equal(TranslationStatus.SkippedSameLanguage, result.Status);
        Assert.Equal(0, server.RequestCount);
    }

    [Fact]
    public async Task TranslateAsync_applies_output_sanitizer_to_model_output()
    {
        await using var server = new LoopbackTestServer((_, _) =>
            Task.FromResult(OkCompletion("<think>reasoning</think>\nTranslation: \"Xin chào các bạn.\"")));

        using SocketsHttpHandler handler = OpenAiCompatibleTranslator.CreateHttpHandler();
        using var httpClient = new HttpClient(handler);
        using var translator = new OpenAiCompatibleTranslator(
            httpClient,
            new OpenAiCompatibleTranslatorOptions(server.BaseUrl, "test-model"));

        TranslationResult result = await translator.TranslateAsync(
            new TranslationRequest("Hello friends.", "en", "vi"),
            TestContext.Current.CancellationToken);

        Assert.Equal(TranslationStatus.Success, result.Status);
        Assert.Equal("Xin chào các bạn.", result.Text);
    }

    [Fact]
    public async Task TranslateAsync_enforces_eight_second_timeout_using_injected_time_provider()
    {
        var releaseServer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackTestServer(async (_, ct) =>
        {
            await releaseServer.Task.WaitAsync(ct).ConfigureAwait(false);
            return OkCompletion("too late");
        });

        var time = new FakeTimeProvider();
        using SocketsHttpHandler handler = OpenAiCompatibleTranslator.CreateHttpHandler();
        using var httpClient = new HttpClient(handler);
        using var translator = new OpenAiCompatibleTranslator(
            httpClient,
            new OpenAiCompatibleTranslatorOptions(server.BaseUrl, "test-model"),
            timeProvider: time);

        Task<TranslationResult> call = translator
            .TranslateAsync(new TranslationRequest("Hello world.", "en", "vi"), TestContext.Current.CancellationToken)
            .AsTask();

        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await server.WaitForRequestCountAsync(1, safety.Token);
        await time.WaitForActiveTimerAsync(d => d == TimeSpan.FromSeconds(8), safety.Token);

        time.Advance(TimeSpan.FromMilliseconds(7_999));
        Assert.False(call.IsCompleted);

        time.Advance(TimeSpan.FromMilliseconds(1));

        RemoteTranslationException ex = await Assert.ThrowsAsync<RemoteTranslationException>(() => call);
        Assert.Equal(RemoteTranslationErrorKind.Timeout, ex.ErrorKind);
        Assert.Equal(1, server.RequestCount);
        Assert.Equal(0, time.ActiveTimerCount);
        releaseServer.TrySetResult();
    }

    [Fact]
    public async Task TranslateAsync_enforces_timeout_when_response_body_stalls_after_headers()
    {
        var headersSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseServer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new LoopbackTestServer(async (_, stream, ct) =>
        {
            byte[] partial = Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 200\r\nConnection: close\r\n\r\n{\"choices\":");
            await stream.WriteAsync(partial, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            headersSent.TrySetResult();
            await releaseServer.Task.WaitAsync(ct).ConfigureAwait(false);
            return null;
        });

        var time = new FakeTimeProvider();
        using SocketsHttpHandler handler = OpenAiCompatibleTranslator.CreateHttpHandler();
        using var httpClient = new HttpClient(handler);
        using var translator = new OpenAiCompatibleTranslator(
            httpClient,
            new OpenAiCompatibleTranslatorOptions(server.BaseUrl, "test-model"),
            timeProvider: time);

        Task<TranslationResult> call = translator
            .TranslateAsync(new TranslationRequest("Hello world.", "en", "vi"), TestContext.Current.CancellationToken)
            .AsTask();

        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await headersSent.Task.WaitAsync(safety.Token);
        await time.WaitForActiveTimerAsync(d => d == TimeSpan.FromSeconds(8), safety.Token);

        time.Advance(TimeSpan.FromSeconds(8));

        RemoteTranslationException ex = await Assert.ThrowsAsync<RemoteTranslationException>(() => call);
        Assert.Equal(RemoteTranslationErrorKind.Timeout, ex.ErrorKind);
        Assert.Equal(0, time.ActiveTimerCount);
        releaseServer.TrySetResult();
    }

    [Fact]
    public async Task TranslateAsync_propagates_caller_cancellation_as_operation_canceled()
    {
        var releaseServer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackTestServer(async (_, ct) =>
        {
            await releaseServer.Task.WaitAsync(ct).ConfigureAwait(false);
            return OkCompletion("unused");
        });

        var time = new FakeTimeProvider();
        using SocketsHttpHandler handler = OpenAiCompatibleTranslator.CreateHttpHandler();
        using var httpClient = new HttpClient(handler);
        using var translator = new OpenAiCompatibleTranslator(
            httpClient,
            new OpenAiCompatibleTranslatorOptions(server.BaseUrl, "test-model"),
            timeProvider: time);

        using var callerCts = new CancellationTokenSource();
        Task<TranslationResult> call = translator
            .TranslateAsync(new TranslationRequest("Hello world.", "en", "vi"), callerCts.Token)
            .AsTask();

        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await server.WaitForRequestCountAsync(1, safety.Token);
        await callerCts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.Equal(0, time.ActiveTimerCount);
        releaseServer.TrySetResult();
    }

    [Theory]
    [InlineData(429, RemoteTranslationErrorKind.RateLimited, 3)]
    [InlineData(500, RemoteTranslationErrorKind.ServerError, 3)]
    [InlineData(502, RemoteTranslationErrorKind.ServerError, 3)]
    [InlineData(503, RemoteTranslationErrorKind.ServerError, 3)]
    [InlineData(401, RemoteTranslationErrorKind.KeyRejected, 1)]
    [InlineData(400, RemoteTranslationErrorKind.ClientError, 1)]
    [InlineData(403, RemoteTranslationErrorKind.ClientError, 1)]
    [InlineData(404, RemoteTranslationErrorKind.ClientError, 1)]
    public async Task TranslateAsync_retries_twice_on_429_and_5xx_and_zero_times_on_4xx(
        int statusCode,
        RemoteTranslationErrorKind expectedKind,
        int expectedAttempts)
    {
        await using var server = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(statusCode, "Error", """{"error":"details"}""")));

        var time = new FakeTimeProvider();
        double[] jitterSamples = [0.5, 0.25];
        int jitterIndex = 0;

        using SocketsHttpHandler handler = OpenAiCompatibleTranslator.CreateHttpHandler();
        using var httpClient = new HttpClient(handler);
        var options = new OpenAiCompatibleTranslatorOptions(
            server.BaseUrl,
            "test-model",
            baseRetryDelay: TimeSpan.FromMilliseconds(200),
            jitterSample: () => jitterSamples[jitterIndex++]);

        using var translator = new OpenAiCompatibleTranslator(httpClient, options, timeProvider: time);
        Task<TranslationResult> call = translator
            .TranslateAsync(new TranslationRequest("Hello world.", "en", "vi"), TestContext.Current.CancellationToken)
            .AsTask();

        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        if (expectedAttempts == 3)
        {
            // Attempt 1 fails -> backoff = 200ms * (1 + 0.5) = 300ms
            await server.WaitForRequestCountAsync(1, safety.Token);
            await time.WaitForActiveTimerAsync(d => d == TimeSpan.FromMilliseconds(300), safety.Token);
            time.Advance(TimeSpan.FromMilliseconds(300));

            // Attempt 2 fails -> backoff = 400ms * (1 + 0.25) = 500ms
            await server.WaitForRequestCountAsync(2, safety.Token);
            await time.WaitForActiveTimerAsync(d => d == TimeSpan.FromMilliseconds(500), safety.Token);
            time.Advance(TimeSpan.FromMilliseconds(500));
        }

        RemoteTranslationException ex = await Assert.ThrowsAsync<RemoteTranslationException>(() => call);
        Assert.Equal(expectedKind, ex.ErrorKind);
        Assert.Equal((HttpStatusCode)statusCode, ex.StatusCode);
        Assert.Equal(expectedAttempts, server.RequestCount);
        Assert.Equal(0, time.ActiveTimerCount);
    }

    [Fact]
    public async Task TranslateAsync_honours_retry_after_delta_and_caps_large_retry_after_values()
    {
        int attempt = 0;
        await using var server = new LoopbackTestServer((_, _) =>
        {
            int current = Interlocked.Increment(ref attempt);
            return current switch
            {
                1 => Task.FromResult(new TestHttpResponse(
                    429,
                    "Too Many Requests",
                    "{}",
                    Headers: new Dictionary<string, string> { ["Retry-After"] = "2" })),
                2 => Task.FromResult(new TestHttpResponse(
                    429,
                    "Too Many Requests",
                    "{}",
                    Headers: new Dictionary<string, string> { ["Retry-After"] = "120" })),
                _ => Task.FromResult(OkCompletion("Xin chào thế giới.")),
            };
        });

        var time = new FakeTimeProvider();
        using SocketsHttpHandler handler = OpenAiCompatibleTranslator.CreateHttpHandler();
        using var httpClient = new HttpClient(handler);
        var options = new OpenAiCompatibleTranslatorOptions(
            server.BaseUrl,
            "test-model",
            maxRetryAfterDelay: TimeSpan.FromSeconds(5),
            jitterSample: () => 0.0);

        using var translator = new OpenAiCompatibleTranslator(httpClient, options, timeProvider: time);
        Task<TranslationResult> call = translator
            .TranslateAsync(new TranslationRequest("Hello world.", "en", "vi"), TestContext.Current.CancellationToken)
            .AsTask();

        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // Retry 1 honours Retry-After: 2s
        await server.WaitForRequestCountAsync(1, safety.Token);
        await time.WaitForActiveTimerAsync(d => d == TimeSpan.FromSeconds(2), safety.Token);
        time.Advance(TimeSpan.FromSeconds(2));

        // Retry 2 caps Retry-After: 120s to MaxRetryAfterDelay (5s)
        await server.WaitForRequestCountAsync(2, safety.Token);
        await time.WaitForActiveTimerAsync(d => d == TimeSpan.FromSeconds(5), safety.Token);
        time.Advance(TimeSpan.FromSeconds(5));

        TranslationResult result = await call;
        Assert.Equal(TranslationStatus.Success, result.Status);
        Assert.Equal("Xin chào thế giới.", result.Text);
        Assert.Equal(3, server.RequestCount);
    }

    [Fact]
    public async Task TranslateAsync_honours_retry_after_http_date_using_injected_time_provider()
    {
        var time = new FakeTimeProvider();
        DateTimeOffset retryAt = time.GetUtcNow().AddSeconds(3);
        int attempt = 0;

        await using var server = new LoopbackTestServer((_, _) =>
        {
            int current = Interlocked.Increment(ref attempt);
            return current == 1
                ? Task.FromResult(new TestHttpResponse(
                    503,
                    "Service Unavailable",
                    "{}",
                    Headers: new Dictionary<string, string> { ["Retry-After"] = retryAt.ToString("R") }))
                : Task.FromResult(OkCompletion("Xin chào thế giới."));
        });

        using SocketsHttpHandler handler = OpenAiCompatibleTranslator.CreateHttpHandler();
        using var httpClient = new HttpClient(handler);
        using var translator = new OpenAiCompatibleTranslator(
            httpClient,
            new OpenAiCompatibleTranslatorOptions(server.BaseUrl, "test-model", jitterSample: () => 0.0),
            timeProvider: time);

        Task<TranslationResult> call = translator
            .TranslateAsync(new TranslationRequest("Hello world.", "en", "vi"), TestContext.Current.CancellationToken)
            .AsTask();

        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await server.WaitForRequestCountAsync(1, safety.Token);
        await time.WaitForActiveTimerAsync(d => d == TimeSpan.FromSeconds(3), safety.Token);
        time.Advance(TimeSpan.FromSeconds(3));

        TranslationResult result = await call;
        Assert.Equal(TranslationStatus.Success, result.Status);
        Assert.Equal(2, server.RequestCount);
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("""{"choices":[]}""")]
    [InlineData("""{"choices":[{"message":{}}]}""")]
    [InlineData("""{"choices":[{"message":{"content":123}}]}""")]
    [InlineData("""{"choices":[{"message":{"content":null}}]}""")]
    public async Task TranslateAsync_rejects_malformed_json_with_typed_error_and_no_retry(string payload)
    {
        await using var server = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(200, "OK", payload)));

        using SocketsHttpHandler handler = OpenAiCompatibleTranslator.CreateHttpHandler();
        using var httpClient = new HttpClient(handler);
        using var translator = new OpenAiCompatibleTranslator(
            httpClient,
            new OpenAiCompatibleTranslatorOptions(server.BaseUrl, "test-model"));

        RemoteTranslationException ex = await Assert.ThrowsAsync<RemoteTranslationException>(
            async () => await translator.TranslateAsync(
                new TranslationRequest("Hello world.", "en", "vi"),
                TestContext.Current.CancellationToken));

        Assert.Equal(RemoteTranslationErrorKind.MalformedResponse, ex.ErrorKind);
        Assert.Equal(1, server.RequestCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TranslateAsync_rejects_oversized_response_beyond_64kb_cap(bool omitContentLength)
    {
        string hugeContent = new('a', 70_000);
        string payload = $$$"""{"choices":[{"message":{"content":"{{{hugeContent}}}"}}]}""";

        await using var server = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(200, "OK", payload, OmitContentLength: omitContentLength)));

        using SocketsHttpHandler handler = OpenAiCompatibleTranslator.CreateHttpHandler();
        using var httpClient = new HttpClient(handler);
        using var translator = new OpenAiCompatibleTranslator(
            httpClient,
            new OpenAiCompatibleTranslatorOptions(server.BaseUrl, "test-model"));

        RemoteTranslationException ex = await Assert.ThrowsAsync<RemoteTranslationException>(
            async () => await translator.TranslateAsync(
                new TranslationRequest("Hello world.", "en", "vi"),
                TestContext.Current.CancellationToken));

        Assert.Equal(RemoteTranslationErrorKind.ResponseTooLarge, ex.ErrorKind);
        Assert.Equal(1, server.RequestCount);
    }

    [Fact]
    public async Task TranslateAsync_refuses_redirect_to_another_host_without_contacting_target()
    {
        await using var targetServer = new LoopbackTestServer((_, _) =>
            Task.FromResult(OkCompletion("should never be reached")));

        await using var primaryServer = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(
                302,
                "Found",
                "",
                Headers: new Dictionary<string, string>
                {
                    ["Location"] = $"{targetServer.BaseUrl}/chat/completions",
                })));

        using SocketsHttpHandler handler = OpenAiCompatibleTranslator.CreateHttpHandler();
        using var httpClient = new HttpClient(handler);
        using var translator = new OpenAiCompatibleTranslator(
            httpClient,
            new OpenAiCompatibleTranslatorOptions(primaryServer.BaseUrl, "test-model"));

        RemoteTranslationException ex = await Assert.ThrowsAsync<RemoteTranslationException>(
            async () => await translator.TranslateAsync(
                new TranslationRequest("Hello world.", "en", "vi"),
                TestContext.Current.CancellationToken));

        Assert.Equal(RemoteTranslationErrorKind.RedirectRefused, ex.ErrorKind);
        Assert.Equal(HttpStatusCode.Found, ex.StatusCode);
        Assert.Equal(1, primaryServer.RequestCount);
        Assert.Equal(0, targetServer.RequestCount);
    }

    [Fact]
    public async Task TranslateAsync_rejects_cross_origin_redirect_even_if_caller_client_auto_follows()
    {
        await using var targetServer = new LoopbackTestServer((_, _) =>
            Task.FromResult(OkCompletion("Xin chào.")));

        await using var primaryServer = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(
                307,
                "Temporary Redirect",
                "",
                Headers: new Dictionary<string, string>
                {
                    ["Location"] = $"{targetServer.BaseUrl}/chat/completions",
                })));

        // Caller supplied a raw HttpClient with default AllowAutoRedirect = true.
        using var httpClient = new HttpClient();
        using var translator = new OpenAiCompatibleTranslator(
            httpClient,
            new OpenAiCompatibleTranslatorOptions(primaryServer.BaseUrl, "test-model"));

        RemoteTranslationException ex = await Assert.ThrowsAsync<RemoteTranslationException>(
            async () => await translator.TranslateAsync(
                new TranslationRequest("Hello world.", "en", "vi"),
                TestContext.Current.CancellationToken));

        Assert.Equal(RemoteTranslationErrorKind.RedirectRefused, ex.ErrorKind);
    }

    [Fact]
    public async Task TestConnectionAsync_reports_success_and_typed_failures()
    {
        var time = new FakeTimeProvider();
        int step = 0;

        await using var server = new LoopbackTestServer((_, _) =>
        {
            int current = Interlocked.Increment(ref step);
            return current switch
            {
                1 => Task.FromResult(OkCompletion("OK")),
                2 => Task.FromResult(new TestHttpResponse(401, "Unauthorized", """{"error":"bad key"}""")),
                _ => Task.FromResult(new TestHttpResponse(200, "OK", "{broken")),
            };
        });

        using SocketsHttpHandler handler = OpenAiCompatibleTranslator.CreateHttpHandler();
        using var httpClient = new HttpClient(handler);
        using var translator = new OpenAiCompatibleTranslator(
            httpClient,
            new OpenAiCompatibleTranslatorOptions(server.BaseUrl, "test-model"),
            timeProvider: time);

        RemoteConnectionTestResult ok = await translator.TestConnectionAsync(TestContext.Current.CancellationToken);
        Assert.True(ok.IsSuccess);
        Assert.Equal(RemoteTranslationErrorKind.None, ok.ErrorKind);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        RemoteConnectionTestResult rejected = await translator.TestConnectionAsync(TestContext.Current.CancellationToken);
        Assert.False(rejected.IsSuccess);
        Assert.Equal(RemoteTranslationErrorKind.KeyRejected, rejected.ErrorKind);
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);

        RemoteConnectionTestResult malformed = await translator.TestConnectionAsync(TestContext.Current.CancellationToken);
        Assert.False(malformed.IsSuccess);
        Assert.Equal(RemoteTranslationErrorKind.MalformedResponse, malformed.ErrorKind);
    }

    [Fact]
    public async Task Logs_exceptions_and_ToString_never_contain_api_key_or_transcript_text()
    {
        int scenario = 0;
        await using var server = new LoopbackTestServer((_, _) =>
        {
            int current = Interlocked.Increment(ref scenario);
            return current switch
            {
                1 => Task.FromResult(OkCompletion("Bản dịch cho văn bản bí mật.")),
                2 => Task.FromResult(new TestHttpResponse(
                    401,
                    "Unauthorized",
                    $"Invalid key {SecretCanary} for {TranscriptCanary}")),
                3 => Task.FromResult(new TestHttpResponse(
                    200,
                    "OK",
                    $"not-json {SecretCanary} {TranscriptCanary}")),
                4 => Task.FromResult(new TestHttpResponse(
                    302,
                    "Found",
                    "",
                    Headers: new Dictionary<string, string>
                    {
                        ["Location"] = $"https://other.example/{SecretCanary}?t={TranscriptCanary}",
                    })),
                _ => Task.FromResult(new TestHttpResponse(500, "Internal Server Error", $"{SecretCanary} {TranscriptCanary}")),
            };
        });

        var logs = new List<RemoteTranslatorLogEntry>();
        var secretStore = new InMemorySecretStore();
        secretStore.Set(SecretNames.TranslationApiKey, new Secret(SecretCanary));

        var time = new FakeTimeProvider();
        using SocketsHttpHandler handler = OpenAiCompatibleTranslator.CreateHttpHandler();
        using var httpClient = new HttpClient(handler);
        var options = new OpenAiCompatibleTranslatorOptions(
            server.BaseUrl,
            "test-model",
            maxRetries: 0,
            log: entry =>
            {
                lock (logs)
                {
                    logs.Add(entry);
                }
            });

        using var translator = new OpenAiCompatibleTranslator(httpClient, options, secretStore, time);
        var request = new TranslationRequest(TranscriptCanary, "en", "vi");

        var observedText = new List<string>
        {
            options.ToString(),
            translator.ToString(),
            request.ToString(),
        };

        // Scenario 1: success
        TranslationResult ok = await translator.TranslateAsync(request, TestContext.Current.CancellationToken);
        observedText.Add(ok.ToString());

        // Scenarios 2-5: 401, malformed JSON, redirect, 500
        for (int i = 0; i < 4; i++)
        {
            RemoteTranslationException ex = await Assert.ThrowsAsync<RemoteTranslationException>(
                async () => await translator.TranslateAsync(request, TestContext.Current.CancellationToken));
            observedText.Add(ex.Message);
            observedText.Add(ex.ToString());
        }

        // Scenario 6: TestConnectionAsync failure
        RemoteConnectionTestResult probe = await translator.TestConnectionAsync(TestContext.Current.CancellationToken);
        observedText.Add(probe.Message);
        observedText.Add(probe.ToString());

        // Scenario 7: Invalid header value in secret store (must not echo key)
        secretStore.Set(SecretNames.TranslationApiKey, new Secret(SecretCanary + "\r\nX-Injected: 1"));
        RemoteTranslationException badKeyEx = await Assert.ThrowsAsync<RemoteTranslationException>(
            async () => await translator.TranslateAsync(request, TestContext.Current.CancellationToken));
        observedText.Add(badKeyEx.Message);
        observedText.Add(badKeyEx.ToString());

        Assert.NotEmpty(logs);
        foreach (RemoteTranslatorLogEntry entry in logs)
        {
            observedText.Add(entry.Message);
            observedText.Add(entry.ToString());
        }

        foreach (string text in observedText)
        {
            Assert.DoesNotContain(SecretCanary, text, StringComparison.Ordinal);
            Assert.DoesNotContain(TranscriptCanary, text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Dispose_respects_http_client_ownership_and_guards_subsequent_calls()
    {
        await using var server = new LoopbackTestServer((_, _) =>
            Task.FromResult(OkCompletion("Xin chào.")));

        using SocketsHttpHandler handler = OpenAiCompatibleTranslator.CreateHttpHandler();
        using var callerClient = new HttpClient(handler);
        var translator = new OpenAiCompatibleTranslator(
            callerClient,
            new OpenAiCompatibleTranslatorOptions(server.BaseUrl, "test-model"),
            disposeHttpClient: false);

        translator.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(
            async () => await translator.TranslateAsync(
                new TranslationRequest("Hello", "en", "vi"),
                TestContext.Current.CancellationToken));

        await Assert.ThrowsAsync<ObjectDisposedException>(
            async () => await translator.TestConnectionAsync(TestContext.Current.CancellationToken));

        // Caller-owned HttpClient must still be usable after translator disposal.
        using HttpResponseMessage response = await callerClient.GetAsync(
            $"{server.BaseUrl}/health",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task TranslateAsync_tolerates_utf8_bom_in_json_response()
    {
        byte[] bom = [0xEF, 0xBB, 0xBF];
        byte[] json = Encoding.UTF8.GetBytes("""{"choices":[{"message":{"content":"Xin chào."}}]}""");
        byte[] combined = [.. bom, .. json];

        await using var server = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(200, "OK", RawBody: combined)));

        using SocketsHttpHandler handler = OpenAiCompatibleTranslator.CreateHttpHandler();
        using var httpClient = new HttpClient(handler);
        using var translator = new OpenAiCompatibleTranslator(
            httpClient,
            new OpenAiCompatibleTranslatorOptions(server.BaseUrl, "test-model"));

        TranslationResult result = await translator.TranslateAsync(
            new TranslationRequest("Hello.", "en", "vi"),
            TestContext.Current.CancellationToken);

        Assert.Equal(TranslationStatus.Success, result.Status);
        Assert.Equal("Xin chào.", result.Text);
    }

    [Fact]
    public async Task TranslateAsync_enforces_exact_max_response_bytes_boundary()
    {
        const int limit = 1_024;
        const string prefix = "{\"choices\":[{\"message\":{\"content\":\"Xin chào.\"}}],\"pad\":\"";
        const string suffix = "\"}";
        // Build payloads whose UTF-8 byte lengths are exactly limit and limit + 1.
        int exactPad = limit - Encoding.UTF8.GetByteCount(prefix) - Encoding.UTF8.GetByteCount(suffix);
        string exactPayload = prefix + new string('x', exactPad) + suffix;
        string overPayload = prefix + new string('x', exactPad + 1) + suffix;
        Assert.Equal(limit, Encoding.UTF8.GetByteCount(exactPayload));
        Assert.Equal(limit + 1, Encoding.UTF8.GetByteCount(overPayload));

        int call = 0;
        await using var server = new LoopbackTestServer((_, _) =>
        {
            int current = Interlocked.Increment(ref call);
            return Task.FromResult(new TestHttpResponse(
                200,
                "OK",
                current == 1 ? exactPayload : overPayload,
                OmitContentLength: true));
        });

        using SocketsHttpHandler handler = OpenAiCompatibleTranslator.CreateHttpHandler();
        using var httpClient = new HttpClient(handler);
        using var translator = new OpenAiCompatibleTranslator(
            httpClient,
            new OpenAiCompatibleTranslatorOptions(server.BaseUrl, "test-model", maxResponseBytes: limit));

        TranslationResult ok = await translator.TranslateAsync(
            new TranslationRequest("Hello.", "en", "vi"),
            TestContext.Current.CancellationToken);
        Assert.Equal(TranslationStatus.Success, ok.Status);
        Assert.Equal("Xin chào.", ok.Text);

        RemoteTranslationException ex = await Assert.ThrowsAsync<RemoteTranslationException>(
            async () => await translator.TranslateAsync(
                new TranslationRequest("Hello.", "en", "vi"),
                TestContext.Current.CancellationToken));
        Assert.Equal(RemoteTranslationErrorKind.ResponseTooLarge, ex.ErrorKind);
    }

    [Fact]
    public async Task TranslateAsync_returns_validation_failed_without_retry_when_output_echoes_source()
    {
        await using var server = new LoopbackTestServer((_, _) =>
            Task.FromResult(OkCompletion("This is an English sentence.")));

        using SocketsHttpHandler handler = OpenAiCompatibleTranslator.CreateHttpHandler();
        using var httpClient = new HttpClient(handler);
        using var translator = new OpenAiCompatibleTranslator(
            httpClient,
            new OpenAiCompatibleTranslatorOptions(server.BaseUrl, "test-model"));

        TranslationResult result = await translator.TranslateAsync(
            new TranslationRequest("This is an English sentence.", "en", "vi"),
            TestContext.Current.CancellationToken);

        Assert.Equal(TranslationStatus.ValidationFailed, result.Status);
        Assert.Equal(1, server.RequestCount);
    }

    [Fact]
    public async Task TestConnectionAsync_reports_insecure_endpoint_and_propagates_cancellation()
    {
        var publicResolver = new EndpointAddressPolicyTests.ScriptedAddressResolver(
            _ => [IPAddress.Parse("93.184.216.34")]);

        using SocketsHttpHandler handler = OpenAiCompatibleTranslator.CreateHttpHandler(publicResolver);
        using var httpClient = new HttpClient(handler);
        using var translator = new OpenAiCompatibleTranslator(
            httpClient,
            new OpenAiCompatibleTranslatorOptions("http://example.com/v1", "test-model", addressResolver: publicResolver));

        RemoteConnectionTestResult policyResult = await translator.TestConnectionAsync(TestContext.Current.CancellationToken);
        Assert.False(policyResult.IsSuccess);
        Assert.Equal(RemoteTranslationErrorKind.InsecureEndpoint, policyResult.ErrorKind);

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => translator.TestConnectionAsync(cancelled.Token));
    }

    [Fact]
    public async Task Dispose_disposes_owned_http_client_when_configured()
    {
        var ownedClient = new HttpClient(OpenAiCompatibleTranslator.CreateHttpHandler());
        var translator = new OpenAiCompatibleTranslator(
            ownedClient,
            new OpenAiCompatibleTranslatorOptions("http://127.0.0.1:11434/v1", "test-model"),
            disposeHttpClient: true);

        translator.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => ownedClient.GetAsync("http://127.0.0.1:1/", TestContext.Current.CancellationToken));
    }

    private static TestHttpResponse OkCompletion(string content)
    {
        string json = JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    index = 0,
                    message = new
                    {
                        role = "assistant",
                        content,
                    },
                },
            },
        });
        return new TestHttpResponse(200, "OK", json);
    }
}
