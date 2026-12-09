using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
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
/// <remarks>
/// <para>
/// The translator always builds and owns its transport (<see cref="CreateHttpHandler"/>); callers cannot supply an
/// <see cref="HttpClient"/> or handler. This is deliberate: a caller transport that follows redirects would re-send the
/// transcript to another host (307/308 re-POST the body) before the redirect could be refused, and a transport that
/// resolves DNS itself would reopen the rebinding window between the address check and the connect.
/// </para>
/// <para>
/// Timeouts are per attempt. Worst case for <see cref="TranslateAsync"/> with defaults is 3 attempts x 8 s plus
/// at most 2 backoffs (each capped at 5 s), about 34 s; an overall per-request deadline is a candidate follow-up.
/// <see cref="TestConnectionAsync"/> makes a single attempt (at most 8 s).
/// </para>
/// </remarks>
public sealed class OpenAiCompatibleTranslator : IStreamingTranslator, IDisposable
{
    private const string ProbeSystemMessage = "Reply with OK.";
    private const string ProbeUserMessage = "ping";

    private static readonly MediaTypeHeaderValue JsonUtf8MediaType = new("application/json", "utf-8");

    private readonly HttpClient _httpClient;
    private readonly CancellationTokenSource _disposeCts;
    private readonly OpenAiCompatibleTranslatorOptions _options;
    private readonly ISecretStore? _secretStore;
    private readonly TimeProvider _timeProvider;
    private int _activeRegion;
    private int _notifiedRegion;
    private string _activeModel;
    private int _disposed;

