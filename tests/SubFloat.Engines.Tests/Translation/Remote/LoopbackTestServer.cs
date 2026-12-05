using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SubFloat.Engines.Tests.Translation.Remote;

internal sealed record RecordedHttpRequest(
    string Method,
    string Target,
    IReadOnlyDictionary<string, string> Headers,
    string Body);

internal sealed record TestHttpResponse(
    int StatusCode,
    string ReasonPhrase,
    string? Body = null,
    string ContentType = "application/json; charset=utf-8",
    IReadOnlyDictionary<string, string>? Headers = null,
    byte[]? RawBody = null,
    bool OmitContentLength = false);

/// <summary>
/// Minimal in-process HTTP/1.1 test server bound strictly to <c>127.0.0.1</c> on an ephemeral port.
/// </summary>
internal sealed class LoopbackTestServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly Func<RecordedHttpRequest, Stream, CancellationToken, Task<TestHttpResponse?>> _handler;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Lock _gate = new();
    private readonly List<RecordedHttpRequest> _requests = [];
    private readonly List<(int Count, TaskCompletionSource Completion)> _countWaiters = [];
    private readonly List<Task> _connectionTasks = [];
    private readonly Task _acceptLoop;

    public LoopbackTestServer(Func<RecordedHttpRequest, CancellationToken, Task<TestHttpResponse>> handler)
        : this(async (request, _, ct) => await handler(request, ct).ConfigureAwait(false))
    {
    }

    public LoopbackTestServer(Func<RecordedHttpRequest, Stream, CancellationToken, Task<TestHttpResponse?>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _handler = handler;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        BaseUrl = $"http://127.0.0.1:{Port}/v1";
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }

    public string BaseUrl { get; }

    public int RequestCount
    {
        get
        {
            lock (_gate)
            {
                return _requests.Count;
            }
        }
    }

    public IReadOnlyList<RecordedHttpRequest> Requests
    {
        get
        {
            lock (_gate)
            {
                return [.. _requests];
            }
        }
    }

    public Task WaitForRequestCountAsync(int expectedCount, CancellationToken cancellationToken = default)
    {
        TaskCompletionSource tcs;
        lock (_gate)
        {
            if (_requests.Count >= expectedCount)
            {
                return Task.CompletedTask;
            }

            tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _countWaiters.Add((expectedCount, tcs));
        }

        if (!cancellationToken.CanBeCanceled)
        {
            return tcs.Task;
        }

        return WaitWithCancellationAsync(tcs, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync().ConfigureAwait(false);
        _listener.Stop();

        try
        {
            await _acceptLoop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }

        Task[] tasks;
        lock (_gate)
        {
            tasks = [.. _connectionTasks];
        }

        if (tasks.Length > 0)
        {
            try
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        _shutdown.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_shutdown.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_shutdown.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            Task connectionTask = HandleClientAsync(client);
            lock (_gate)
            {
                _connectionTasks.Add(connectionTask);
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            client.NoDelay = true;
            using NetworkStream stream = client.GetStream();

            try
            {
                RecordedHttpRequest? request = await ReadRequestAsync(stream, _shutdown.Token).ConfigureAwait(false);
                if (request is null)
                {
                    return;
                }

                lock (_gate)
                {
                    _requests.Add(request);
                    for (int i = _countWaiters.Count - 1; i >= 0; i--)
                    {
                        if (_requests.Count >= _countWaiters[i].Count)
                        {
                            _countWaiters[i].Completion.TrySetResult();
                            _countWaiters.RemoveAt(i);
                        }
                    }
                }

                TestHttpResponse? response = await _handler(request, stream, _shutdown.Token).ConfigureAwait(false);
                if (response is not null)
                {
                    await WriteResponseAsync(stream, response, _shutdown.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException)
            {
            }
            catch (SocketException)
            {
            }
        }
    }

    private static async Task<RecordedHttpRequest?> ReadRequestAsync(Stream stream, CancellationToken cancellationToken)
    {
        const int maxHeaderBytes = 64 * 1024;
        using var headerBuffer = new MemoryStream();
        byte[] chunk = new byte[1024];
        int headerEnd = -1;

        while (headerEnd < 0)
        {
            int read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return null;
            }

            headerBuffer.Write(chunk, 0, read);
            if (headerBuffer.Length > maxHeaderBytes)
            {
                throw new InvalidOperationException("Test server received oversized HTTP headers.");
            }

            byte[] data = headerBuffer.GetBuffer();
            int len = (int)headerBuffer.Length;
            for (int i = 0; i <= len - 4; i++)
            {
                if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                {
                    headerEnd = i + 4;
                    break;
                }
            }
        }

        byte[] raw = headerBuffer.GetBuffer();
        int totalBuffered = (int)headerBuffer.Length;
        string headerText = Encoding.ASCII.GetString(raw, 0, headerEnd - 4);
        string[] lines = headerText.Split("\r\n", StringSplitOptions.None);
        string[] requestLine = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        string method = requestLine[0];
        string target = requestLine[1];

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            string key = lines[i][..colon].Trim();
            string value = lines[i][(colon + 1)..].Trim();
            headers[key] = value;
        }

        int contentLength = 0;
        if (headers.TryGetValue("Content-Length", out string? lengthHeader))
        {
            contentLength = int.Parse(lengthHeader, CultureInfo.InvariantCulture);
        }

        byte[] bodyBytes = new byte[contentLength];
        int alreadyRead = Math.Min(contentLength, totalBuffered - headerEnd);
        if (alreadyRead > 0)
        {
            Buffer.BlockCopy(raw, headerEnd, bodyBytes, 0, alreadyRead);
        }

        int offset = alreadyRead;
        while (offset < contentLength)
        {
            int read = await stream.ReadAsync(bodyBytes.AsMemory(offset, contentLength - offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            offset += read;
        }

        string body = Encoding.UTF8.GetString(bodyBytes, 0, offset);
        return new RecordedHttpRequest(method, target, headers, body);
    }

    private static async Task WriteResponseAsync(Stream stream, TestHttpResponse response, CancellationToken cancellationToken)
    {
        byte[] bodyBytes = response.RawBody ?? (response.Body is null ? [] : Encoding.UTF8.GetBytes(response.Body));
        var sb = new StringBuilder();
        sb.Append("HTTP/1.1 ")
          .Append(response.StatusCode.ToString(CultureInfo.InvariantCulture))
          .Append(' ')
          .Append(response.ReasonPhrase)
          .Append("\r\n");

        if (!string.IsNullOrEmpty(response.ContentType))
        {
            sb.Append("Content-Type: ").Append(response.ContentType).Append("\r\n");
        }

        if (!response.OmitContentLength)
        {
            sb.Append("Content-Length: ").Append(bodyBytes.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        }

        sb.Append("Connection: close\r\n");
        if (response.Headers is not null)
        {
            foreach ((string name, string value) in response.Headers)
            {
                sb.Append(name).Append(": ").Append(value).Append("\r\n");
            }
        }

        sb.Append("\r\n");
        byte[] headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(headerBytes, cancellationToken).ConfigureAwait(false);
        if (bodyBytes.Length > 0)
        {
            await stream.WriteAsync(bodyBytes, cancellationToken).ConfigureAwait(false);
        }

        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task WaitWithCancellationAsync(TaskCompletionSource tcs, CancellationToken cancellationToken)
    {
        using CancellationTokenRegistration registration = cancellationToken.Register(
            static state => ((TaskCompletionSource)state!).TrySetCanceled(),
            tcs);
        await tcs.Task.ConfigureAwait(false);
    }
}
