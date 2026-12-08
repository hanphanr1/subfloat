using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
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
    public void Capabilities_report_remote_partials_allowed_and_default_concurrency_three()
    {
        using var translator = new OpenAiCompatibleTranslator(
            new OpenAiCompatibleTranslatorOptions("http://127.0.0.1:11434/v1", "test-model"));

        Assert.Equal(TranslatorKind.Remote, translator.Capabilities.Kind);
        Assert.True(translator.Capabilities.CanAffordPartials);
        Assert.Equal(3, translator.Capabilities.MaxConcurrency);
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

        using var translator = new OpenAiCompatibleTranslator(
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
        using var translator = new OpenAiCompatibleTranslator(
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

        using var translator = new OpenAiCompatibleTranslator(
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

        using var translator = new OpenAiCompatibleTranslator(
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
        using var translator = new OpenAiCompatibleTranslator(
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
        using var translator = new OpenAiCompatibleTranslator(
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
        using var translator = new OpenAiCompatibleTranslator(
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
    [InlineData(403, RemoteTranslationErrorKind.AccessDenied, 1)]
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

        var options = new OpenAiCompatibleTranslatorOptions(
            server.BaseUrl,
            "test-model",
            baseRetryDelay: TimeSpan.FromMilliseconds(200),
            jitterSample: () => jitterSamples[jitterIndex++]);

        using var translator = new OpenAiCompatibleTranslator(options, timeProvider: time);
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
        var options = new OpenAiCompatibleTranslatorOptions(
            server.BaseUrl,
            "test-model",
            maxRetryAfterDelay: TimeSpan.FromSeconds(5),
            jitterSample: () => 0.0);

        using var translator = new OpenAiCompatibleTranslator(options, timeProvider: time);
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

        using var translator = new OpenAiCompatibleTranslator(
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
    [InlineData("""{"choices":[{"message":{"content":"\ud800"}}]}""")]
    [InlineData("""{"choices":[{"message":{"content":"\udc00 tail"}}]}""")]
    [InlineData("""{"choices":[{"message":{"content":"ok \ud800\u0041"}}]}""")]
    public async Task TranslateAsync_rejects_malformed_json_with_typed_error_and_no_retry(string payload)
    {
        await using var server = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(200, "OK", payload)));

        using var translator = new OpenAiCompatibleTranslator(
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

        using var translator = new OpenAiCompatibleTranslator(
            new OpenAiCompatibleTranslatorOptions(server.BaseUrl, "test-model"));

        RemoteTranslationException ex = await Assert.ThrowsAsync<RemoteTranslationException>(
            async () => await translator.TranslateAsync(
                new TranslationRequest("Hello world.", "en", "vi"),
                TestContext.Current.CancellationToken));

        Assert.Equal(RemoteTranslationErrorKind.ResponseTooLarge, ex.ErrorKind);
        Assert.Equal(1, server.RequestCount);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task TranslateAsync_refuses_cross_host_redirect_and_target_receives_no_request(int status)
    {
        await using var targetServer = new LoopbackTestServer((_, _) =>
            Task.FromResult(OkCompletion("should never be reached")));

        await using var primaryServer = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(
                status,
                "Redirect",
                "",
                Headers: new Dictionary<string, string>
                {
                    ["Location"] = $"{targetServer.BaseUrl}/chat/completions",
                })));

        var secretStore = new InMemorySecretStore();
        secretStore.Set(SecretNames.TranslationApiKey, new Secret(SecretCanary));
        using var translator = new OpenAiCompatibleTranslator(
            new OpenAiCompatibleTranslatorOptions(primaryServer.BaseUrl, "test-model"),
            secretStore);

        RemoteTranslationException ex = await Assert.ThrowsAsync<RemoteTranslationException>(
            async () => await translator.TranslateAsync(
                new TranslationRequest(TranscriptCanary, "en", "vi"),
                TestContext.Current.CancellationToken));

        Assert.Equal(RemoteTranslationErrorKind.RedirectRefused, ex.ErrorKind);
        Assert.Equal((HttpStatusCode)status, ex.StatusCode);

        // The configured (consented) endpoint received the request ...
        RecordedHttpRequest sent = Assert.Single(primaryServer.Requests);
        Assert.Contains(TranscriptCanary, sent.Body, StringComparison.Ordinal);
        Assert.Equal($"Bearer {SecretCanary}", sent.Headers["Authorization"]);

        // ... and the redirect target received nothing: no transcript, no key, no request at all.
        Assert.Equal(0, targetServer.RequestCount);
    }

    [Fact]
    public void Public_api_offers_no_way_to_supply_a_redirect_following_http_client_or_handler()
    {
        // The .NET default transport follows redirects (and re-POSTs the body on 307/308). Such a transport
        // must not be injectable into the translator through any public constructor, method, or property.
        using var followingHandler = new SocketsHttpHandler { AllowAutoRedirect = true };
        using var followingClient = new HttpClient(followingHandler, disposeHandler: false);
        Assert.True(followingHandler.AllowAutoRedirect);

        const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (Type type in new[] { typeof(OpenAiCompatibleTranslator), typeof(OpenAiCompatibleTranslatorOptions) })
        {
            IEnumerable<MethodBase> members = type.GetConstructors(flags).Cast<MethodBase>().Concat(type.GetMethods(flags));
            foreach (MethodBase member in members)
            {
                foreach (ParameterInfo parameter in member.GetParameters())
                {
                    Type parameterType = parameter.ParameterType;
                    bool acceptsTransport = parameterType != typeof(object)
                        && (parameterType.IsInstanceOfType(followingHandler) || parameterType.IsInstanceOfType(followingClient));
                    Assert.False(acceptsTransport, $"{type.Name}.{member.Name} accepts a caller-supplied transport ({parameterType.Name}).");
                }

                if (member is MethodInfo method)
                {
                    Assert.False(
                        typeof(HttpMessageHandler).IsAssignableFrom(method.ReturnType)
                            || typeof(HttpMessageInvoker).IsAssignableFrom(method.ReturnType),
                        $"{type.Name}.{method.Name} exposes a transport.");
                }
            }

            foreach (PropertyInfo property in type.GetProperties(flags))
            {
                Assert.False(
                    typeof(HttpMessageHandler).IsAssignableFrom(property.PropertyType)
                        || typeof(HttpMessageInvoker).IsAssignableFrom(property.PropertyType),
                    $"{type.Name}.{property.Name} exposes a transport.");
            }
        }
    }

    [Theory]
    [InlineData("http://127.0.0.1:11434/v1", false)]
    [InlineData("http://192.168.1.10:1234/v1", false)]
    [InlineData("https://api.example.com/v1", true)]
    public void Owned_transport_never_follows_redirects_and_skips_proxies_for_plaintext_endpoints(
        string baseUrl,
        bool expectProxy)
    {
        var options = new OpenAiCompatibleTranslatorOptions(baseUrl, "test-model");
        using SocketsHttpHandler handler = OpenAiCompatibleTranslator.CreateHttpHandler(options);

        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.Equal(DecompressionMethods.None, handler.AutomaticDecompression);
        Assert.Equal(expectProxy, handler.UseProxy);
        Assert.Equal(options.RequestTimeout, handler.ConnectTimeout);
        Assert.NotNull(handler.ConnectCallback);
    }

    [Fact]
    public async Task ConnectCallback_falls_back_to_next_address_when_socket_creation_throws_address_family_not_supported()
    {
        await using var server = new LoopbackTestServer((_, _) =>
            Task.FromResult(OkCompletion("Xin chào.")));

        var dualStackResolver = new EndpointAddressPolicyTests.ScriptedAddressResolver(
            _ => [IPAddress.IPv6Loopback, IPAddress.Loopback]);

        var attemptedFamilies = new List<AddressFamily>();
        Socket SocketFactory(AddressFamily family)
        {
            attemptedFamilies.Add(family);
            if (family == AddressFamily.InterNetworkV6)
            {
                throw new SocketException((int)SocketError.AddressFamilyNotSupported);
            }

            return new Socket(family, SocketType.Stream, ProtocolType.Tcp);
        }

        var options = new OpenAiCompatibleTranslatorOptions(
            $"http://dualstack.test:{server.Port}/v1",
            "test-model",
            maxRetries: 0,
            addressResolver: dualStackResolver);

        using SocketsHttpHandler handler = OpenAiCompatibleTranslator.CreateHttpHandler(options, SocketFactory);
        using var client = new HttpClient(handler, disposeHandler: false);
        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            safety.Token,
            TestContext.Current.CancellationToken);

        using HttpResponseMessage response = await client.PostAsync(
            options.EndpointUri,
            new StringContent("{}"),
            linked.Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, server.RequestCount);
        Assert.Equal([AddressFamily.InterNetworkV6, AddressFamily.InterNetwork], attemptedFamilies);
    }

    [Fact]
    public async Task TranslateAsync_bounds_hanging_dns_resolution_by_the_eight_second_timeout()
    {
        var resolverEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hangingResolver = new HangingAddressResolver(resolverEntered);
        var time = new FakeTimeProvider();
        using var translator = new OpenAiCompatibleTranslator(
            new OpenAiCompatibleTranslatorOptions(
                "http://llm.lan:1234/v1",
                "test-model",
                maxRetries: 0,
                addressResolver: hangingResolver),
            timeProvider: time);

        Task<TranslationResult> call = translator
            .TranslateAsync(new TranslationRequest("Hello world.", "en", "vi"), TestContext.Current.CancellationToken)
            .AsTask();

        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await resolverEntered.Task.WaitAsync(safety.Token);
        await time.WaitForActiveTimerAsync(d => d == TimeSpan.FromSeconds(8), safety.Token);
        time.Advance(TimeSpan.FromSeconds(8));

        RemoteTranslationException ex = await Assert.ThrowsAsync<RemoteTranslationException>(() => call.WaitAsync(safety.Token));
        Assert.Equal(RemoteTranslationErrorKind.Timeout, ex.ErrorKind);
        Assert.Equal(0, time.ActiveTimerCount);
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

        using var translator = new OpenAiCompatibleTranslator(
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

        using var translator = new OpenAiCompatibleTranslator(options, secretStore, time);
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
    public async Task Dispose_is_idempotent_and_guards_subsequent_calls()
    {
        var translator = new OpenAiCompatibleTranslator(
            new OpenAiCompatibleTranslatorOptions("http://127.0.0.1:11434/v1", "test-model"));

        translator.Dispose();
        translator.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(
            async () => await translator.TranslateAsync(
                new TranslationRequest("Hello", "en", "vi"),
                TestContext.Current.CancellationToken));

        await Assert.ThrowsAsync<ObjectDisposedException>(
            async () => await translator.TestConnectionAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Dispose_during_in_flight_request_surfaces_object_disposed_not_timeout()
    {
        var releaseServer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackTestServer(async (_, ct) =>
        {
            await releaseServer.Task.WaitAsync(ct).ConfigureAwait(false);
            return OkCompletion("too late");
        });

        var time = new FakeTimeProvider();
        var translator = new OpenAiCompatibleTranslator(
            new OpenAiCompatibleTranslatorOptions(server.BaseUrl, "test-model"),
            timeProvider: time);

        Task<TranslationResult> call = translator
            .TranslateAsync(new TranslationRequest("Hello world.", "en", "vi"), TestContext.Current.CancellationToken)
            .AsTask();

        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await server.WaitForRequestCountAsync(1, safety.Token);
        translator.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => call.WaitAsync(safety.Token));
        Assert.Equal(0, time.ActiveTimerCount);
        releaseServer.TrySetResult();
    }

    [Fact]
    public async Task Dispose_during_retry_backoff_interrupts_delay_immediately_without_advancing_time()
    {
        await using var server = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(
                503,
                "Service Unavailable",
                "{}",
                Headers: new Dictionary<string, string> { ["Retry-After"] = "5" })));

        var time = new FakeTimeProvider();
        var translator = new OpenAiCompatibleTranslator(
            new OpenAiCompatibleTranslatorOptions(
                server.BaseUrl,
                "test-model",
                maxRetryAfterDelay: TimeSpan.FromSeconds(5)),
            timeProvider: time);

        Task<TranslationResult> call = translator
            .TranslateAsync(new TranslationRequest("Hello world.", "en", "vi"), TestContext.Current.CancellationToken)
            .AsTask();

        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await server.WaitForRequestCountAsync(1, safety.Token);
        await time.WaitForActiveTimerAsync(d => d == TimeSpan.FromSeconds(5), safety.Token);
        Assert.False(call.IsCompleted);

        translator.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => call.WaitAsync(safety.Token));
        Assert.Equal(1, server.RequestCount);
        Assert.Equal(0, time.ActiveTimerCount);
    }

    [Fact]
    public async Task Dispose_during_dns_resolution_interrupts_attempt_immediately_without_advancing_time()
    {
        var resolverEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hangingResolver = new HangingAddressResolver(resolverEntered);
        var time = new FakeTimeProvider();
        var translator = new OpenAiCompatibleTranslator(
            new OpenAiCompatibleTranslatorOptions(
                "http://llm.lan:1234/v1",
                "test-model",
                maxRetries: 0,
                addressResolver: hangingResolver),
            timeProvider: time);

        Task<TranslationResult> call = translator
            .TranslateAsync(new TranslationRequest("Hello world.", "en", "vi"), TestContext.Current.CancellationToken)
            .AsTask();

        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await resolverEntered.Task.WaitAsync(safety.Token);
        await time.WaitForActiveTimerAsync(d => d == TimeSpan.FromSeconds(8), safety.Token);
        Assert.False(call.IsCompleted);

        translator.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => call.WaitAsync(safety.Token));
        Assert.Equal(0, time.ActiveTimerCount);
    }

    [Fact]
    public async Task TranslateAsync_tolerates_utf8_bom_in_json_response()
    {
        byte[] bom = [0xEF, 0xBB, 0xBF];
        byte[] json = Encoding.UTF8.GetBytes("""{"choices":[{"message":{"content":"Xin chào."}}]}""");
        byte[] combined = [.. bom, .. json];

        await using var server = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(200, "OK", RawBody: combined)));

        using var translator = new OpenAiCompatibleTranslator(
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

        using var translator = new OpenAiCompatibleTranslator(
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

        using var translator = new OpenAiCompatibleTranslator(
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

        using var translator = new OpenAiCompatibleTranslator(
            new OpenAiCompatibleTranslatorOptions("http://example.com/v1", "test-model", addressResolver: publicResolver));

        RemoteConnectionTestResult policyResult = await translator.TestConnectionAsync(TestContext.Current.CancellationToken);
        Assert.False(policyResult.IsSuccess);
        Assert.Equal(RemoteTranslationErrorKind.InsecureEndpoint, policyResult.ErrorKind);

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => translator.TestConnectionAsync(cancelled.Token));
    }

    [Fact]
    public async Task TestConnectionAsync_probes_once_without_retry_backoff()
    {
        await using var server = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(503, "Service Unavailable", "{}")));

        var time = new FakeTimeProvider();
        using var translator = new OpenAiCompatibleTranslator(
            new OpenAiCompatibleTranslatorOptions(server.BaseUrl, "test-model"),
            timeProvider: time);

        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        RemoteConnectionTestResult result = await translator
            .TestConnectionAsync(TestContext.Current.CancellationToken)
            .WaitAsync(safety.Token);

        Assert.False(result.IsSuccess);
        Assert.Equal(RemoteTranslationErrorKind.ServerError, result.ErrorKind);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, result.StatusCode);
        Assert.Equal(1, server.RequestCount);
        Assert.Equal(0, time.ActiveTimerCount);
    }

    [Fact]
    public async Task TestConnectionAsync_maps_lone_surrogate_content_to_malformed_response()
    {
        await using var server = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(200, "OK", """{"choices":[{"message":{"content":"\ud800"}}]}""")));

        using var translator = new OpenAiCompatibleTranslator(
            new OpenAiCompatibleTranslatorOptions(server.BaseUrl, "test-model"));

        RemoteConnectionTestResult result = await translator.TestConnectionAsync(TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        Assert.Equal(RemoteTranslationErrorKind.MalformedResponse, result.ErrorKind);
    }

    [Fact]
    public async Task Secret_store_failure_maps_to_typed_configuration_error_without_contacting_endpoint()
    {
        await using var server = new LoopbackTestServer((_, _) =>
            Task.FromResult(OkCompletion("Xin chào.")));

        using var translator = new OpenAiCompatibleTranslator(
            new OpenAiCompatibleTranslatorOptions(server.BaseUrl, "test-model"),
            new ThrowingSecretStore());

        RemoteTranslationException ex = await Assert.ThrowsAsync<RemoteTranslationException>(
            async () => await translator.TranslateAsync(
                new TranslationRequest("Hello world.", "en", "vi"),
                TestContext.Current.CancellationToken));
        Assert.Equal(RemoteTranslationErrorKind.InvalidConfiguration, ex.ErrorKind);
        Assert.DoesNotContain(SecretCanary, ex.ToString(), StringComparison.Ordinal);

        RemoteConnectionTestResult probe = await translator.TestConnectionAsync(TestContext.Current.CancellationToken);
        Assert.False(probe.IsSuccess);
        Assert.Equal(RemoteTranslationErrorKind.InvalidConfiguration, probe.ErrorKind);
        Assert.DoesNotContain(SecretCanary, probe.Message, StringComparison.Ordinal);

        Assert.Equal(0, server.RequestCount);
    }

    [Fact]
    public async Task TranslateAsync_sends_non_ascii_transcript_as_raw_utf8()
    {
        const string source = "Chào các bạn thân mến";
        await using var server = new LoopbackTestServer((_, _) =>
            Task.FromResult(OkCompletion("Hello, dear friends.")));

        using var translator = new OpenAiCompatibleTranslator(
            new OpenAiCompatibleTranslatorOptions(server.BaseUrl, "test-model"));

        await translator.TranslateAsync(
            new TranslationRequest(source, "vi", "en"),
            TestContext.Current.CancellationToken);

        RecordedHttpRequest recorded = Assert.Single(server.Requests);
        Assert.Contains(source, recorded.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Hostile_server_responses_never_escape_as_untyped_exceptions()
    {
        var secretStore = new InMemorySecretStore();
        secretStore.Set(SecretNames.TranslationApiKey, new Secret(SecretCanary));

        foreach ((string name, byte[] rawResponse) in HostileResponses())
        {
            await using var server = new LoopbackTestServer(async (_, stream, ct) =>
            {
                await stream.WriteAsync(rawResponse, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
                return null;
            });

            var time = new FakeTimeProvider();
            using var translator = new OpenAiCompatibleTranslator(
                new OpenAiCompatibleTranslatorOptions(server.BaseUrl, "test-model", maxRetries: 0),
                secretStore,
                time);

            using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            Exception? translateError = null;
            try
            {
                await translator
                    .TranslateAsync(new TranslationRequest(TranscriptCanary, "en", "vi"), TestContext.Current.CancellationToken)
                    .AsTask()
                    .WaitAsync(safety.Token);
            }
            catch (Exception ex)
            {
                translateError = ex;
            }

            Assert.True(
                translateError is null or RemoteTranslationException,
                $"Case '{name}': TranslateAsync leaked {translateError?.GetType().FullName}.");
            if (translateError is not null)
            {
                Assert.DoesNotContain(SecretCanary, translateError.ToString(), StringComparison.Ordinal);
                Assert.DoesNotContain(TranscriptCanary, translateError.ToString(), StringComparison.Ordinal);
            }

            RemoteConnectionTestResult probe;
            try
            {
                probe = await translator
                    .TestConnectionAsync(TestContext.Current.CancellationToken)
                    .WaitAsync(safety.Token);
            }
            catch (Exception ex)
            {
                Assert.Fail($"Case '{name}': TestConnectionAsync leaked {ex.GetType().FullName}.");
                throw;
            }

            Assert.DoesNotContain(SecretCanary, probe.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(TranscriptCanary, probe.Message, StringComparison.Ordinal);
        }
    }

    private static IEnumerable<(string Name, byte[] RawResponse)> HostileResponses()
    {
        static byte[] Http(string head, byte[] body) => [.. Encoding.ASCII.GetBytes(head), .. body];

        static byte[] Ok(string contentType, byte[] body) => Http(
            $"HTTP/1.1 200 OK\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n",
            body);

        static byte[] Json(string json) => Ok("application/json", Encoding.UTF8.GetBytes(json));

        yield return ("lone high surrogate", Json("""{"choices":[{"message":{"content":"\ud800"}}]}"""));
        yield return ("lone low surrogate", Json("""{"choices":[{"message":{"content":"\udc00"}}]}"""));
        yield return ("reversed surrogate pair", Json("""{"choices":[{"message":{"content":"\udc00\ud800"}}]}"""));
        yield return ("control characters", Json("""{"choices":[{"message":{"content":"\u0000\u0001\u001b[31m"}}]}"""));
        yield return ("invalid utf-8 in string", Ok("application/json", [.. "{\"choices\":[{\"message\":{\"content\":\""u8, 0xC3, 0x28, 0xFF, .. "\"}}]}"u8]));
        yield return ("deep nesting", Json("{\"choices\":" + new string('[', 500) + new string(']', 500) + "}"));
        yield return ("huge number", Json("""{"choices":[{"message":{"content":"x"}}],"n":1e999999999}"""));
        yield return ("html content type", Ok("text/html", "<html><body>gateway error</body></html>"u8.ToArray()));
        yield return ("gzip claimed, garbage body", Http(
            "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Encoding: gzip\r\nContent-Length: 6\r\nConnection: close\r\n\r\n",
            [0x1F, 0x8B, 0x08, 0x00, 0xFF, 0xFF]));
        yield return ("empty 200", Ok("application/json", []));
        yield return ("bom only", Ok("application/json", [0xEF, 0xBB, 0xBF]));
        yield return ("204 no content", Http("HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n", []));
        yield return ("truncated body", Http(
            "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 500\r\nConnection: close\r\n\r\n",
            "{\"choices\":["u8.ToArray()));
        yield return ("bad chunk size", Http(
            "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n",
            "ZZZ\r\n{}\r\n0\r\n\r\n"u8.ToArray()));
        yield return ("not http", "NOT-HTTP AT ALL\r\n\r\n"u8.ToArray());
        yield return ("bad content-length", Http("HTTP/1.1 200 OK\r\nContent-Length: abc\r\nConnection: close\r\n\r\n", "{}"u8.ToArray()));
        yield return ("unknown status", Http("HTTP/1.1 999 Weird\r\nContent-Length: 2\r\nConnection: close\r\n\r\n", "{}"u8.ToArray()));
        yield return ("hostile retry-after", Http(
            "HTTP/1.1 429 Too Many Requests\r\nRetry-After: -99999999999999999999\r\nContent-Length: 0\r\nConnection: close\r\n\r\n",
            []));
        yield return ("redirect without location", Http("HTTP/1.1 307 Temporary Redirect\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", []));
        yield return ("oversized body", Json("{\"choices\":[{\"message\":{\"content\":\"" + new string('a', 300_000) + "\"}}]}"));

        // Fixed seed so every run exercises the same random inputs.
        var random = new Random(20_261_205);
        for (int i = 0; i < 8; i++)
        {
            byte[] blob = new byte[random.Next(1, 512)];
            random.NextBytes(blob);
            yield return ($"random raw response #{i}", blob);
            yield return ($"random 200 body #{i}", Ok("application/json", blob));
        }
    }

    private sealed class HangingAddressResolver(TaskCompletionSource entered) : IEndpointAddressResolver
    {
        public async ValueTask<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken = default)
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return [];
        }
    }

    private sealed class ThrowingSecretStore : ISecretStore
    {
        public bool TryGet(string name, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Secret? secret) =>
            throw new CryptographicException($"Encrypted blob for {SecretCanary} could not be decrypted.");

        public void Set(string name, Secret secret) => throw new NotSupportedException();

        public bool Remove(string name) => throw new NotSupportedException();

        public bool Contains(string name) => throw new NotSupportedException();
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