    /// <summary>
    /// Creates a translator with its own hardened transport (see <see cref="CreateHttpHandler"/>). Dispose the
    /// translator to release pooled connections.
    /// </summary>
    public OpenAiCompatibleTranslator(
        OpenAiCompatibleTranslatorOptions options,
        ISecretStore? secretStore = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        _options = options;
        _secretStore = secretStore;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _activeRegion = (int)options.InitialRegion;
        _notifiedRegion = (int)options.ResolvedRegion;
        _activeModel = options.Model;

        // HttpClient.Timeout stays infinite: the per-attempt timeout runs on the injected TimeProvider instead,
        // which keeps tests on fake time and avoids a second real-clock timer per request.
        _httpClient = new HttpClient(CreateHttpHandler(options), disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _disposeCts = new CancellationTokenSource();
        Capabilities = new TranslatorCapabilities(
            TranslatorKind.Remote,
            canAffordPartials: true,
            maxConcurrency: options.MaxConcurrency);
    }

    public TranslatorCapabilities Capabilities { get; }

    /// <summary>Currently active MiniMax region for this translator instance.</summary>
    public MiniMaxRegion ActiveRegion => (MiniMaxRegion)Volatile.Read(ref _activeRegion);

    /// <summary>Currently active model ID for this translator instance (updates if model fallback succeeds).</summary>
    public string ActiveModel => Volatile.Read(ref _activeModel);

    /// <summary>
    /// Creates the hardened <see cref="SocketsHttpHandler"/> the translator owns: no automatic redirects, no cookies,
    /// no automatic decompression, pooled connections recycled every 2 minutes, connect attempts bounded by the request
    /// timeout, and no proxy for plaintext endpoints (so the policy is judged on the endpoint itself and the key never
    /// crosses a proxy in plaintext). Every new connection resolves the host exactly once inside
    /// <see cref="SocketsHttpHandler.ConnectCallback"/>, validates the addresses against the policy, and connects to
    /// the checked <see cref="IPAddress"/>, so DNS rebinding cannot redirect a plaintext connection to a public address.
    /// Internal on purpose: production code cannot pair the translator with any other transport.
    /// </summary>
    internal static SocketsHttpHandler CreateHttpHandler(
        OpenAiCompatibleTranslatorOptions options,
        Func<AddressFamily, Socket>? socketFactory = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        IEndpointAddressResolver resolver = options.AddressResolver;
        Func<AddressFamily, Socket> createSocket = socketFactory ?? CreateTcpSocket;
        bool isHttpsEndpoint = string.Equals(options.EndpointUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && (!options.SupportsRegionFallback
                || (string.Equals(options.InternationalEndpointUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(options.ChinaEndpointUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)));

        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = isHttpsEndpoint,
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = options.RequestTimeout,
            ConnectCallback = async (context, cancellationToken) =>
            {
                IPAddress[] addresses = await EndpointAddressPolicy
                    .ResolveAndValidateAddressesAsync(
                        context.DnsEndPoint.Host,
                        requirePrivateOrLoopback: !isHttpsEndpoint,
                        resolver,
                        cancellationToken)
                    .ConfigureAwait(false);

                Exception? lastError = null;
                foreach (IPAddress address in addresses)
                {
                    Socket? socket = null;
                    try
                    {
                        socket = createSocket(address.AddressFamily);
                        socket.NoDelay = true;
                        await socket
                            .ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken)
                            .ConfigureAwait(false);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        socket?.Dispose();
                        lastError = ex;
                    }
                    catch
                    {
                        socket?.Dispose();
                        throw;
                    }
                }

                throw lastError ?? new SocketException((int)SocketError.HostNotFound);
            },
        };
    }

    private static Socket CreateTcpSocket(AddressFamily addressFamily) =>
        new(addressFamily, SocketType.Stream, ProtocolType.Tcp);

    public ValueTask<TranslationResult> TranslateAsync(
        TranslationRequest request,
        CancellationToken cancellationToken = default) =>
        TranslateStreamingAsync(request, onDelta: null, cancellationToken);

    public ValueTask<TranslationResult> TranslateStreamingAsync(
        TranslationRequest request,
        Action<TranslationStreamChunk>? onDelta,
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

        return TranslateCoreAsync(request, stream: _options.EnableStreaming, onDelta, cancellationToken);
    }

    /// <summary>
    /// Verifies endpoint policy, authentication, reachability, and JSON response shape with a minimal chat completion
    /// probe. For MiniMax with <see cref="MiniMaxRegion.Auto"/>, probes both International and China endpoints and
    /// reports the winning <see cref="RemoteConnectionTestResult.ResolvedRegion"/>. Returns a typed
    /// <see cref="RemoteConnectionTestResult"/> on protocol/network failures and rethrows
    /// <see cref="OperationCanceledException"/> if <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    public async Task<RemoteConnectionTestResult> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        long started = _timeProvider.GetTimestamp();
        if (_options.SupportsRegionFallback)
        {
            return await ProbeBothMiniMaxRegionsAsync(started, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            MiniMaxRegion targetRegion = ActiveRegion;
            // A UI probe makes exactly one attempt: retries would stretch a failing probe to ~34 s.
            (ChatCompletionPayload _, string resolvedModel) = await SendWithModelFallbackAsync(
                targetRegion,
                ProbeSystemMessage,
                ProbeUserMessage,
                isProbe: true,
                stream: false,
                onDelta: null,
                maxRetries: 0,
                cancellationToken).ConfigureAwait(false);
            TimeSpan elapsed = _timeProvider.GetElapsedTime(started);
            MiniMaxRegion concreteRegion = _options.HasConcreteMiniMaxRegion ? targetRegion : MiniMaxRegion.Auto;
            EmitLog(
                RemoteTranslatorLogLevel.Information,
                "connection.test.succeeded",
                string.Create(CultureInfo.InvariantCulture, $"Connection test succeeded in {elapsed.TotalMilliseconds:F0} ms (region={concreteRegion})."));
            return RemoteConnectionTestResult.Succeeded(elapsed, concreteRegion, resolvedModel);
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

    private readonly record struct RegionProbeOutcome(
        MiniMaxRegion Region,
        bool IsSuccess,
        string? Model,
        RemoteTranslationException? Error);

    private async Task<RemoteConnectionTestResult> ProbeBothMiniMaxRegionsAsync(
        long startedTimestamp,
        CancellationToken cancellationToken)
    {
        MiniMaxRegion primaryRegion = ActiveRegion is MiniMaxRegion.International or MiniMaxRegion.China
            ? ActiveRegion
            : MiniMaxRegion.International;
        MiniMaxRegion secondaryRegion = RemoteTranslationPresets.GetAlternateMiniMaxRegion(primaryRegion);

        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<RegionProbeOutcome> primaryTask = ProbeSingleRegionAsync(primaryRegion, probeCts.Token);
        Task<RegionProbeOutcome> secondaryTask = ProbeSingleRegionAsync(secondaryRegion, probeCts.Token);

        Task<RegionProbeOutcome> firstCompleted = await Task.WhenAny(primaryTask, secondaryTask).ConfigureAwait(false);
        Task<RegionProbeOutcome> remainingTask = ReferenceEquals(firstCompleted, primaryTask) ? secondaryTask : primaryTask;

        RegionProbeOutcome firstOutcome;
        try
        {
            firstOutcome = await firstCompleted.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await probeCts.CancelAsync().ConfigureAwait(false);
            await DrainProbeTaskAsync(remainingTask).ConfigureAwait(false);
            throw;
        }
        catch (ObjectDisposedException)
        {
            await probeCts.CancelAsync().ConfigureAwait(false);
            await DrainProbeTaskAsync(remainingTask).ConfigureAwait(false);
            throw;
        }

        if (firstOutcome.IsSuccess)
        {
            await probeCts.CancelAsync().ConfigureAwait(false);
            await DrainProbeTaskAsync(remainingTask).ConfigureAwait(false);
            return CompleteMiniMaxProbeSuccess(firstOutcome.Region, firstOutcome.Model, startedTimestamp);
        }

        RegionProbeOutcome secondOutcome;
        try
        {
            secondOutcome = await remainingTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }

        if (secondOutcome.IsSuccess)
        {
            return CompleteMiniMaxProbeSuccess(secondOutcome.Region, secondOutcome.Model, startedTimestamp);
        }

        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        RemoteTranslationException? intlError = firstOutcome.Region == MiniMaxRegion.International
            ? firstOutcome.Error
            : secondOutcome.Error;
        RemoteTranslationException? chinaError = firstOutcome.Region == MiniMaxRegion.China
            ? firstOutcome.Error
            : secondOutcome.Error;
        RemoteTranslationException combined = SelectCombinedMiniMaxProbeError(intlError, chinaError);
        TimeSpan elapsed = _timeProvider.GetElapsedTime(startedTimestamp);
        EmitLog(
            RemoteTranslatorLogLevel.Warning,
            "connection.test.failed",
            string.Create(CultureInfo.InvariantCulture, $"MiniMax Auto probe failed ({combined.ErrorKind}, intl={intlError?.ErrorKind}, china={chinaError?.ErrorKind}) in {elapsed.TotalMilliseconds:F0} ms."));
        return RemoteConnectionTestResult.Failed(
            combined.ErrorKind,
            combined.Message,
            elapsed,
            combined.StatusCode,
            internationalErrorKind: intlError?.ErrorKind,
            chinaErrorKind: chinaError?.ErrorKind);
    }

    private RemoteConnectionTestResult CompleteMiniMaxProbeSuccess(
        MiniMaxRegion resolvedRegion,
        string? resolvedModel,
        long startedTimestamp)
    {
        RecordResolvedRegion(resolvedRegion);
        TimeSpan elapsed = _timeProvider.GetElapsedTime(startedTimestamp);
        EmitLog(
            RemoteTranslatorLogLevel.Information,
            "connection.test.succeeded",
            string.Create(CultureInfo.InvariantCulture, $"MiniMax Auto probe succeeded on {resolvedRegion} in {elapsed.TotalMilliseconds:F0} ms."));
        return RemoteConnectionTestResult.Succeeded(elapsed, resolvedRegion, resolvedModel);
    }

    private async Task<RegionProbeOutcome> ProbeSingleRegionAsync(
        MiniMaxRegion region,
        CancellationToken cancellationToken)
    {
        try
        {
            (ChatCompletionPayload _, string resolvedModel) = await SendWithModelFallbackAsync(
                region,
                ProbeSystemMessage,
                ProbeUserMessage,
                isProbe: true,
                stream: false,
                onDelta: null,
                maxRetries: 0,
                cancellationToken).ConfigureAwait(false);
            return new RegionProbeOutcome(region, IsSuccess: true, resolvedModel, Error: null);
        }
        catch (RemoteTranslationException ex)
        {
            return new RegionProbeOutcome(region, IsSuccess: false, Model: null, Error: ex);
        }
    }

    private static async Task DrainProbeTaskAsync(Task<RegionProbeOutcome> task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Expected when the losing probe is cancelled as soon as the winning region answers.
        }
    }

    private static RemoteTranslationException SelectCombinedMiniMaxProbeError(
        RemoteTranslationException? intl,
        RemoteTranslationException? china)
    {
        if (intl is null && china is null)
        {
            return new RemoteTranslationException(
                RemoteTranslationErrorKind.NetworkError,
                "Could not reach MiniMax International or China endpoints.");
        }

        if (intl is null)
        {
            return china!;
        }

        if (china is null)
        {
            return intl;
        }

        // If either host recognized the key and returned a specific non-auth account/model/rate status,
        // surface that actionable status instead of claiming the key is invalid.
        if (intl.ErrorKind == RemoteTranslationErrorKind.InsufficientBalance)
        {
            return intl;
        }

        if (china.ErrorKind == RemoteTranslationErrorKind.InsufficientBalance)
        {
            return china;
        }

        if (intl.ErrorKind == RemoteTranslationErrorKind.RateLimited)
        {
            return intl;
        }

        if (china.ErrorKind == RemoteTranslationErrorKind.RateLimited)
        {
            return china;
        }

        if (intl.ErrorKind == RemoteTranslationErrorKind.ModelNotFound)
        {
            return intl;
        }

        if (china.ErrorKind == RemoteTranslationErrorKind.ModelNotFound)
        {
            return china;
        }

        bool intlAuth = intl.ErrorKind is RemoteTranslationErrorKind.KeyRejected or RemoteTranslationErrorKind.AccessDenied;
        bool chinaAuth = china.ErrorKind is RemoteTranslationErrorKind.KeyRejected or RemoteTranslationErrorKind.AccessDenied;
        if (intlAuth && chinaAuth)
        {
            return new RemoteTranslationException(
                RemoteTranslationErrorKind.KeyRejected,
                "API key was rejected by both MiniMax International and China endpoints.",
                intl.StatusCode ?? china.StatusCode);
        }

        // Mixed outcome (e.g., International rejected key, China timed out or was unreachable):
        // never claim both hosts rejected the key; report the transport/timeout error while preserving both kinds.
        if (intlAuth && china.ErrorKind is RemoteTranslationErrorKind.Timeout or RemoteTranslationErrorKind.NetworkError)
        {
            return china;
        }

        if (chinaAuth && intl.ErrorKind is RemoteTranslationErrorKind.Timeout or RemoteTranslationErrorKind.NetworkError)
        {
            return intl;
        }

        return ErrorPriority(intl.ErrorKind) >= ErrorPriority(china.ErrorKind) ? intl : china;
    }

    private static int ErrorPriority(RemoteTranslationErrorKind kind) => kind switch
    {
        RemoteTranslationErrorKind.InsufficientBalance => 8,
        RemoteTranslationErrorKind.RateLimited => 7,
        RemoteTranslationErrorKind.ModelNotFound => 6,
        RemoteTranslationErrorKind.Timeout => 5,
        RemoteTranslationErrorKind.NetworkError => 4,
        RemoteTranslationErrorKind.KeyRejected => 3,
        RemoteTranslationErrorKind.AccessDenied => 2,
        RemoteTranslationErrorKind.InvalidConfiguration => 1,
        _ => 0,
    };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // Cancels in-flight requests and retry backoffs; they surface as ObjectDisposedException (see ThrowIfDisposed).
        try
        {
            _disposeCts.Cancel();
        }
        finally
        {
            try
            {
                _httpClient.Dispose();
            }
            finally
            {
                _disposeCts.Dispose();
            }
        }
    }

    public override string ToString() =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"OpenAiCompatibleTranslator(Scheme={_options.EndpointUri.Scheme}, Model={_options.Model}, Kind={Capabilities.Kind}, MaxConcurrency={Capabilities.MaxConcurrency})");

