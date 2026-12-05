using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using SubFloat.Core.Settings;
using SubFloat.Core.Translation.Primitives;

namespace SubFloat.Engines.Translation.Remote;

/// <summary>
/// <see cref="ITranslator"/> adapter for any OpenAI-compatible <c>/chat/completions</c> endpoint.
/// Enforces transport policy (HTTPS or loopback/private HTTP on resolved addresses), refuses redirects,
/// reads API keys lazily from <see cref="ISecretStore"/> as a Bearer header only, bounds response size (64 KiB default),
/// enforces an 8-second per-attempt timeout via <see cref="TimeProvider"/>, and performs up to 2 jittered retries
/// on HTTP 429/5xx (honouring capped <c>Retry-After</c>).
/// </summary>
public sealed class OpenAiCompatibleTranslator : ITranslator, IDisposable
{
    private const string ProbeSystemMessage = "Reply with OK.";
    private const string ProbeUserMessage = "ping";

    private static readonly MediaTypeHeaderValue JsonUtf8MediaType = new("application/json", "utf-8");

    private readonly HttpClient _httpClient;
    private readonly OpenAiCompatibleTranslatorOptions _options;
    private readonly ISecretStore? _secretStore;
    private readonly TimeProvider _timeProvider;
    private readonly bool _disposeHttpClient;
    private int _disposed;

    public OpenAiCompatibleTranslator(
        HttpClient httpClient,
        OpenAiCompatibleTranslatorOptions options,
        ISecretStore? secretStore = null,
        TimeProvider? timeProvider = null,
        bool disposeHttpClient = false)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(options);

