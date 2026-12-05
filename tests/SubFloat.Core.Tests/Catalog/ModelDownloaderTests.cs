using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using SubFloat.Core.Catalog;
using SubFloat.Core.Settings;
using SubFloat.Core.Tests.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Catalog;

public sealed class ModelDownloaderTests
{
    [Fact(Timeout = 15_000)]
    public async Task Full_download_verifies_hash_and_atomically_installs_model()
    {
        byte[] payload = CreatePayload(250_000);
        await using var server = new LoopbackModelServer((req, stream, ct) =>
            LoopbackModelServer.ServeBytesWithRangeAsync(req, stream, payload, supportRange: true, cancellationToken: ct));

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        var clock = new CatalogTimeProvider();
        var progressEvents = new List<ModelDownloadProgress>();
        var progress = new SyncProgress(progressEvents);

        using var downloader = new ModelDownloader(
            store,
            server.CreateClientHandler(),
            disposeHandler: true,
            timeProvider: clock,
            diskSpaceProvider: new FixedDiskSpaceProvider(payload.Length + 64 * 1024 * 1024));

        ModelCatalogEntry entry = CreateEntry("full-download", "model.bin", server.HttpsUrl(), payload);

        string installedPath = await downloader.DownloadAsync(entry, progress, TestContext.Current.CancellationToken);

        Assert.Equal(store.GetModelPath(entry), installedPath);
        Assert.True(File.Exists(installedPath));
        Assert.False(File.Exists(store.GetPartialPath(entry)));
        Assert.Equal(payload, await File.ReadAllBytesAsync(installedPath, TestContext.Current.CancellationToken));

        ModelInstallInfo verified = await store.VerifyAsync(entry, TestContext.Current.CancellationToken);
        Assert.Equal(ModelInstallState.Verified, verified.State);
        Assert.True(verified.IsInstalled);

        Assert.Contains(progressEvents, p => p.Phase == ModelDownloadPhase.Starting);
        Assert.Contains(progressEvents, p => p.Phase == ModelDownloadPhase.Verifying);
        Assert.Equal(ModelDownloadPhase.Completed, progressEvents[^1].Phase);
        Assert.Equal(payload.Length, progressEvents[^1].BytesDownloaded);
        Assert.Equal(0, clock.ActiveTimerCount);
        Assert.Single(server.Requests);
    }

    [Fact(Timeout = 15_000)]
    public async Task Interrupted_transfer_resumes_from_byte_offset_and_verifies()
    {
        byte[] payload = CreatePayload(200_000);
        int requestNumber = 0;
        await using var server = new LoopbackModelServer((req, stream, ct) =>
        {
            int attempt = Interlocked.Increment(ref requestNumber);
            int? truncateAt = attempt == 1 ? 75_000 : null;
            return LoopbackModelServer.ServeBytesWithRangeAsync(
                req,
                stream,
                payload,
                supportRange: true,
                truncateAfterBytes: truncateAt,
                cancellationToken: ct);
        });

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        var clock = new CatalogTimeProvider();
        var options = new ModelDownloaderOptions
        {
            InitialRetryDelay = TimeSpan.FromSeconds(1),
            MaxRetries = 3,
        };

        using var downloader = new ModelDownloader(
            store,
            server.CreateClientHandler(),
            disposeHandler: true,
            options: options,
            timeProvider: clock,
            diskSpaceProvider: new FixedDiskSpaceProvider(payload.Length + 64 * 1024 * 1024));

        ModelCatalogEntry entry = CreateEntry("resume-model", "resume.bin", server.HttpsUrl(), payload);

        Task<string> downloadTask = downloader.DownloadAsync(entry, cancellationToken: TestContext.Current.CancellationToken);

        // Wait for the retry backoff timer after attempt 1 is interrupted, then advance fake clock.
        await clock.WaitForActiveTimerWithDelayAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken, downloadTask);
        clock.Advance(TimeSpan.FromSeconds(1));

        string installedPath = await downloadTask;

        Assert.Equal(payload, await File.ReadAllBytesAsync(installedPath, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(store.GetPartialPath(entry)));
        Assert.Equal(2, server.Requests.Count);
        Assert.False(server.Requests[0].TryGetRangeStart(out _));
        Assert.True(server.Requests[1].TryGetRangeStart(out long resumedFrom));
        Assert.Equal(75_000L, resumedFrom);
        Assert.Equal(0, clock.ActiveTimerCount);
    }