    private async ValueTask<TranslationResult> TranslateCoreAsync(
        TranslationRequest request,
        bool stream,
        Action<TranslationStreamChunk>? onDelta,
        CancellationToken cancellationToken)
    {
        TranslationPrompt prompt = _options.PromptBuilder.Build(request);
        MiniMaxRegion currentRegion = ActiveRegion;
        ChatCompletionPayload payload;

        try
        {
            (payload, _) = await SendWithModelFallbackAsync(
                currentRegion,
                prompt.SystemMessage,
                prompt.UserMessage,
                isProbe: false,
                stream,
                onDelta,
                _options.MaxRetries,
                cancellationToken).ConfigureAwait(false);
            if (_options.SupportsRegionFallback)
            {
                RecordResolvedRegion(currentRegion);
            }
        }
        catch (RemoteTranslationException ex) when (_options.SupportsRegionFallback
            && ex.ErrorKind is RemoteTranslationErrorKind.KeyRejected or RemoteTranslationErrorKind.AccessDenied)
        {
            // Strictly bounded: on auth failure in Auto mode, send AT MOST ONE HTTP POST to the alternate
            // MiniMax host for this caption (zero retries and zero model-fallback fan-out on the alternate leg).
            MiniMaxRegion alternateRegion = RemoteTranslationPresets.GetAlternateMiniMaxRegion(currentRegion);
            EmitLog(
                RemoteTranslatorLogLevel.Information,
                "minimax.region_fallback",
                $"Authentication rejected on {currentRegion}; trying alternate MiniMax region {alternateRegion} once.");

            (payload, _) = await SendWithModelFallbackAsync(
                alternateRegion,
                prompt.SystemMessage,
                prompt.UserMessage,
                isProbe: false,
                stream,
                onDelta,
                maxRetries: 0,
                cancellationToken,
                allowModelFallback: false).ConfigureAwait(false);
            RecordResolvedRegion(alternateRegion);
        }

        if (string.Equals(payload.FinishReason, "length", StringComparison.OrdinalIgnoreCase))
        {
            EmitLog(
                RemoteTranslatorLogLevel.Warning,
                "translate.truncated",
                "Endpoint stopped with finish_reason=length; rejecting truncated output.");
            return TranslationResult.FailedValidation("Translator output was truncated (finish_reason=length).");
        }

        SanitizeResult sanitized = _options.OutputSanitizer.Sanitize(
            payload.Content,
            request.SourceText,
            request.SourceLanguage,
            request.TargetLanguage);

        if (!stream && onDelta is not null && sanitized.IsValid)
        {
            onDelta(new TranslationStreamChunk(sanitized.Text!, sanitized.Text!, IsCompleted: true));
        }

        return sanitized.ToTranslationResult();
    }

