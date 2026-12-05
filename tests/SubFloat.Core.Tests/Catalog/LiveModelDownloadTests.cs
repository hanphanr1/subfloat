using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using SubFloat.Core.Catalog;
using Xunit;

namespace SubFloat.Core.Tests.Catalog;

/// <summary>
/// Opt-in live checks against the hosted <c>models-opus-mt-v1</c> release assets. Skipped (zero network calls) unless
/// <c>SUBFLOAT_RUN_LIVE_MODEL_TESTS=1</c>, so default <c>make test</c>, <c>make test-fast</c> and CI stay offline.
/// Run with: <c>SUBFLOAT_RUN_LIVE_MODEL_TESTS=1 dotnet test tests/SubFloat.Core.Tests --filter "Category=LiveModelDownload"</c>.
/// </summary>
[Trait("Category", "LiveModelDownload")]
public sealed class LiveModelDownloadTests
{
    public const string EnableVariable = "SUBFLOAT_RUN_LIVE_MODEL_TESTS";

    private static readonly TimeSpan DownloadBudget = TimeSpan.FromSeconds(150);
    private static readonly TimeSpan ProbeBudget = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan PerRequestTimeout = TimeSpan.FromSeconds(30);

    [Fact(Timeout = 170_000)]
    public async Task Live_opus_mt_en_vi_pack_downloads_installs_and_verifies_from_release()
    {
        SkipUnlessEnabled();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(DownloadBudget);
        CancellationToken ct = cts.Token;

        ModelCatalogEntry entry = ModelCatalog.LoadDefault().GetRequired("opus-mt-en-vi");
        string root = Path.Combine(Path.GetTempPath(), "subfloat-live-model-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new ModelStore(root);
            using var downloader = new ModelDownloader(store);

            string installedDir = await downloader.DownloadAsync(entry, cancellationToken: ct);

            Assert.Equal(store.GetModelDirectory(entry), installedDir);
            Assert.Equal(ModelInstallState.Installed, store.GetInstallInfo(entry).State);

            IReadOnlyList<ModelCatalogFile> files = entry.GetFiles();
            Assert.Equal(OpusMtCatalogPublicationTests.RequiredPackFiles, files.Select(f => f.Name).ToArray());
            foreach (ModelCatalogFile file in files)
            {
                string path = store.GetPackFilePath(entry, file.Name);
                Assert.True(File.Exists(path), $"Missing installed file '{file.Name}'.");
                Assert.Equal(file.Bytes, new FileInfo(path).Length);

                // Independent streamed SHA-256 (bounded buffer), not the downloader's own verification.
                await using var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    bufferSize: 81_920,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                byte[] digest = await SHA256.HashDataAsync(stream, ct);
                Assert.Equal(file.Sha256, Convert.ToHexStringLower(digest));
                Log($"installed {entry.Id}/{file.Name}: {file.Bytes} bytes, sha256 ok");
            }

            Assert.Equal(ModelInstallState.Verified, (await store.VerifyAsync(entry, ct)).State);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact(Timeout = 150_000)]
    public async Task Live_every_opus_mt_release_asset_redirects_over_https_with_exact_length()
    {
        SkipUnlessEnabled();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(ProbeBudget);
        CancellationToken ct = cts.Token;

        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        };
        using var client = new HttpClient(handler) { Timeout = PerRequestTimeout };

        ModelCatalogEntry[] packs = ModelCatalog.LoadDefault().Entries
            .Where(e => e.Id.StartsWith("opus-mt-", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(5, packs.Length);

        int probed = 0;
        foreach (ModelCatalogEntry pack in packs)
        {
            Assert.True(pack.IsMultiFile);
            foreach (ModelCatalogFile file in pack.GetFiles())
            {
                var releaseUri = new Uri(file.DownloadUrl, UriKind.Absolute);
                Uri signedUri;
                using (HttpResponseMessage redirect = await SendRangeZeroAsync(client, releaseUri, ct))
                {
                    Assert.True(
                        IsRedirect(redirect.StatusCode),
                        $"{file.DownloadUrl} returned {(int)redirect.StatusCode}, expected a redirect to the asset host.");
                    Assert.NotNull(redirect.Headers.Location);
                    signedUri = redirect.Headers.Location.IsAbsoluteUri
                        ? redirect.Headers.Location
                        : new Uri(releaseUri, redirect.Headers.Location);
                }

                Assert.Equal(Uri.UriSchemeHttps, signedUri.Scheme);
                Assert.NotEqual("github.com", signedUri.Host);

                using (HttpResponseMessage asset = await SendRangeZeroAsync(client, signedUri, ct))
                {
                    Assert.Equal(HttpStatusCode.PartialContent, asset.StatusCode);
                    ContentRangeHeaderValue? range = asset.Content.Headers.ContentRange;
                    Assert.NotNull(range);
                    Assert.Equal(0L, range.From);
                    Assert.Equal(0L, range.To);
                    Assert.Equal(file.Bytes, range.Length);
                    byte[] body = await asset.Content.ReadAsByteArrayAsync(ct);
                    Assert.Single(body);
                }

                probed++;

                // Log only the host of the signed URL: its query carries a short-lived signature.
                Log(string.Create(
                    CultureInfo.InvariantCulture,
                    $"probed {pack.Id}/{file.Name}: redirect -> https://{signedUri.Host}/..., length {file.Bytes} ok"));
            }
        }

        Assert.Equal(25, probed);
    }

    private static void SkipUnlessEnabled() =>
        Assert.SkipUnless(
            string.Equals(Environment.GetEnvironmentVariable(EnableVariable), "1", StringComparison.Ordinal),
            $"Live model download tests are opt-in; set {EnableVariable}=1 to run them.");

    private static async Task<HttpResponseMessage> SendRangeZeroAsync(HttpClient client, Uri uri, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Range = new RangeHeaderValue(0, 0);
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private static bool IsRedirect(HttpStatusCode status) => status is
        HttpStatusCode.MovedPermanently
        or HttpStatusCode.Found
        or HttpStatusCode.SeeOther
        or HttpStatusCode.TemporaryRedirect
        or HttpStatusCode.PermanentRedirect;

    private static void Log(string message) => TestContext.Current.TestOutputHelper?.WriteLine(message);

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