        _httpClient = httpClient;
        _options = options;
        _secretStore = secretStore;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _disposeHttpClient = disposeHttpClient;
        Capabilities = new TranslatorCapabilities(
            TranslatorKind.Remote,
            canAffordPartials: true,
            maxConcurrency: 2);
    }

    public TranslatorCapabilities Capabilities { get; }

    /// <summary>
    /// Creates a hardened <see cref="SocketsHttpHandler"/> for <see cref="OpenAiCompatibleTranslator"/>:
    /// disables automatic redirects, cookies, and automatic decompression, recycles pooled connections every 2 minutes,
    /// and validates resolved IP addresses directly inside <see cref="SocketsHttpHandler.ConnectCallback"/> so plaintext
    /// HTTP connections cannot be redirected to public addresses via DNS rebinding.
    /// </summary>
    public static SocketsHttpHandler CreateHttpHandler(IEndpointAddressResolver? addressResolver = null)
    {
        IEndpointAddressResolver resolver = addressResolver ?? SystemEndpointAddressResolver.Instance;
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = async (context, cancellationToken) =>
            {
                Uri? requestUri = context.InitialRequestMessage?.RequestUri;
                bool isHttps = requestUri is not null
                    && string.Equals(requestUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

                IPAddress[] addresses = await EndpointAddressPolicy
                    .ResolveAndValidateAddressesAsync(
                        context.DnsEndPoint.Host,
                        requirePrivateOrLoopback: !isHttps,
                        resolver,
                        cancellationToken)
                    .ConfigureAwait(false);

                Exception? lastError = null;
                foreach (IPAddress address in addresses)
                {
                    var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                    {
                        NoDelay = true,
                    };

                    try
                    {
                        await socket
                            .ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken)
                            .ConfigureAwait(false);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        socket.Dispose();
                        lastError = ex;
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                }

                throw lastError ?? new SocketException((int)SocketError.HostNotFound);
            },
        };
    }

    public ValueTask<TranslationResult> TranslateAsync(
        TranslationRequest request,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(request);

        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<TranslationResult>(cancellationToken);
        }

        if (IsSameLanguage(request))
        {
            return ValueTask.FromResult(TranslationResult.Skipped("Source and target languages are identical."));
        }

        if (string.IsNullOrWhiteSpace(request.SourceText))
        {
            return ValueTask.FromResult(TranslationResult.FailedValidation("Source text was empty."));
        }

        return TranslateCoreAsync(request, cancellationToken);
    }

    /// <summary>
    /// Verifies endpoint policy, authentication, reachability, and JSON response shape with a minimal chat completion
    /// probe. Returns a typed <see cref="RemoteConnectionTestResult"/> on protocol/network failures and rethrows
    /// <see cref="OperationCanceledException"/> if <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    public async Task<RemoteConnectionTestResult> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        long started = _timeProvider.GetTimestamp();
        try
        {
            await SendChatCompletionsAsync(ProbeSystemMessage, ProbeUserMessage, isProbe: true, cancellationToken)
                .ConfigureAwait(false);
            TimeSpan elapsed = _timeProvider.GetElapsedTime(started);
            EmitLog(
                RemoteTranslatorLogLevel.Information,
                "connection.test.succeeded",
                string.Create(CultureInfo.InvariantCulture, $"Connection test succeeded in {elapsed.TotalMilliseconds:F0} ms."));
            return RemoteConnectionTestResult.Succeeded(elapsed);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (RemoteTranslationException ex)
        {
            TimeSpan elapsed = _timeProvider.GetElapsedTime(started);
            EmitLog(
                RemoteTranslatorLogLevel.Warning,
                "connection.test.failed",
                string.Create(CultureInfo.InvariantCulture, $"Connection test failed ({ex.ErrorKind}) in {elapsed.TotalMilliseconds:F0} ms."));
            return RemoteConnectionTestResult.Failed(ex.ErrorKind, ex.Message, elapsed, ex.StatusCode);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_disposeHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    public override string ToString() =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"OpenAiCompatibleTranslator(Scheme={_options.EndpointUri.Scheme}, Model={_options.Model}, Kind={Capabilities.Kind}, MaxConcurrency={Capabilities.MaxConcurrency})");

    private async ValueTask<TranslationResult> TranslateCoreAsync(
        TranslationRequest request,
        CancellationToken cancellationToken)
    {
        TranslationPrompt prompt = _options.PromptBuilder.Build(request);
        string rawOutput = await SendChatCompletionsAsync(
            prompt.SystemMessage,
            prompt.UserMessage,
            isProbe: false,
            cancellationToken).ConfigureAwait(false);

        SanitizeResult sanitized = _options.OutputSanitizer.Sanitize(
            rawOutput,
            request.SourceText,
            request.SourceLanguage,
            request.TargetLanguage);

        return sanitized.ToTranslationResult();
    }

    private async Task<string> SendChatCompletionsAsync(
        string systemMessage,
        string userMessage,
        bool isProbe,
        CancellationToken cancellationToken)
    {
        AuthenticationHeaderValue? authorization = TryResolveAuthorizationHeader();
        byte[] payloadBytes = OpenAiChatCompletionsCodec.SerializeChatCompletionRequest(
            _options.Model,
            systemMessage,
            userMessage);

        for (int attempt = 0; attempt <= _options.MaxRetries; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            await EndpointAddressPolicy
                .ValidateEndpointAsync(_options.EndpointUri, _options.AddressResolver, cancellationToken)
                .ConfigureAwait(false);

            EmitLog(
                RemoteTranslatorLogLevel.Debug,
                isProbe ? "connection.test.attempt" : "translate.attempt",
                string.Create(CultureInfo.InvariantCulture, $"Sending attempt {attempt + 1}/{_options.MaxRetries + 1} (payloadBytes={payloadBytes.Length}, hasAuth={authorization is not null})."));

            TimeSpan? retryDelay = null;
            using (var timeoutCts = new CancellationTokenSource(_options.RequestTimeout, _timeProvider))
            using (var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token))
            using (HttpRequestMessage httpRequest = CreateHttpRequest(payloadBytes, authorization))
            {
                HttpResponseMessage response;
                try
                {
                    response = await _httpClient
                        .SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, attemptCts.Token)
                        .ConfigureAwait(false);
                }
                catch (RemoteTranslationException ex)
                {
                    EmitLog(RemoteTranslatorLogLevel.Warning, "translate.policy_error", $"Request refused ({ex.ErrorKind}).");
                    throw;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    EmitLog(
                        RemoteTranslatorLogLevel.Warning,
                        "translate.timeout",
                        string.Create(CultureInfo.InvariantCulture, $"Attempt {attempt + 1} timed out after {_options.RequestTimeout.TotalMilliseconds:F0} ms."));
                    throw new RemoteTranslationException(
                        RemoteTranslationErrorKind.Timeout,
                        "The translation request timed out.");
                }
                catch (HttpRequestException ex)
                {
                    if (FindRemoteTranslationException(ex) is { } policyEx)
                    {
                        EmitLog(RemoteTranslatorLogLevel.Warning, "translate.policy_error", $"Request refused ({policyEx.ErrorKind}).");
                        throw policyEx;
                    }

                    EmitLog(RemoteTranslatorLogLevel.Warning, "translate.network_error", "Network error while contacting translation endpoint.");
                    throw new RemoteTranslationException(
                        RemoteTranslationErrorKind.NetworkError,
                        "Could not reach the translation endpoint.");
                }

                using (response)
                {
                    HttpStatusCode statusCode = response.StatusCode;
                    int numericStatus = (int)statusCode;

                    if (numericStatus is >= 300 and <= 399 || WasRedirectedAcrossOrigins(response))
                    {
                        EmitLog(
                            RemoteTranslatorLogLevel.Warning,
                            "translate.redirect_refused",
                            string.Create(CultureInfo.InvariantCulture, $"Refused redirect response (HTTP {numericStatus})."));
                        throw new RemoteTranslationException(
                            RemoteTranslationErrorKind.RedirectRefused,
                            "Redirects from the translation endpoint are not allowed.",
                            statusCode);
                    }

                    if (statusCode == HttpStatusCode.Unauthorized)
                    {
                        EmitLog(RemoteTranslatorLogLevel.Warning, "translate.key_rejected", "Endpoint rejected API key (HTTP 401).");
                        throw new RemoteTranslationException(
                            RemoteTranslationErrorKind.KeyRejected,
                            "API key was rejected by the translation endpoint.",
                            statusCode);
                    }

                    if (numericStatus == 429 || numericStatus is >= 500 and <= 599)
                    {
                        if (attempt < _options.MaxRetries)
                        {
                            retryDelay = ComputeRetryDelay(attempt, response.Headers.RetryAfter);
                            EmitLog(
                                RemoteTranslatorLogLevel.Warning,
                                "translate.retry_scheduled",
                                string.Create(CultureInfo.InvariantCulture, $"HTTP {numericStatus} on attempt {attempt + 1}; retrying in {retryDelay.Value.TotalMilliseconds:F0} ms."));
                        }
                        else
                        {
                            RemoteTranslationErrorKind errorKind = statusCode == HttpStatusCode.TooManyRequests
                                ? RemoteTranslationErrorKind.RateLimited
                                : RemoteTranslationErrorKind.ServerError;
                            string message = errorKind == RemoteTranslationErrorKind.RateLimited
                                ? "The translation endpoint rate-limited the request."
                                : "The translation endpoint returned a server error.";
                            EmitLog(
                                RemoteTranslatorLogLevel.Error,
                                "translate.failed",
                                string.Create(CultureInfo.InvariantCulture, $"Retries exhausted after HTTP {numericStatus} ({errorKind})."));
                            throw new RemoteTranslationException(errorKind, message, statusCode);
                        }
                    }
                    else if (!response.IsSuccessStatusCode)
                    {
                        EmitLog(
                            RemoteTranslatorLogLevel.Warning,
                            "translate.client_error",
                            string.Create(CultureInfo.InvariantCulture, $"Endpoint returned non-retryable HTTP {numericStatus}."));
                        throw new RemoteTranslationException(
                            RemoteTranslationErrorKind.ClientError,
                            "The translation endpoint rejected the request.",
                            statusCode);
                    }
                    else
                    {
                        try
                        {
                            (string content, int responseBytes) = await OpenAiChatCompletionsCodec
                                .ReadAssistantContentAsync(response.Content, _options.MaxResponseBytes, attemptCts.Token)
                                .ConfigureAwait(false);
                            EmitLog(
                                RemoteTranslatorLogLevel.Debug,
                                "translate.succeeded",
                                string.Create(CultureInfo.InvariantCulture, $"Received valid response ({responseBytes} bytes) on attempt {attempt + 1}."));
                            return content;
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (OperationCanceledException)
                        {
                            EmitLog(
                                RemoteTranslatorLogLevel.Warning,
                                "translate.timeout",
                                string.Create(CultureInfo.InvariantCulture, $"Response body timed out after {_options.RequestTimeout.TotalMilliseconds:F0} ms."));
                            throw new RemoteTranslationException(
                                RemoteTranslationErrorKind.Timeout,
                                "The translation request timed out while reading the response.");
                        }
                        catch (RemoteTranslationException ex)
                        {
                            EmitLog(RemoteTranslatorLogLevel.Warning, "translate.response_invalid", $"Response rejected ({ex.ErrorKind}).");
                            throw;
                        }
                        catch (IOException)
                        {
                            EmitLog(RemoteTranslatorLogLevel.Warning, "translate.network_error", "Connection closed while reading translation response.");
                            throw new RemoteTranslationException(
                                RemoteTranslationErrorKind.NetworkError,
                                "Connection failed while reading the translation response.");
                        }
                    }
                }
            }

            if (retryDelay is { } delay && delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, _timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new RemoteTranslationException(
            RemoteTranslationErrorKind.ServerError,
            "The translation request failed after retries.");
    }

    private HttpRequestMessage CreateHttpRequest(
        ReadOnlyMemory<byte> payload,
        AuthenticationHeaderValue? authorization)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, _options.EndpointUri)
        {
            Content = new ReadOnlyMemoryContent(payload),
        };
        request.Content.Headers.ContentType = JsonUtf8MediaType;
        if (authorization is not null)
        {
            request.Headers.Authorization = authorization;
        }

        return request;
    }

    private AuthenticationHeaderValue? TryResolveAuthorizationHeader()
    {
        if (_secretStore is null || !_secretStore.TryGet(_options.SecretName, out Secret? secret))
        {
            return null;
        }

        string token = secret.Reveal();
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        for (int i = 0; i < token.Length; i++)
        {
            char c = token[i];
            if (c <= 0x20 || c >= 0x7F)
            {
                throw new RemoteTranslationException(
                    RemoteTranslationErrorKind.InvalidConfiguration,
                    "Stored API key contains characters that cannot be sent in a Bearer authorization header.");
            }
        }

        return new AuthenticationHeaderValue("Bearer", token);
    }

    private TimeSpan ComputeRetryDelay(int attempt, RetryConditionHeaderValue? retryAfter)
    {
        TimeSpan cap = _options.MaxRetryAfterDelay;

        if (retryAfter is not null)
        {
            TimeSpan? serverDelay = null;
            if (retryAfter.Delta is { } delta)
            {
                serverDelay = delta;
            }
            else if (retryAfter.Date is { } date)
            {
                serverDelay = date - _timeProvider.GetUtcNow();
            }

            if (serverDelay is { } positive && positive > TimeSpan.Zero)
            {
                return positive > cap ? cap : positive;
            }
        }

        double jitter = _options.JitterSample is { } sample ? sample() : Random.Shared.NextDouble();
        if (double.IsNaN(jitter) || double.IsInfinity(jitter))
        {
            jitter = 0.0;
        }
        else
        {
            jitter = Math.Clamp(jitter, 0.0, 1.0);
        }

        long multiplier = 1L << Math.Min(attempt, 10);
        double baseTicks = (double)_options.BaseRetryDelay.Ticks * multiplier;
        double jitteredTicks = baseTicks * (1.0 + jitter);
        long boundedTicks = jitteredTicks >= cap.Ticks ? cap.Ticks : (long)Math.Round(jitteredTicks);
        return TimeSpan.FromTicks(Math.Max(0, boundedTicks));
    }

    private bool WasRedirectedAcrossOrigins(HttpResponseMessage response)
    {
        Uri? finalUri = response.RequestMessage?.RequestUri;
        if (finalUri is null)
        {
            return false;
        }

        return Uri.Compare(
            finalUri,
            _options.EndpointUri,
            UriComponents.SchemeAndServer,
            UriFormat.Unescaped,
            StringComparison.OrdinalIgnoreCase) != 0;
    }

    private void EmitLog(RemoteTranslatorLogLevel level, string eventName, string message)
    {
        Action<RemoteTranslatorLogEntry>? log = _options.Log;
        if (log is null)
        {
            return;
        }

        try
        {
            log(new RemoteTranslatorLogEntry(level, eventName, message));
        }
        catch (Exception)
        {
            // Logging failures must never break translation calls.
        }
    }

    private static RemoteTranslationException? FindRemoteTranslationException(Exception? exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is RemoteTranslationException remoteEx)
            {
                return remoteEx;
            }
        }

        return null;
    }

    private static bool IsSameLanguage(TranslationRequest request)
    {
        string source = request.SourceLanguage.Trim();
        string target = request.TargetLanguage.Trim();
        return !string.Equals(source, "auto", StringComparison.OrdinalIgnoreCase)
            && string.Equals(source, target, StringComparison.OrdinalIgnoreCase);
    }
}