    private async Task<(ChatCompletionPayload Payload, string ModelUsed)> SendWithModelFallbackAsync(
        MiniMaxRegion region,
        string systemMessage,
        string userMessage,
        bool isProbe,
        bool stream,
        Action<TranslationStreamChunk>? onDelta,
        int maxRetries,
        CancellationToken cancellationToken,
        bool allowModelFallback = true)
    {
        Uri targetUri = GetEndpointUri(region);
        string initialModel = Volatile.Read(ref _activeModel);

        try
        {
            ChatCompletionPayload payload = await SendChatCompletionsAsync(
                targetUri,
                initialModel,
                systemMessage,
                userMessage,
                isProbe,
                stream,
                onDelta,
                maxRetries,
                cancellationToken).ConfigureAwait(false);
            return (payload, initialModel);
        }
        catch (RemoteTranslationException ex) when (allowModelFallback && _options.IsMiniMaxProfile && ex.ErrorKind == RemoteTranslationErrorKind.ModelNotFound)
        {
            IReadOnlyList<string> fallbacks = RemoteTranslationPresets.GetMiniMaxModelFallbacks(initialModel);
            RemoteTranslationException lastError = ex;
            for (int i = 0; i < fallbacks.Count; i++)
            {
                string candidate = fallbacks[i];
                EmitLog(
                    RemoteTranslatorLogLevel.Information,
                    "minimax.model_fallback",
                    $"Model '{initialModel}' was rejected; falling back to '{candidate}'.");
                try
                {
                    ChatCompletionPayload payload = await SendChatCompletionsAsync(
                        targetUri,
                        candidate,
                        systemMessage,
                        userMessage,
                        isProbe,
                        stream,
                        onDelta,
                        isProbe ? 0 : Math.Min(maxRetries, 1),
                        cancellationToken).ConfigureAwait(false);
                    Volatile.Write(ref _activeModel, candidate);
                    return (payload, candidate);
                }
                catch (RemoteTranslationException nextEx) when (nextEx.ErrorKind == RemoteTranslationErrorKind.ModelNotFound)
                {
                    lastError = nextEx;
                }
            }

            ExceptionDispatchInfo.Throw(lastError);
            throw;
        }
    }

