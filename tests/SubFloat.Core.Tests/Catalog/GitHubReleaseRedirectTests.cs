using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using SubFloat.Core.Catalog;
using SubFloat.Core.Tests.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Catalog;

/// <summary>
/// Offline coverage for GitHub Releases hosting: <c>github.com/.../releases/download/...</c> answers 302 with a
/// cross-host, short-lived signed URL (<c>objects.githubusercontent.com/...?X-Amz-Signature=...</c>). The downloader
/// must follow it with the query intact, re-resolve the stable release URL on every retry (signatures expire and are
/// single-use here), and never leak the signed query into error messages.
/// </summary>
public sealed class GitHubReleaseRedirectTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Fact(Timeout = 15_000)]
    public async Task Release_pack_follows_signed_cross_host_redirects_and_re_resolves_release_url_on_resume()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Dictionary<string, byte[]> payloads = CreatePackPayloads();
        int truncateAfter = payloads["model.bin"].Length / 2;
        var handler = new GitHubReleaseLikeHandler(payloads)
        {
            TruncateOnceAssetFileName = "model.bin",
            TruncateAfterBytes = truncateAfter,
        };

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        using ModelDownloader downloader = CreateDownloader(store, handler);
        ModelCatalogEntry pack = CreateReleasePack(payloads);

        string installedDir = await downloader.DownloadAsync(pack, cancellationToken: ct).WaitAsync(Bound, ct);

        Assert.Equal(store.GetModelDirectory(pack), installedDir);
        Assert.Equal(ModelInstallState.Installed, store.GetInstallInfo(pack).State);
        Assert.Equal(ModelInstallState.Verified, (await store.VerifyAsync(pack, ct).WaitAsync(Bound, ct)).State);
        foreach ((string name, byte[] bytes) in payloads)
        {
            Assert.Equal(bytes, await File.ReadAllBytesAsync(store.GetPackFilePath(pack, name), ct));
        }

        Assert.Equal(0, handler.RejectedSignedRequests);
        Assert.Equal(0, handler.UnexpectedRequests);

        // Every attempt (5 files + 1 resume of model.bin) starts at the stable, query-free release URL.
        RecordedRequest[] releaseRequests = handler.Requests.Where(r => r.Uri.Host == "github.com").ToArray();
        Assert.Equal(6, releaseRequests.Length);
        Assert.All(releaseRequests, r => Assert.Empty(r.Uri.Query));
        Assert.All(releaseRequests, r => Assert.StartsWith(OpusMtCatalogPublicationTests.ReleaseDownloadPrefix, r.Uri.AbsoluteUri, StringComparison.Ordinal));

        // Every signed hop is a fresh, distinct signature carrying the full query verbatim.
        RecordedRequest[] signedRequests = handler.Requests.Where(r => r.Uri.Host == GitHubReleaseLikeHandler.SignedHost).ToArray();
        Assert.Equal(6, signedRequests.Length);
        Assert.Equal(6, signedRequests.Select(r => r.Uri.AbsoluteUri).Distinct(StringComparer.Ordinal).Count());
        Assert.All(signedRequests, r =>
        {
            Assert.Equal(Uri.UriSchemeHttps, r.Uri.Scheme);
            Assert.Contains("X-Amz-Signature=", r.Uri.Query, StringComparison.Ordinal);
            Assert.Contains("X-Amz-Credential=FAKEKEY%2F20261206%2Fus-east-1%2Fs3%2Faws4_request", r.Uri.Query, StringComparison.Ordinal);
            Assert.Contains("response-content-disposition=attachment%3B%20filename%3Dopus-mt-en-vi--", r.Uri.Query, StringComparison.Ordinal);
        });

        // The resumed model.bin attempt asks for the remaining range at both hops.
        RecordedRequest[] modelBinSigned = signedRequests.Where(r => r.AssetName == "opus-mt-en-vi--model.bin").ToArray();
        Assert.Equal(2, modelBinSigned.Length);
        Assert.Null(modelBinSigned[0].RangeFrom);
        Assert.Equal(truncateAfter, modelBinSigned[1].RangeFrom);
        RecordedRequest[] modelBinRelease = releaseRequests.Where(r => r.AssetName == "opus-mt-en-vi--model.bin").ToArray();
        Assert.Equal(2, modelBinRelease.Length);
        Assert.Equal(truncateAfter, modelBinRelease[1].RangeFrom);
    }

    [Fact(Timeout = 15_000)]
    public async Task Forbidden_signed_url_fails_typed_without_leaking_signature_and_leaves_pack_uninstalled()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Dictionary<string, byte[]> payloads = CreatePackPayloads();
        var handler = new GitHubReleaseLikeHandler(payloads) { ForbidSignedRequests = true };

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        using ModelDownloader downloader = CreateDownloader(store, handler);
        ModelCatalogEntry pack = CreateReleasePack(payloads);

        var ex = await Assert.ThrowsAsync<ModelDownloadException>(() =>
            downloader.DownloadAsync(pack, cancellationToken: ct).WaitAsync(Bound, ct));

        Assert.Equal(ModelDownloadErrorKind.HttpError, ex.Kind);
        Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);
        AssertNoSignedQueryLeak(ex);
        Assert.False(store.GetInstallInfo(pack).IsInstalled);
        Assert.False(Directory.Exists(store.GetModelDirectory(pack)));
    }

    [Fact(Timeout = 15_000)]
    public async Task Signed_redirect_downgraded_to_http_is_refused_before_any_request_without_leaking_query()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Dictionary<string, byte[]> payloads = CreatePackPayloads();
        var handler = new GitHubReleaseLikeHandler(payloads) { SignedScheme = Uri.UriSchemeHttp };

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        using ModelDownloader downloader = CreateDownloader(store, handler);
        ModelCatalogEntry pack = CreateReleasePack(payloads);

        var ex = await Assert.ThrowsAsync<ModelDownloadException>(() =>
            downloader.DownloadAsync(pack, cancellationToken: ct).WaitAsync(Bound, ct));

        Assert.Equal(ModelDownloadErrorKind.InsecureUrl, ex.Kind);
        AssertNoSignedQueryLeak(ex);
        Assert.DoesNotContain(handler.Requests, r => r.Uri.Host == GitHubReleaseLikeHandler.SignedHost);
        Assert.False(store.GetInstallInfo(pack).IsInstalled);
    }

    private static void AssertNoSignedQueryLeak(ModelDownloadException ex)
    {
        Assert.DoesNotContain("X-Amz", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("FAKEKEY", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("?", ex.Message, StringComparison.Ordinal);
    }

    private static Dictionary<string, byte[]> CreatePackPayloads() => new(StringComparer.Ordinal)
    {
        ["config.json"] = CreatePayload(223, seed: 1),
        ["model.bin"] = CreatePayload(200_000, seed: 2),
        ["shared_vocabulary.json"] = CreatePayload(9_000, seed: 3),
        ["source.spm"] = CreatePayload(8_000, seed: 4),
        ["target.spm"] = CreatePayload(7_000, seed: 5),
    };

    private static ModelCatalogEntry CreateReleasePack(Dictionary<string, byte[]> payloads) =>
        ModelCatalogEntry.CreatePack(
            id: "opus-mt-en-vi",
            role: ModelRole.Translation,
            files: OpusMtCatalogPublicationTests.RequiredPackFiles
                .Select(name => new ModelCatalogFile(
                    name,
                    $"{OpusMtCatalogPublicationTests.ReleaseDownloadPrefix}opus-mt-en-vi--{name}",
                    payloads[name].Length,
                    Convert.ToHexStringLower(SHA256.HashData(payloads[name]))))
                .ToArray(),
            licence: "Apache-2.0",
            licenceUrl: "https://spdx.org/licenses/Apache-2.0.html",
            attribution: "Helsinki-NLP OPUS-MT en-vi (Apache-2.0)");

    private static ModelDownloader CreateDownloader(ModelStore store, HttpMessageHandler handler) =>
        new(
            store,
            handler,
            disposeHandler: true,
            options: new ModelDownloaderOptions { InitialRetryDelay = TimeSpan.Zero },
            timeProvider: new CatalogTimeProvider(),
            diskSpaceProvider: new FixedDiskSpaceProvider(long.MaxValue));

    private static byte[] CreatePayload(int length, int seed)
    {
        var data = new byte[length];
        for (int i = 0; i < length; i++)
        {
            data[i] = (byte)((i * 131 + seed * 17 + 3) & 0xFF);
        }

        return data;
    }

    private sealed record RecordedRequest(Uri Uri, string AssetName, long? RangeFrom);

    private sealed class FixedDiskSpaceProvider(long availableBytes) : IDiskSpaceProvider
    {
        public long GetAvailableFreeSpace(string directoryPath) => availableBytes;
    }

    /// <summary>
    /// In-memory stand-in for GitHub Releases: the release URL 302s to a unique, single-use signed URL on another host,
    /// which serves the bytes with HTTP range support. No sockets, no network.
    /// </summary>
    private sealed class GitHubReleaseLikeHandler(IReadOnlyDictionary<string, byte[]> payloadsByFileName) : HttpMessageHandler
    {
        public const string SignedHost = "objects.githubusercontent.com";
        private const string ReleasePathPrefix = "/hanphanr1/subfloat-models/releases/download/models-opus-mt-v1/opus-mt-en-vi--";

        private readonly ConcurrentDictionary<string, string> _outstandingSignedUrls = new(StringComparer.Ordinal);
        private int _signatureCounter;
        private int _rejectedSignedRequests;
        private int _unexpectedRequests;
        private int _truncated;

        public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

        public string? TruncateOnceAssetFileName { get; init; }

        public int TruncateAfterBytes { get; init; }

        public bool ForbidSignedRequests { get; init; }

        public string SignedScheme { get; init; } = Uri.UriSchemeHttps;

        public int RejectedSignedRequests => Volatile.Read(ref _rejectedSignedRequests);

        public int UnexpectedRequests => Volatile.Read(ref _unexpectedRequests);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Uri uri = request.RequestUri!;
            long? rangeFrom = request.Headers.Range?.Ranges.FirstOrDefault()?.From;

            if (uri.Host == "github.com" && uri.AbsolutePath.StartsWith(ReleasePathPrefix, StringComparison.Ordinal))
            {
                string assetName = uri.AbsolutePath[(uri.AbsolutePath.LastIndexOf('/') + 1)..];
                Requests.Enqueue(new RecordedRequest(uri, assetName, rangeFrom));
                string fileName = uri.AbsolutePath[ReleasePathPrefix.Length..];
                if (uri.Query.Length > 0 || !payloadsByFileName.ContainsKey(fileName))
                {
                    Interlocked.Increment(ref _unexpectedRequests);
                    return Task.FromResult(Respond(request, HttpStatusCode.NotFound));
                }

                int n = Interlocked.Increment(ref _signatureCounter);
                string serial = n.ToString("D8", CultureInfo.InvariantCulture);
                string signature = n.ToString("x64", CultureInfo.InvariantCulture);
                string signed =
                    $"{SignedScheme}://{SignedHost}/github-production-release-asset-2e65be/900000001/{serial}-0000-4000-8000-000000000000"
                    + "?X-Amz-Algorithm=AWS4-HMAC-SHA256"
                    + "&X-Amz-Credential=FAKEKEY%2F20261206%2Fus-east-1%2Fs3%2Faws4_request"
                    + "&X-Amz-Date=20261206T120000Z&X-Amz-Expires=300"
                    + $"&X-Amz-Signature={signature}"
                    + "&X-Amz-SignedHeaders=host&actor_id=0&key_id=0&repo_id=900000001"
                    + $"&response-content-disposition=attachment%3B%20filename%3D{assetName}"
                    + "&response-content-type=application%2Foctet-stream";
                var signedUri = new Uri(signed, UriKind.Absolute);
                _outstandingSignedUrls[signedUri.AbsoluteUri] = assetName;

                HttpResponseMessage redirect = Respond(request, HttpStatusCode.Found);
                redirect.Headers.Location = signedUri;
                return Task.FromResult(redirect);
            }

            if (uri.Host == SignedHost)
            {
                // Signed URLs are single-use here, so a downloader that cached and replayed one would be rejected.
                if (!_outstandingSignedUrls.TryRemove(uri.AbsoluteUri, out string? assetName))
                {
                    Interlocked.Increment(ref _rejectedSignedRequests);
                    Requests.Enqueue(new RecordedRequest(uri, string.Empty, rangeFrom));
                    return Task.FromResult(Respond(request, HttpStatusCode.Forbidden));
                }

                Requests.Enqueue(new RecordedRequest(uri, assetName, rangeFrom));
                if (ForbidSignedRequests)
                {
                    return Task.FromResult(Respond(request, HttpStatusCode.Forbidden));
                }

                string fileName = assetName["opus-mt-en-vi--".Length..];
                byte[] payload = payloadsByFileName[fileName];
                bool truncate = fileName == TruncateOnceAssetFileName && Interlocked.Exchange(ref _truncated, 1) == 0;
                return Task.FromResult(ServeRange(request, payload, rangeFrom ?? 0, truncate ? TruncateAfterBytes : -1));
            }

            Interlocked.Increment(ref _unexpectedRequests);
            Requests.Enqueue(new RecordedRequest(uri, string.Empty, rangeFrom));
            return Task.FromResult(Respond(request, HttpStatusCode.NotFound));
        }

        private static HttpResponseMessage ServeRange(HttpRequestMessage request, byte[] payload, long from, int failAfter)
        {
            var body = new ReadOnlyMemory<byte>(payload, (int)from, payload.Length - (int)from);
            HttpContent content = failAfter >= 0
                ? new StreamContent(new FailingAfterStream(body, failAfter))
                : new ReadOnlyMemoryContent(body);
            content.Headers.ContentLength = body.Length;
            HttpResponseMessage response;
            if (from > 0)
            {
                response = Respond(request, HttpStatusCode.PartialContent);
                content.Headers.ContentRange = new ContentRangeHeaderValue(from, payload.Length - 1, payload.Length);
            }
            else
            {
                response = Respond(request, HttpStatusCode.OK);
            }

            response.Content = content;
            return response;
        }

        private static HttpResponseMessage Respond(HttpRequestMessage request, HttpStatusCode status) =>
            new(status) { RequestMessage = request, Content = new ByteArrayContent([]) };
    }

    /// <summary>Response body that delivers <c>failAfter</c> bytes and then fails like a reset connection.</summary>
    private sealed class FailingAfterStream(ReadOnlyMemory<byte> body, int failAfter) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int limit = Math.Min(failAfter, body.Length);
            if (_position >= limit)
            {
                throw new IOException("Simulated connection reset mid-transfer.");
            }

            int n = Math.Min(buffer.Length, limit - _position);
            body.Span.Slice(_position, n).CopyTo(buffer);
            _position += n;
            return n;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromResult(Read(buffer.AsSpan(offset, count)));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
