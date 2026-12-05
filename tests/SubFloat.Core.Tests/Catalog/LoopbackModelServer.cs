using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SubFloat.Core.Tests.Catalog;

/// <summary>
/// Loopback-only HTTP/1.1 test server bound exclusively to <c>127.0.0.1</c> on an OS-assigned ephemeral port.
/// Supports scripted responses, byte-range resume, mid-stream TCP truncation, redirects, and request recording.
/// </summary>
internal sealed class LoopbackModelServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly Func<RecordedHttpRequest, NetworkStream, CancellationToken, Task> _handler;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly ConcurrentQueue<RecordedHttpRequest> _requests = new();

    public LoopbackModelServer(Func<RecordedHttpRequest, NetworkStream, CancellationToken, Task> handler)
    {
        _handler = handler;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }

    /// <summary>HTTPS URL mapped onto this loopback server by <see cref="CreateClientHandler"/>.</summary>
    public string HttpsUrl(string path = "/model.bin") => $"https://127.0.0.1:{Port}{path}";

    public string HttpUrl(string path = "/model.bin") => $"http://127.0.0.1:{Port}{path}";

    public IReadOnlyList<RecordedHttpRequest> Requests => _requests.ToArray();

    /// <summary>
    /// Creates an <see cref="HttpMessageHandler"/> that sends real HTTP/1.1 traffic to this loopback TCP listener
    /// for <c>https://127.0.0.1:&lt;port&gt;</c> requests while keeping <see cref="SocketsHttpHandler.AllowAutoRedirect"/>
    /// disabled so <c>ModelDownloader</c> enforces its own HTTPS-only redirect logic.
    /// </summary>
    public HttpMessageHandler CreateClientHandler() => new LoopbackHttpsBridgeHandler(Port);

    public static async Task WriteResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reasonPhrase,
        IReadOnlyDictionary<string, string>? headers,
        ReadOnlyMemory<byte> body,
        int? truncateAfterBytes = null,
        CancellationToken cancellationToken = default)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"HTTP/1.1 {statusCode} {reasonPhrase}\r\n");
        sb.Append("Connection: close\r\n");
        if (headers is not null)
        {
            foreach ((string key, string value) in headers)
            {
                sb.Append(CultureInfo.InvariantCulture, $"{key}: {value}\r\n");
            }
        }

        sb.Append("\r\n");
        byte[] headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(headerBytes, cancellationToken).ConfigureAwait(false);

        int bytesToWrite = truncateAfterBytes.HasValue
            ? Math.Min(truncateAfterBytes.Value, body.Length)
            : body.Length;

        if (bytesToWrite > 0)
        {
            await stream.WriteAsync(body[..bytesToWrite], cancellationToken).ConfigureAwait(false);
        }

        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static Task ServeBytesWithRangeAsync(
        RecordedHttpRequest request,
        NetworkStream stream,
        byte[] payload,
        bool supportRange = true,
        int? truncateAfterBytes = null,
        CancellationToken cancellationToken = default)
    {
        if (supportRange && request.TryGetRangeStart(out long start))
        {
            if (start < 0 || start >= payload.Length)
            {
                return WriteResponseAsync(
                    stream,
                    416,
                    "Range Not Satisfiable",
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Content-Range"] = $"bytes */{payload.Length}",
                        ["Content-Length"] = "0",
                    },
                    ReadOnlyMemory<byte>.Empty,
                    cancellationToken: cancellationToken);
            }

            int sliceLength = payload.Length - (int)start;
            return WriteResponseAsync(
                stream,
                206,
                "Partial Content",
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Accept-Ranges"] = "bytes",
                    ["Content-Range"] = $"bytes {start}-{payload.Length - 1}/{payload.Length}",
                    ["Content-Length"] = sliceLength.ToString(CultureInfo.InvariantCulture),
                },
                payload.AsMemory((int)start, sliceLength),
                truncateAfterBytes: truncateAfterBytes,
                cancellationToken: cancellationToken);
        }

        return WriteResponseAsync(
            stream,
            200,
            "OK",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Content-Length"] = payload.Length.ToString(CultureInfo.InvariantCulture),
            },
            payload,
            truncateAfterBytes: truncateAfterBytes,
            cancellationToken: cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        try
        {
            await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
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

        _cts.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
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

            _ = Task.Run(() => HandleClientAsync(client), _cts.Token);
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                await using NetworkStream stream = client.GetStream();
                RecordedHttpRequest? request = await ReadRequestAsync(stream, _cts.Token).ConfigureAwait(false);
                if (request is null)
                {
                    return;
                }

                _requests.Enqueue(request);
                await _handler(request, stream, _cts.Token).ConfigureAwait(false);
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

    private static async Task<RecordedHttpRequest?> ReadRequestAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        using var ms = new MemoryStream();
        while (ms.Length < 16384)
        {
            int read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return null;
            }

            ms.Write(buffer, 0, read);
            if (ContainsHeaderEnd(ms))
            {
                break;
            }
        }

        string text = Encoding.ASCII.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        int headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (headerEnd < 0)
        {
            return null;
        }

        string[] lines = text[..headerEnd].Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
        {
            return null;
        }

        string[] requestLine = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (requestLine.Length < 2)
        {
            return null;
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon > 0)
            {
                headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
            }
        }

        return new RecordedHttpRequest(requestLine[0], requestLine[1], headers);
    }

    private static bool ContainsHeaderEnd(MemoryStream ms)
    {
        if (ms.Length < 4)
        {
            return false;
        }

        ReadOnlySpan<byte> span = ms.GetBuffer().AsSpan(0, (int)ms.Length);
        return span.IndexOf("\r\n\r\n"u8) >= 0;
    }

    private sealed class LoopbackHttpsBridgeHandler : DelegatingHandler
    {
        private readonly int _port;

        public LoopbackHttpsBridgeHandler(int port)
            : base(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromSeconds(30),
            })
        {
            _port = port;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri? originalUri = request.RequestUri;
            if (originalUri is not null
                && string.Equals(originalUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                && string.Equals(originalUri.Host, "127.0.0.1", StringComparison.Ordinal)
                && originalUri.Port == _port)
            {
                var builder = new UriBuilder(originalUri) { Scheme = Uri.UriSchemeHttp };
                request.RequestUri = builder.Uri;
            }

            HttpResponseMessage response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (originalUri is not null && response.RequestMessage is not null)
            {
                response.RequestMessage.RequestUri = originalUri;
            }

            return response;
        }
    }
}

internal sealed record RecordedHttpRequest(
    string Method,
    string Path,
    IReadOnlyDictionary<string, string> Headers)
{
    public bool TryGetRangeStart(out long start)
    {
        start = 0;
        if (!Headers.TryGetValue("Range", out string? range) || !range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string spec = range["bytes=".Length..].Trim();
        int dash = spec.IndexOf('-');
        if (dash <= 0)
        {
            return false;
        }

        return long.TryParse(spec[..dash], NumberStyles.None, CultureInfo.InvariantCulture, out start);
    }
}