    private async Task<ChatCompletionPayload> SendChatCompletionsAsync(
        Uri targetUri,
        string model,
        string systemMessage,
        string userMessage,
        bool isProbe,
        bool stream,
        Action<TranslationStreamChunk>? onDelta,
        int maxRetries,
        CancellationToken cancellationToken)
    {
        AuthenticationHeaderValue? authorization = TryResolveAuthorizationHeader();
        int? maxTokens = isProbe && _options.MaxTokens is int configuredMax
            ? Math.Min(configuredMax, _options.IsMiniMaxProfile ? 128 : 32)
            : _options.MaxTokens;
        byte[] payloadBytes = OpenAiChatCompletionsCodec.SerializeChatCompletionRequest(
            model,
            systemMessage,
            userMessage,
            temperature: _options.Temperature,
            stream: stream,
            maxTokens: maxTokens,
            reasoningEffort: _options.ReasoningEffort,
            useMaxCompletionTokens: _options.IsMiniMaxProfile);

        // The endpoint policy is enforced at connect time (ConnectCallback), on the same resolution the socket uses and
        // inside the per-attempt timeout; there is no separate pre-check lookup that could hang or disagree.
        for (int attempt = 0; attempt <= maxRetries; attempt++)
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();

            EmitLog(
                RemoteTranslatorLogLevel.Debug,
                isProbe ? "connection.test.attempt" : "translate.attempt",
                string.Create(CultureInfo.InvariantCulture, $"Sending attempt {attempt + 1}/{maxRetries + 1} (payloadBytes={payloadBytes.Length}, hasAuth={authorization is not null})."));

            TimeSpan? retryDelay = null;
            using (var timeoutCts = new CancellationTokenSource(_options.RequestTimeout, _timeProvider))
            using (CancellationTokenSource attemptCts = CreateLinkedCts(cancellationToken, timeoutCts.Token))
            using (HttpRequestMessage httpRequest = CreateHttpRequest(targetUri, payloadBytes, authorization))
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
                    ThrowIfDisposed();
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
                        ExceptionDispatchInfo.Throw(policyEx);
                    }