    [Fact(Timeout = 15_000)]
    public async Task Server_without_range_support_restarts_cleanly_from_zero()
    {
        byte[] payload = CreatePayload(180_000);
        await using var server = new LoopbackModelServer((req, stream, ct) =>
            LoopbackModelServer.ServeBytesWithRangeAsync(req, stream, payload, supportRange: false, cancellationToken: ct));

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        ModelCatalogEntry entry = CreateEntry("no-range-model", "norange.bin", server.HttpsUrl(), payload);

        // Seed an existing partial file so the downloader sends a Range header.
        string partPath = store.GetPartialPath(entry);
        Directory.CreateDirectory(Path.GetDirectoryName(partPath)!);
        await File.WriteAllBytesAsync(partPath, payload[..50_000], TestContext.Current.CancellationToken);

        var clock = new CatalogTimeProvider();
        using var downloader = new ModelDownloader(
            store,
            server.CreateClientHandler(),
            disposeHandler: true,
            timeProvider: clock,
            diskSpaceProvider: new FixedDiskSpaceProvider(payload.Length + 64 * 1024 * 1024));

        string installedPath = await downloader.DownloadAsync(entry, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(payload, await File.ReadAllBytesAsync(installedPath, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(partPath));
        Assert.Single(server.Requests);
        Assert.True(server.Requests[0].TryGetRangeStart(out long requestedStart));
        Assert.Equal(50_000L, requestedStart);
    }

    [Fact(Timeout = 15_000)]
    public async Task Wrong_hash_is_rejected_and_partial_file_is_removed()
    {
        byte[] actualPayload = CreatePayload(120_000);
        byte[] expectedPayload = (byte[])actualPayload.Clone();
        expectedPayload[^1] ^= 0xFF;

        await using var server = new LoopbackModelServer((req, stream, ct) =>
            LoopbackModelServer.ServeBytesWithRangeAsync(req, stream, actualPayload, supportRange: true, cancellationToken: ct));

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        var clock = new CatalogTimeProvider();
        using var downloader = new ModelDownloader(
            store,
            server.CreateClientHandler(),
            disposeHandler: true,
            timeProvider: clock,
            diskSpaceProvider: new FixedDiskSpaceProvider(actualPayload.Length + 64 * 1024 * 1024));

        ModelCatalogEntry entry = CreateEntry("bad-hash", "badhash.bin", server.HttpsUrl(), expectedPayload);

        var ex = await Assert.ThrowsAsync<ModelDownloadException>(() =>
            downloader.DownloadAsync(entry, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(ModelDownloadErrorKind.HashMismatch, ex.Kind);
        Assert.False(File.Exists(store.GetModelPath(entry)));
        Assert.False(File.Exists(store.GetPartialPath(entry)));
        Assert.Equal(ModelInstallState.NotInstalled, store.GetInstallInfo(entry).State);
    }

    [Fact(Timeout = 15_000)]
    public async Task Wrong_declared_size_is_rejected_and_file_removed()
    {
        byte[] actualPayload = CreatePayload(90_000);
        byte[] expectedPayload = CreatePayload(120_000);

        await using var server = new LoopbackModelServer((req, stream, ct) =>
            LoopbackModelServer.ServeBytesWithRangeAsync(req, stream, actualPayload, supportRange: true, cancellationToken: ct));

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        using var downloader = new ModelDownloader(
            store,
            server.CreateClientHandler(),
            disposeHandler: true,
            timeProvider: new CatalogTimeProvider(),
            diskSpaceProvider: new FixedDiskSpaceProvider(expectedPayload.Length + 64 * 1024 * 1024));

        ModelCatalogEntry entry = CreateEntry("wrong-size", "wrongsize.bin", server.HttpsUrl(), expectedPayload);

        var ex = await Assert.ThrowsAsync<ModelDownloadException>(() =>
            downloader.DownloadAsync(entry, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(ModelDownloadErrorKind.SizeMismatch, ex.Kind);
        Assert.False(File.Exists(store.GetModelPath(entry)));
        Assert.False(File.Exists(store.GetPartialPath(entry)));
    }

    [Fact(Timeout = 15_000)]
    public async Task Oversized_stream_without_content_length_aborts_and_removes_partial_file()
    {
        byte[] expectedPayload = CreatePayload(40_000);
        byte[] oversizedPayload = CreatePayload(100_000);

        await using var server = new LoopbackModelServer((req, stream, ct) =>
            LoopbackModelServer.WriteResponseAsync(
                stream,
                200,
                "OK",
                headers: null,
                body: oversizedPayload,
                cancellationToken: ct));

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        using var downloader = new ModelDownloader(
            store,
            server.CreateClientHandler(),
            disposeHandler: true,
            timeProvider: new CatalogTimeProvider(),
            diskSpaceProvider: new FixedDiskSpaceProvider(oversizedPayload.Length + 64 * 1024 * 1024));

        ModelCatalogEntry entry = CreateEntry("oversized-stream", "oversized.bin", server.HttpsUrl(), expectedPayload);

        var ex = await Assert.ThrowsAsync<ModelDownloadException>(() =>
            downloader.DownloadAsync(entry, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(ModelDownloadErrorKind.SizeMismatch, ex.Kind);
        Assert.False(File.Exists(store.GetModelPath(entry)));
        Assert.False(File.Exists(store.GetPartialPath(entry)));
    }

    [Fact(Timeout = 15_000)]
    public async Task Insufficient_disk_space_fails_before_making_any_http_request()
    {
        byte[] payload = CreatePayload(50_000);
        await using var server = new LoopbackModelServer((req, stream, ct) =>
            LoopbackModelServer.ServeBytesWithRangeAsync(req, stream, payload, supportRange: true, cancellationToken: ct));

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        var options = new ModelDownloaderOptions { DiskSpaceMarginBytes = 0 };
        using var downloader = new ModelDownloader(
            store,
            server.CreateClientHandler(),
            disposeHandler: true,
            options: options,
            timeProvider: new CatalogTimeProvider(),
            diskSpaceProvider: new FixedDiskSpaceProvider(payload.Length - 1));

        ModelCatalogEntry entry = CreateEntry("low-disk", "lowdisk.bin", server.HttpsUrl(), payload);

        var ex = await Assert.ThrowsAsync<ModelDownloadException>(() =>
            downloader.DownloadAsync(entry, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(ModelDownloadErrorKind.InsufficientDiskSpace, ex.Kind);
        Assert.Empty(server.Requests);
        Assert.False(File.Exists(store.GetPartialPath(entry)));
    }

    [Fact(Timeout = 15_000)]
    public async Task Cancel_mid_transfer_leaves_resumable_part_and_subsequent_download_resumes()
    {
        byte[] payload = CreatePayload(200_000);
        var firstChunkSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int requestCount = 0;

        await using var server = new LoopbackModelServer(async (req, stream, ct) =>
        {
            int attempt = Interlocked.Increment(ref requestCount);
            if (attempt == 1)
            {
                byte[] headerBytes = System.Text.Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: {payload.Length}\r\n\r\n");
                await stream.WriteAsync(headerBytes, ct);
                await stream.WriteAsync(payload.AsMemory(0, 81_920), ct);
                await stream.FlushAsync(ct);
                firstChunkSent.TrySetResult();

                // Block until cancelled so downloader reliably observes cancellation mid-stream.
                await releaseSecondChunk.Task.WaitAsync(ct);
            }
            else
            {
                await LoopbackModelServer.ServeBytesWithRangeAsync(req, stream, payload, supportRange: true, cancellationToken: ct);
            }
        });

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        var clock = new CatalogTimeProvider();
        using var downloader = new ModelDownloader(
            store,
            server.CreateClientHandler(),
            disposeHandler: true,
            timeProvider: clock,
            diskSpaceProvider: new FixedDiskSpaceProvider(payload.Length + 64 * 1024 * 1024));

        ModelCatalogEntry entry = CreateEntry("cancel-resume", "cancel.bin", server.HttpsUrl(), payload);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var progressGotBytes = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new DelegateProgress(p =>
        {
            if (p.Phase == ModelDownloadPhase.Downloading && p.BytesDownloaded > 0)
            {
                progressGotBytes.TrySetResult();
            }
        });

        using var testTimeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        testTimeout.CancelAfter(TimeSpan.FromSeconds(15));

        Task<string> firstDownload = downloader.DownloadAsync(entry, progress, cts.Token);
        await firstChunkSent.Task.WaitAsync(testTimeout.Token);
        await progressGotBytes.Task.WaitAsync(testTimeout.Token);

        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstDownload);
        releaseSecondChunk.TrySetResult();

        // The sole caller cancelled, so the shared transfer has already stopped and released its state.
        Assert.Equal(0, downloader.InFlightCount);

        // Partial file must remain on disk, must NOT be reported installed, and must be resumable.
        ModelInstallInfo partialInfo = store.GetInstallInfo(entry);
        Assert.Equal(ModelInstallState.Partial, partialInfo.State);
        Assert.False(partialInfo.IsInstalled);
        Assert.InRange(partialInfo.PartialBytes, 1, payload.Length - 1);
        Assert.False(File.Exists(store.GetModelPath(entry)));

        // Second call resumes from the saved .part offset and completes.
        string installedPath = await downloader.DownloadAsync(entry, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(payload, await File.ReadAllBytesAsync(installedPath, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(store.GetPartialPath(entry)));
        Assert.Equal(2, server.Requests.Count);
        Assert.True(server.Requests[1].TryGetRangeStart(out long resumedFrom));
        Assert.Equal(partialInfo.PartialBytes, resumedFrom);
    }

    [Fact(Timeout = 15_000)]
    public async Task Redirects_stay_on_https_and_reject_http_downgrade_or_excessive_hops()
    {
        byte[] payload = CreatePayload(32_000);
        await using var server = new LoopbackModelServer((req, stream, ct) =>
        {
            if (req.Path == "/redirect-https")
            {
                return LoopbackModelServer.WriteResponseAsync(
                    stream,
                    302,
                    "Found",
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Location"] = $"https://127.0.0.1:{req.Headers["Host"].Split(':')[1]}/final.bin",
                        ["Content-Length"] = "0",
                    },
                    ReadOnlyMemory<byte>.Empty,
                    cancellationToken: ct);
            }

            if (req.Path == "/redirect-http")
            {
                return LoopbackModelServer.WriteResponseAsync(
                    stream,
                    302,
                    "Found",
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Location"] = $"http://127.0.0.1:{req.Headers["Host"].Split(':')[1]}/final.bin",
                        ["Content-Length"] = "0",
                    },
                    ReadOnlyMemory<byte>.Empty,
                    cancellationToken: ct);
            }

            if (req.Path == "/redirect-loop")
            {
                return LoopbackModelServer.WriteResponseAsync(
                    stream,
                    302,
                    "Found",
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Location"] = "/redirect-loop",
                        ["Content-Length"] = "0",
                    },
                    ReadOnlyMemory<byte>.Empty,
                    cancellationToken: ct);
            }

            return LoopbackModelServer.ServeBytesWithRangeAsync(req, stream, payload, supportRange: true, cancellationToken: ct);
        });

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        var options = new ModelDownloaderOptions { MaxRedirects = 3 };
        using var downloader = new ModelDownloader(
            store,
            server.CreateClientHandler(),
            disposeHandler: true,
            options: options,
            timeProvider: new CatalogTimeProvider(),
            diskSpaceProvider: new FixedDiskSpaceProvider(payload.Length + 64 * 1024 * 1024));

        // 1. HTTPS -> HTTPS redirect succeeds
        ModelCatalogEntry goodRedirect = CreateEntry("redirect-ok", "ok.bin", server.HttpsUrl("/redirect-https"), payload);
        string path = await downloader.DownloadAsync(goodRedirect, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(payload, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));

        // 2. HTTPS -> HTTP downgrade rejected immediately
        ModelCatalogEntry badDowngrade = CreateEntry("redirect-downgrade", "bad.bin", server.HttpsUrl("/redirect-http"), payload);
        var downgradeEx = await Assert.ThrowsAsync<ModelDownloadException>(() =>
            downloader.DownloadAsync(badDowngrade, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(ModelDownloadErrorKind.InsecureUrl, downgradeEx.Kind);
        Assert.False(File.Exists(store.GetPartialPath(badDowngrade)));

        // 3. Redirect loop rejected after MaxRedirects
        ModelCatalogEntry loopEntry = CreateEntry("redirect-loop", "loop.bin", server.HttpsUrl("/redirect-loop"), payload);
        var loopEx = await Assert.ThrowsAsync<ModelDownloadException>(() =>
            downloader.DownloadAsync(loopEntry, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(ModelDownloadErrorKind.TooManyRedirects, loopEx.Kind);
    }

    [Fact(Timeout = 15_000)]
    public async Task Transient_503_retries_with_exponential_backoff_using_injected_TimeProvider()
    {
        byte[] payload = CreatePayload(64_000);
        int calls = 0;
        await using var server = new LoopbackModelServer((req, stream, ct) =>
        {
            int n = Interlocked.Increment(ref calls);
            if (n <= 2)
            {
                return LoopbackModelServer.WriteResponseAsync(
                    stream,
                    503,
                    "Service Unavailable",
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Content-Length"] = "0",
                    },
                    ReadOnlyMemory<byte>.Empty,
                    cancellationToken: ct);
            }

            return LoopbackModelServer.ServeBytesWithRangeAsync(req, stream, payload, supportRange: true, cancellationToken: ct);
        });

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        var clock = new CatalogTimeProvider();
        var options = new ModelDownloaderOptions
        {
            InitialRetryDelay = TimeSpan.FromSeconds(2),
            MaxRetryDelay = TimeSpan.FromSeconds(16),
            MaxRetries = 3,
        };

        using var downloader = new ModelDownloader(
            store,
            server.CreateClientHandler(),
            disposeHandler: true,
            options: options,
            timeProvider: clock,
            diskSpaceProvider: new FixedDiskSpaceProvider(payload.Length + 64 * 1024 * 1024));

        ModelCatalogEntry entry = CreateEntry("retry-503", "retry.bin", server.HttpsUrl(), payload);

        Task<string> task = downloader.DownloadAsync(entry, cancellationToken: TestContext.Current.CancellationToken);

        // First backoff: 2s
        await clock.WaitForActiveTimerWithDelayAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken, task);
        clock.Advance(TimeSpan.FromSeconds(2));

        // Second backoff: 4s
        await clock.WaitForActiveTimerWithDelayAsync(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken, task);
        clock.Advance(TimeSpan.FromSeconds(4));

        string installedPath = await task;
        Assert.Equal(payload, await File.ReadAllBytesAsync(installedPath, TestContext.Current.CancellationToken));
        Assert.Equal(3, server.Requests.Count);
        Assert.Contains(TimeSpan.FromSeconds(2), clock.ScheduledDelays);
        Assert.Contains(TimeSpan.FromSeconds(4), clock.ScheduledDelays);
        Assert.Equal(0, clock.ActiveTimerCount);
    }

    [Fact(Timeout = 15_000)]
    public async Task Licence_store_blocks_download_before_http_until_licence_is_accepted()
    {
        byte[] payload = CreatePayload(16_384);
        await using var server = new LoopbackModelServer((req, stream, ct) =>
            LoopbackModelServer.ServeBytesWithRangeAsync(req, stream, payload, supportRange: true, cancellationToken: ct));

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        var clock = new CatalogTimeProvider();
        var licenceStore = new LicenceAcceptanceStore(new AppSettings(), clock);

        using var downloader = new ModelDownloader(
            store,
            server.CreateClientHandler(),
            disposeHandler: true,
            timeProvider: clock,
            diskSpaceProvider: new FixedDiskSpaceProvider(payload.Length + 64 * 1024 * 1024),
            licenceAcceptanceStore: licenceStore);

        ModelCatalogEntry entry = CreateEntry("licence-gated", "gated.bin", server.HttpsUrl(), payload);

        var ex = await Assert.ThrowsAsync<ModelDownloadException>(() =>
            downloader.DownloadAsync(entry, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(ModelDownloadErrorKind.LicenceNotAccepted, ex.Kind);
        Assert.Empty(server.Requests);

        licenceStore.RecordAcceptance(entry);
        string installed = await downloader.DownloadAsync(entry, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(File.Exists(installed));
        Assert.Single(server.Requests);
    }

    [Fact(Timeout = 15_000)]
    public async Task Progress_reporting_is_throttled_and_computes_smoothed_speed_and_eta()
    {
        // Use a chunked/in-memory handler that advances virtual time deterministically per chunk
        // so we can verify throttling and smoothed speed/ETA without timing flakiness.
        byte[] payload = CreatePayload(400_000);
        var clock = new CatalogTimeProvider();
        using var handler = new SteppedStreamHandler(payload, chunkSize: 10_000, stepDuration: TimeSpan.FromMilliseconds(25), clock);

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        var options = new ModelDownloaderOptions
        {
            ProgressReportInterval = TimeSpan.FromMilliseconds(100),
            DiskSpaceMarginBytes = 0,
        };

        using var downloader = new ModelDownloader(
            store,
            handler,
            disposeHandler: false,
            options: options,
            timeProvider: clock,
            diskSpaceProvider: new FixedDiskSpaceProvider(payload.Length));

        ModelCatalogEntry entry = CreateEntry("progress-model", "progress.bin", "https://example.com/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/progress.bin", payload);
        var events = new List<ModelDownloadProgress>();
        var progress = new SyncProgress(events);

        await downloader.DownloadAsync(entry, progress, TestContext.Current.CancellationToken);

        // 40 chunks over 1000 ms with 100 ms throttle => ~10 Downloading reports, far fewer than 40.
        List<ModelDownloadProgress> downloadingEvents = events.Where(e => e.Phase == ModelDownloadPhase.Downloading).ToList();
        Assert.InRange(downloadingEvents.Count, 5, 15);
        Assert.All(downloadingEvents, e =>
        {
            Assert.True(e.BytesPerSecond > 0);
            Assert.NotNull(e.EstimatedRemaining);
            Assert.True(e.EstimatedRemaining >= TimeSpan.Zero);
        });
        Assert.Equal(0, clock.ActiveTimerCount);
    }

    [Fact(Timeout = 15_000)]
    public async Task Progress_throttle_uses_monotonic_time_when_wall_clock_steps_backwards()
    {
        byte[] payload = CreatePayload(400_000);
        var clock = new CatalogTimeProvider();
        const int ChunkSize = 10_000;
        const int ShiftAfterChunk = 10;
        using var handler = new SteppedStreamHandler(
            payload,
            chunkSize: ChunkSize,
            stepDuration: TimeSpan.FromMilliseconds(25),
            clock,
            onChunk: index =>
            {
                if (index == ShiftAfterChunk)
                {
                    clock.ShiftWallClock(TimeSpan.FromHours(-1));
                }
            });

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        using var downloader = new ModelDownloader(
            store,
            handler,
            disposeHandler: false,
            options: new ModelDownloaderOptions { ProgressReportInterval = TimeSpan.FromMilliseconds(100), DiskSpaceMarginBytes = 0 },
            timeProvider: clock,
            diskSpaceProvider: new FixedDiskSpaceProvider(payload.Length));

        ModelCatalogEntry entry = CreateEntry("clock-step", "clockstep.bin", "https://example.com/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/clockstep.bin", payload);
        var events = new List<ModelDownloadProgress>();

        await downloader.DownloadAsync(entry, new SyncProgress(events), TestContext.Current.CancellationToken);

        // 30 chunks x 25 ms after the step => ~7 reports at a 100 ms throttle; a wall-clock throttle freezes for an hour.
        List<ModelDownloadProgress> afterStep = events
            .Where(e => e.Phase == ModelDownloadPhase.Downloading && e.BytesDownloaded > (ShiftAfterChunk + 1) * ChunkSize)
            .ToList();
        Assert.InRange(afterStep.Count, 5, 10);
        Assert.All(afterStep, e => Assert.True(e.BytesPerSecond > 0));
    }

    [Fact(Timeout = 15_000)]
    public async Task Already_verified_installed_model_skips_network_request()
    {
        byte[] payload = CreatePayload(32_000);
        await using var server = new LoopbackModelServer((req, stream, ct) =>
            LoopbackModelServer.ServeBytesWithRangeAsync(req, stream, payload, supportRange: true, cancellationToken: ct));

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        ModelCatalogEntry entry = CreateEntry("cached-model", "cached.bin", server.HttpsUrl(), payload);

        string finalPath = store.GetModelPath(entry);
        Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
        await File.WriteAllBytesAsync(finalPath, payload, TestContext.Current.CancellationToken);

        using var downloader = new ModelDownloader(
            store,
            server.CreateClientHandler(),
            disposeHandler: true,
            timeProvider: new CatalogTimeProvider(),
            diskSpaceProvider: new FixedDiskSpaceProvider(0));

        string result = await downloader.DownloadAsync(entry, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(finalPath, result);
        Assert.Empty(server.Requests);
    }

    [Fact(Timeout = 15_000)]
    public async Task Defense_in_depth_rejects_auto_redirected_http_response()
    {
        byte[] payload = CreatePayload(8_192);
        using var handler = new DowngradedUriResponseHandler(payload);

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        using var downloader = new ModelDownloader(
            store,
            handler,
            disposeHandler: false,
            timeProvider: new CatalogTimeProvider(),
            diskSpaceProvider: new FixedDiskSpaceProvider(payload.Length + 64 * 1024 * 1024));

        ModelCatalogEntry entry = CreateEntry(
            "downgraded-handler",
            "downgraded.bin",
            "https://example.com/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/downgraded.bin",
            payload);

        var ex = await Assert.ThrowsAsync<ModelDownloadException>(() =>
            downloader.DownloadAsync(entry, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(ModelDownloadErrorKind.InsecureUrl, ex.Kind);
        Assert.False(File.Exists(store.GetPartialPath(entry)));
    }

    [Fact(Timeout = 15_000)]
    public async Task Non_retryable_404_fails_immediately_without_retries()
    {
        byte[] payload = CreatePayload(16_384);
        await using var server = new LoopbackModelServer((req, stream, ct) =>
            LoopbackModelServer.WriteResponseAsync(
                stream,
                404,
                "Not Found",
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Content-Length"] = "0",
                },
                ReadOnlyMemory<byte>.Empty,
                cancellationToken: ct));

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        var clock = new CatalogTimeProvider();
        using var downloader = new ModelDownloader(
            store,
            server.CreateClientHandler(),
            disposeHandler: true,
            timeProvider: clock,
            diskSpaceProvider: new FixedDiskSpaceProvider(payload.Length + 64 * 1024 * 1024));

        ModelCatalogEntry entry = CreateEntry("missing-404", "missing.bin", server.HttpsUrl(), payload);

        var ex = await Assert.ThrowsAsync<ModelDownloadException>(() =>
            downloader.DownloadAsync(entry, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(ModelDownloadErrorKind.HttpError, ex.Kind);
        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
        Assert.Single(server.Requests);
        Assert.Equal(0, clock.ActiveTimerCount);
        Assert.All(clock.ScheduledDelays, delay => Assert.Equal(new ModelDownloaderOptions().ReadTimeout, delay));
    }

    [Fact(Timeout = 15_000)]
    public async Task Retry_after_header_on_429_is_honored_and_clamped_to_MaxRetryDelay()
    {
        byte[] payload = CreatePayload(32_000);
        int calls = 0;
        await using var server = new LoopbackModelServer((req, stream, ct) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                return LoopbackModelServer.WriteResponseAsync(
                    stream,
                    429,
                    "Too Many Requests",
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Retry-After"] = "60",
                        ["Content-Length"] = "0",
                    },
                    ReadOnlyMemory<byte>.Empty,
                    cancellationToken: ct);
            }

            return LoopbackModelServer.ServeBytesWithRangeAsync(req, stream, payload, supportRange: true, cancellationToken: ct);
        });

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        var clock = new CatalogTimeProvider();
        var options = new ModelDownloaderOptions
        {
            InitialRetryDelay = TimeSpan.FromSeconds(1),
            MaxRetryDelay = TimeSpan.FromSeconds(10),
            MaxRetries = 2,
        };

        using var downloader = new ModelDownloader(
            store,
            server.CreateClientHandler(),
            disposeHandler: true,
            options: options,
            timeProvider: clock,
            diskSpaceProvider: new FixedDiskSpaceProvider(payload.Length + 64 * 1024 * 1024));

        ModelCatalogEntry entry = CreateEntry("retry-429", "retry429.bin", server.HttpsUrl(), payload);

        Task<string> task = downloader.DownloadAsync(entry, cancellationToken: TestContext.Current.CancellationToken);

        await clock.WaitForActiveTimerWithDelayAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken, task);
        // Retry-After was 60s, clamped to MaxRetryDelay = 10s.
        Assert.Contains(TimeSpan.FromSeconds(10), clock.ScheduledDelays);
        clock.Advance(TimeSpan.FromSeconds(10));

        string installed = await task;
        Assert.Equal(payload, await File.ReadAllBytesAsync(installed, TestContext.Current.CancellationToken));
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact(Timeout = 15_000)]
    public async Task Resume_preserves_range_header_across_https_redirect()
    {
        byte[] payload = CreatePayload(150_000);
        await using var server = new LoopbackModelServer((req, stream, ct) =>
        {
            if (req.Path == "/redirect")
            {
                return LoopbackModelServer.WriteResponseAsync(
                    stream,
                    302,
                    "Found",
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Location"] = $"https://127.0.0.1:{req.Headers["Host"].Split(':')[1]}/cdn/model.bin?Signature=secret_sig",
                        ["Content-Length"] = "0",
                    },
                    ReadOnlyMemory<byte>.Empty,
                    cancellationToken: ct);
            }

            return LoopbackModelServer.ServeBytesWithRangeAsync(req, stream, payload, supportRange: true, cancellationToken: ct);
        });

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        ModelCatalogEntry entry = CreateEntry("redirect-range", "model.bin", server.HttpsUrl("/redirect"), payload);

        string partPath = store.GetPartialPath(entry);
        Directory.CreateDirectory(Path.GetDirectoryName(partPath)!);
        await File.WriteAllBytesAsync(partPath, payload[..60_000], TestContext.Current.CancellationToken);

        using var downloader = new ModelDownloader(
            store,
            server.CreateClientHandler(),
            disposeHandler: true,
            timeProvider: new CatalogTimeProvider(),
            diskSpaceProvider: new FixedDiskSpaceProvider(payload.Length + 64 * 1024 * 1024));

        string installed = await downloader.DownloadAsync(entry, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(payload, await File.ReadAllBytesAsync(installed, TestContext.Current.CancellationToken));
        Assert.Equal(2, server.Requests.Count);
        Assert.True(server.Requests[1].TryGetRangeStart(out long rangeStart));
        Assert.Equal(60_000L, rangeStart);
    }

    [Fact(Timeout = 15_000)]
    public async Task Stalled_read_times_out_via_injected_TimeProvider_and_surfaces_Timeout()
    {
        byte[] payload = CreatePayload(16_384);
        using var handler = new StalledHandler();

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        var clock = new CatalogTimeProvider();
        var options = new ModelDownloaderOptions
        {
            ReadTimeout = TimeSpan.FromSeconds(5),
            MaxRetries = 0,
            DiskSpaceMarginBytes = 0,
        };

        using var downloader = new ModelDownloader(
            store,
            handler,
            disposeHandler: false,
            options: options,
            timeProvider: clock,
            diskSpaceProvider: new FixedDiskSpaceProvider(payload.Length));

        ModelCatalogEntry entry = CreateEntry(
            "timeout-model",
            "timeout.bin",
            "https://example.com/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/timeout.bin",
            payload);

        Task<string> task = downloader.DownloadAsync(entry, cancellationToken: TestContext.Current.CancellationToken);

        await clock.WaitForActiveTimerWithDelayAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken, task);
        clock.Advance(TimeSpan.FromSeconds(5));

        var ex = await Assert.ThrowsAsync<ModelDownloadException>(() => task);
        Assert.Equal(ModelDownloadErrorKind.Timeout, ex.Kind);
        Assert.Equal(0, clock.ActiveTimerCount);
    }

    [Fact(Timeout = 15_000)]
    public async Task Corrupt_existing_part_and_final_files_are_replaced_cleanly_using_injected_HttpClient()
    {
        byte[] payload = CreatePayload(64_000);
        await using var server = new LoopbackModelServer((req, stream, ct) =>
            LoopbackModelServer.ServeBytesWithRangeAsync(req, stream, payload, supportRange: true, cancellationToken: ct));

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        ModelCatalogEntry entry = CreateEntry("recover-corrupt", "recover.bin", server.HttpsUrl(), payload);

        string finalPath = store.GetModelPath(entry);
        string partPath = store.GetPartialPath(entry);
        Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);

        // Seed corrupt final file (wrong bytes) AND corrupt exact-size .part file.
        byte[] corrupt = (byte[])payload.Clone();
        corrupt[0] ^= 0xFF;
        await File.WriteAllBytesAsync(finalPath, corrupt, TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(partPath, corrupt, TestContext.Current.CancellationToken);

        using var httpClient = new HttpClient(server.CreateClientHandler(), disposeHandler: true);
        using (var downloader = new ModelDownloader(
            store,
            httpClient,
            timeProvider: new CatalogTimeProvider(),
            diskSpaceProvider: new FixedDiskSpaceProvider(payload.Length + 64 * 1024 * 1024)))
        {
            string installed = await downloader.DownloadAsync(entry, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(payload, await File.ReadAllBytesAsync(installed, TestContext.Current.CancellationToken));
            Assert.False(File.Exists(partPath));
        }

        // Caller-owned HttpClient must remain usable after ModelDownloader.Dispose().
        Assert.NotEqual(Timeout.InfiniteTimeSpan, httpClient.Timeout);
    }

    private static byte[] CreatePayload(int length)
    {
        var data = new byte[length];
        for (int i = 0; i < length; i++)
        {
            data[i] = (byte)((i * 131 + 17) & 0xFF);
        }

        return data;
    }

    private static ModelCatalogEntry CreateEntry(string id, string fileName, string url, byte[] payload) => new(
        Id: id,
        Role: ModelRole.Asr,
        FileName: fileName,
        DownloadUrl: url,
        Bytes: payload.Length,
        Sha256: Convert.ToHexStringLower(SHA256.HashData(payload)),
        Licence: "MIT",
        LicenceUrl: "https://spdx.org/licenses/MIT.html",
        Attribution: "Test Authors");

    private sealed class FixedDiskSpaceProvider(long availableBytes) : IDiskSpaceProvider
    {
        public long GetAvailableFreeSpace(string directoryPath) => availableBytes;
    }

    private sealed class SyncProgress(List<ModelDownloadProgress> sink) : IProgress<ModelDownloadProgress>
    {
        public void Report(ModelDownloadProgress value) => sink.Add(value);
    }

    private sealed class DelegateProgress(Action<ModelDownloadProgress> callback) : IProgress<ModelDownloadProgress>
    {
        public void Report(ModelDownloadProgress value) => callback(value);
    }

    private sealed class StalledHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var tcs = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenRegistration reg = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
            return await tcs.Task.ConfigureAwait(false);
        }
    }

    private sealed class DowngradedUriResponseHandler(byte[] payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload),
                RequestMessage = new HttpRequestMessage(HttpMethod.Get, "http://insecure.example.com/downgraded.bin"),
            };
            return Task.FromResult(response);
        }
    }

    private sealed class SteppedStreamHandler(
        byte[] payload,
        int chunkSize,
        TimeSpan stepDuration,
        CatalogTimeProvider clock,
        Action<int>? onChunk = null)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = new StreamContent(new SteppedMemoryStream(payload, chunkSize, stepDuration, clock, onChunk));
            content.Headers.ContentLength = payload.Length;
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = content,
                RequestMessage = request,
            };
            return Task.FromResult(response);
        }

        private sealed class SteppedMemoryStream(
            byte[] payload,
            int chunkSize,
            TimeSpan stepDuration,
            CatalogTimeProvider clock,
            Action<int>? onChunk) : Stream
        {
            private int _position;
            private int _chunkIndex;

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => payload.Length;
            public override long Position { get => _position; set => throw new NotSupportedException(); }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                int remaining = payload.Length - _position;
                if (remaining <= 0)
                {
                    return ValueTask.FromResult(0);
                }

                clock.Advance(stepDuration);
                onChunk?.Invoke(_chunkIndex++);
                int toCopy = Math.Min(Math.Min(buffer.Length, chunkSize), remaining);
                payload.AsSpan(_position, toCopy).CopyTo(buffer.Span);
                _position += toCopy;
                return ValueTask.FromResult(toCopy);
            }

            public override int Read(byte[] buffer, int offset, int count) =>
                ReadAsync(buffer.AsMemory(offset, count)).GetAwaiter().GetResult();

            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