                    ThrowIfDisposed();

                    EmitLog(RemoteTranslatorLogLevel.Warning, "translate.network_error", "Network error while contacting translation endpoint.");
                    throw new RemoteTranslationException(
                        RemoteTranslationErrorKind.NetworkError,
                        "Could not reach the translation endpoint.");
                }

                using (response)
                {
                    HttpStatusCode statusCode = response.StatusCode;
                    int numericStatus = (int)statusCode;

                    if (numericStatus is >= 300 and <= 399 || WasRedirectedAcrossOrigins(response, targetUri))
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

                    if (statusCode == HttpStatusCode.Forbidden)
                    {
                        EmitLog(RemoteTranslatorLogLevel.Warning, "translate.access_denied", "Endpoint denied access (HTTP 403).");
                        throw new RemoteTranslationException(
                            RemoteTranslationErrorKind.AccessDenied,
                            "The translation endpoint denied access for this API key or account.",
                            statusCode);
                    }

                    if (numericStatus == 429 || numericStatus is >= 500 and <= 599)
                    {
                        if (attempt < maxRetries)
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
                        RemoteTranslationException? classified;
                        try
                        {
                            classified = await OpenAiChatCompletionsCodec
                                .TryReadAndClassifyErrorAsync(response.Content, statusCode, _options.MaxResponseBytes, attemptCts.Token)
                                .ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (OperationCanceledException)
                        {
                            ThrowIfDisposed();
                            classified = null;
                        }

                        if (classified is not null)
                        {
                            EmitLog(
                                RemoteTranslatorLogLevel.Warning,
                                "translate.client_error",
                                string.Create(CultureInfo.InvariantCulture, $"Endpoint returned HTTP {numericStatus} ({classified.ErrorKind})."));
                            throw classified;
                        }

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
                            ChatCompletionPayload payload = stream
                                ? await OpenAiChatCompletionsCodec
                                    .ReadStreamingAssistantContentAsync(response.Content, _options.MaxResponseBytes, onDelta, attemptCts.Token)
                                    .ConfigureAwait(false)
                                : await OpenAiChatCompletionsCodec
                                    .ReadAssistantPayloadAsync(response.Content, _options.MaxResponseBytes, attemptCts.Token)
                                    .ConfigureAwait(false);
                            EmitLog(
                                RemoteTranslatorLogLevel.Debug,
                                "translate.succeeded",
                                string.Create(CultureInfo.InvariantCulture, $"Received valid response ({payload.ResponseBytes} bytes) on attempt {attempt + 1}."));
                            return payload;
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (OperationCanceledException)
                        {
                            ThrowIfDisposed();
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
                        catch (Exception ex) when (ex is IOException or HttpRequestException)
                        {
                            ThrowIfDisposed();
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
                await DelayForRetryAsync(delay, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new RemoteTranslationException(
            RemoteTranslationErrorKind.ServerError,
            "The translation request failed after retries.");
    }

    private Uri GetEndpointUri(MiniMaxRegion region)
    {
        if (!_options.HasConcreteMiniMaxRegion)
        {
            return _options.EndpointUri;
        }

        return region == MiniMaxRegion.China ? _options.ChinaEndpointUri : _options.InternationalEndpointUri;
    }

    private void RecordResolvedRegion(MiniMaxRegion region)
    {
        if (region is not (MiniMaxRegion.International or MiniMaxRegion.China))
        {
            return;
        }

        int previousActive = Interlocked.Exchange(ref _activeRegion, (int)region);
        if (previousActive != (int)region)
        {
            EmitLog(
                RemoteTranslatorLogLevel.Information,
                "minimax.region_resolved",
                $"Cached active MiniMax region as {region}.");
        }

        int previousNotified = Interlocked.Exchange(ref _notifiedRegion, (int)region);
        if (previousNotified != (int)region && _options.OnRegionResolved is { } callback)
        {
            try
            {
                callback(region);
            }
            catch (Exception)
            {
                // Persistence callback failures must never break translation or probing.
            }
        }
    }

    private static HttpRequestMessage CreateHttpRequest(
        Uri targetUri,
        ReadOnlyMemory<byte> payload,
        AuthenticationHeaderValue? authorization)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, targetUri)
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
        if (_secretStore is null)
        {
            return null;
        }

        string token;
        try
        {
            if (!_secretStore.TryGet(_options.SecretName, out Secret? secret))
            {
                return null;
            }

            token = secret.Reveal();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The store's own message is not forwarded: it is outside this class's no-secret guarantee.
            EmitLog(RemoteTranslatorLogLevel.Error, "translate.secret_unavailable", "Stored API key could not be read.");
            throw new RemoteTranslationException(
                RemoteTranslationErrorKind.InvalidConfiguration,
                "The stored API key could not be read.");
        }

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

    private static bool WasRedirectedAcrossOrigins(HttpResponseMessage response, Uri expectedUri)
    {
        Uri? finalUri = response.RequestMessage?.RequestUri;
        if (finalUri is null)
        {
            return false;
        }

        return Uri.Compare(
            finalUri,
            expectedUri,
            UriComponents.SchemeAndServer,
            UriFormat.Unescaped,
            StringComparison.OrdinalIgnoreCase) != 0;
    }

    private CancellationTokenSource CreateLinkedCts(
        CancellationToken callerToken,
        CancellationToken timeoutToken = default)
    {
        try
        {
            return timeoutToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(callerToken, timeoutToken, _disposeCts.Token)
                : CancellationTokenSource.CreateLinkedTokenSource(callerToken, _disposeCts.Token);
        }
        catch (ObjectDisposedException)
        {
            ThrowIfDisposed();
            throw;
        }
    }

    private async Task DelayForRetryAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        using CancellationTokenSource delayCts = CreateLinkedCts(cancellationToken);
        try
        {
            await Task.Delay(delay, _timeProvider, delayCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            ThrowIfDisposed();
            throw;
        }
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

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
