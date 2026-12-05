using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using SubFloat.Core.Catalog;
using SubFloat.Core.Tests.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Catalog;

/// <summary>Install, concurrency, range-edge-case and local I/O failure behaviour of <see cref="ModelDownloader"/>.</summary>
public sealed class ModelDownloaderRobustnessTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Fact(Timeout = 15_000)]
    public async Task Rename_failing_once_is_retried_on_TimeProvider_and_installs_with_exactly_one_request()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] payload = CreatePayload(300_000);
        await using LoopbackModelServer server = CreateRangeServer(payload);
        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        var clock = new CatalogTimeProvider();
        var files = new FakeFileOperations { MoveFailures = 1 };
        using ModelDownloader downloader = CreateDownloader(store, server, clock, files);
        ModelCatalogEntry entry = CreateEntry("rename-once", "rename.bin", server.HttpsUrl(), payload);

        Task<string> task = downloader.DownloadAsync(entry, cancellationToken: ct);
        TimeSpan firstDelay = TimeSpan.FromMilliseconds(ModelDownloader.InstallRetryDelaysMs[0]);
        await clock.WaitForActiveTimerWithDelayAsync(firstDelay, ct, task);
        clock.Advance(firstDelay);
        string installed = await task.WaitAsync(Bound, ct);

        Assert.Equal(payload, await File.ReadAllBytesAsync(installed, ct));
        Assert.Single(server.Requests);
        Assert.Equal(2, files.MoveAttempts);
        Assert.False(File.Exists(store.GetPartialPath(entry)));
        Assert.Equal(0, clock.ActiveTimerCount);
    }

    [Fact(Timeout = 15_000)]
    public async Task Persistent_rename_failure_keeps_verified_part_and_reports_InstallFailed_then_retry_installs_without_download()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] payload = CreatePayload(300_000);
        await using LoopbackModelServer server = CreateRangeServer(payload);
        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        var clock = new CatalogTimeProvider();
        var files = new FakeFileOperations { MoveFailures = int.MaxValue };
        ModelCatalogEntry entry = CreateEntry("rename-stuck", "stuck.bin", server.HttpsUrl(), payload);

        using (ModelDownloader downloader = CreateDownloader(store, server, clock, files))
        {
            Task<string> task = downloader.DownloadAsync(entry, cancellationToken: ct);
            await AdvanceThroughInstallRetriesAsync(clock, task, ct);

            var ex = await Assert.ThrowsAsync<ModelDownloadException>(() => task.WaitAsync(Bound, ct));
            Assert.Equal(ModelDownloadErrorKind.InstallFailed, ex.Kind);
            Assert.IsAssignableFrom<IOException>(ex.InnerException);
        }

        Assert.Single(server.Requests);
        Assert.Equal(ModelDownloader.InstallRetryDelaysMs.Length + 1, files.MoveAttempts);
        Assert.False(File.Exists(store.GetModelPath(entry)));
        Assert.Equal(payload, await File.ReadAllBytesAsync(store.GetPartialPath(entry), ct));
        Assert.Equal(0, clock.ActiveTimerCount);

        // Once the file is no longer held, the kept verified .part installs without another transfer.
        using (ModelDownloader retry = CreateDownloader(store, server, clock, new FakeFileOperations()))
        {
            string installed = await retry.DownloadAsync(entry, cancellationToken: ct).WaitAsync(Bound, ct);
            Assert.Equal(payload, await File.ReadAllBytesAsync(installed, ct));
        }

        Assert.Single(server.Requests);
        Assert.False(File.Exists(store.GetPartialPath(entry)));
    }

    [Fact(Timeout = 15_000)]
    public async Task Complete_valid_part_with_blocked_final_path_reports_InstallFailed_without_any_request()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] payload = CreatePayload(120_000);
        await using LoopbackModelServer server = CreateRangeServer(payload);
        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        var clock = new CatalogTimeProvider();
        ModelCatalogEntry entry = CreateEntry("blocked-final", "blocked.bin", server.HttpsUrl(), payload);

        // A directory at the final path makes every real rename fail, like a file held open by another process.
        Directory.CreateDirectory(store.GetModelPath(entry));
        await File.WriteAllBytesAsync(store.GetPartialPath(entry), payload, ct);

        using ModelDownloader downloader = CreateDownloader(store, server, clock, files: null);
        Task<string> task = downloader.DownloadAsync(entry, cancellationToken: ct);
        await AdvanceThroughInstallRetriesAsync(clock, task, ct);

        var ex = await Assert.ThrowsAsync<ModelDownloadException>(() => task.WaitAsync(Bound, ct));
        Assert.Equal(ModelDownloadErrorKind.InstallFailed, ex.Kind);
        Assert.Empty(server.Requests);
        Assert.Equal(payload, await File.ReadAllBytesAsync(store.GetPartialPath(entry), ct));
    }

    [Fact(Timeout = 15_000)]
    public async Task Install_flushes_part_to_disk_before_rename()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] payload = CreatePayload(90_000);
        await using LoopbackModelServer server = CreateRangeServer(payload);
        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        var files = new FakeFileOperations();
        using ModelDownloader downloader = CreateDownloader(store, server, new CatalogTimeProvider(), files);
        ModelCatalogEntry entry = CreateEntry("fsync-model", "fsync.bin", server.HttpsUrl(), payload);

        await downloader.DownloadAsync(entry, cancellationToken: ct).WaitAsync(Bound, ct);

        Assert.Equal(["flush:fsync.bin.part", "move:fsync.bin.part"], files.Calls.ToArray());
    }

    [Fact(Timeout = 15_000)]
    public async Task Concurrent_downloads_of_same_entry_share_one_transfer_and_both_report_completion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] payload = CreatePayload(200_000);
        var requestArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackModelServer(async (req, stream, serverCt) =>
        {
            requestArrived.TrySetResult();
            await release.Task.WaitAsync(serverCt);
            await LoopbackModelServer.ServeBytesWithRangeAsync(req, stream, payload, cancellationToken: serverCt);
        });

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        using ModelDownloader downloader = CreateDownloader(store, server, new CatalogTimeProvider(), files: null);
        ModelCatalogEntry entry = CreateEntry("shared-model", "shared.bin", server.HttpsUrl(), payload);
        var first = new QueueProgress();
        var second = new QueueProgress();

        Task<string> t1 = downloader.DownloadAsync(entry, first, ct);
        await requestArrived.Task.WaitAsync(Bound, ct);
        Task<string> t2 = downloader.DownloadAsync(entry, second, ct);
        release.TrySetResult();

        string[] paths = await Task.WhenAll(t1, t2).WaitAsync(Bound, ct);

        Assert.Equal(paths[0], paths[1]);
        Assert.Equal(payload, await File.ReadAllBytesAsync(paths[0], ct));
        Assert.Single(server.Requests);
        Assert.Equal(ModelDownloadPhase.Completed, first.Events.Last().Phase);
        Assert.Equal(ModelDownloadPhase.Completed, second.Events.Last().Phase);
        Assert.Equal(0, downloader.InFlightCount);
    }

    [Fact(Timeout = 15_000)]
    public async Task Cancelling_one_of_two_concurrent_callers_leaves_the_other_download_running()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] payload = CreatePayload(200_000);
        var requestArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackModelServer(async (req, stream, serverCt) =>
        {
            requestArrived.TrySetResult();
            await release.Task.WaitAsync(serverCt);
            await LoopbackModelServer.ServeBytesWithRangeAsync(req, stream, payload, cancellationToken: serverCt);
        });

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        using ModelDownloader downloader = CreateDownloader(store, server, new CatalogTimeProvider(), files: null);
        ModelCatalogEntry entry = CreateEntry("shared-cancel", "sharedcancel.bin", server.HttpsUrl(), payload);

        using var firstCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task<string> t1 = downloader.DownloadAsync(entry, cancellationToken: firstCts.Token);
        await requestArrived.Task.WaitAsync(Bound, ct);
        Task<string> t2 = downloader.DownloadAsync(entry, cancellationToken: ct);

        await firstCts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t1.WaitAsync(Bound, ct));
        release.TrySetResult();

        string installed = await t2.WaitAsync(Bound, ct);
        Assert.Equal(payload, await File.ReadAllBytesAsync(installed, ct));
        Assert.Single(server.Requests);
        Assert.Equal(0, downloader.InFlightCount);
    }

    [Fact(Timeout = 15_000)]
    public async Task Short_206_keeps_part_and_resumes_from_end_of_returned_range()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] payload = CreatePayload(300_000);
        await using var server = new LoopbackModelServer((req, stream, serverCt) =>
        {
            if (req.TryGetRangeStart(out long start) && start == 100_000)
            {
                return LoopbackModelServer.WriteResponseAsync(
                    stream,
                    206,
                    "Partial Content",
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Content-Range"] = $"bytes 100000-149999/{payload.Length}",
                        ["Content-Length"] = "50000",
                    },
                    payload.AsMemory(100_000, 50_000),
                    cancellationToken: serverCt);
            }

            return LoopbackModelServer.ServeBytesWithRangeAsync(req, stream, payload, cancellationToken: serverCt);
        });

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        var clock = new CatalogTimeProvider();
        ModelCatalogEntry entry = CreateEntry("short-range", "short.bin", server.HttpsUrl(), payload);
        await SeedPartAsync(store, entry, payload[..100_000], ct);
        using ModelDownloader downloader = CreateDownloader(store, server, clock, files: null);

        string installed = await downloader.DownloadAsync(entry, cancellationToken: ct).WaitAsync(Bound, ct);

        Assert.Equal(payload, await File.ReadAllBytesAsync(installed, ct));
        Assert.Equal([100_000L, 150_000L], server.Requests.Select(RangeStartOrMinusOne).ToArray());
        Assert.Equal(0, clock.ActiveTimerCount);
    }

    [Fact(Timeout = 15_000)]
    public async Task Range_not_satisfiable_on_resume_falls_back_to_one_full_download()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] payload = CreatePayload(150_000);
        await using var server = new LoopbackModelServer((req, stream, serverCt) =>
        {
            if (req.TryGetRangeStart(out _))
            {
                return LoopbackModelServer.WriteResponseAsync(
                    stream,
                    416,
                    "Range Not Satisfiable",
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Content-Range"] = $"bytes */{payload.Length}",
                        ["Content-Length"] = "0",
                    },
                    ReadOnlyMemory<byte>.Empty,
                    cancellationToken: serverCt);
            }

            return LoopbackModelServer.ServeBytesWithRangeAsync(req, stream, payload, supportRange: false, cancellationToken: serverCt);
        });

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        ModelCatalogEntry entry = CreateEntry("range-416", "r416.bin", server.HttpsUrl(), payload);
        await SeedPartAsync(store, entry, payload[..50_000], ct);
        using ModelDownloader downloader = CreateDownloader(store, server, new CatalogTimeProvider(), files: null);

        string installed = await downloader.DownloadAsync(entry, cancellationToken: ct).WaitAsync(Bound, ct);

        Assert.Equal(payload, await File.ReadAllBytesAsync(installed, ct));
        Assert.Equal([50_000L, -1L], server.Requests.Select(RangeStartOrMinusOne).ToArray());
    }

    [Fact(Timeout = 15_000)]
    public async Task Partial_content_with_wrong_range_start_restarts_from_zero()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] payload = CreatePayload(150_000);
        await using var server = new LoopbackModelServer((req, stream, serverCt) =>
        {
            if (req.TryGetRangeStart(out _))
            {
                return LoopbackModelServer.WriteResponseAsync(
                    stream,
                    206,
                    "Partial Content",
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Content-Range"] = $"bytes 0-{payload.Length - 1}/{payload.Length}",
                        ["Content-Length"] = payload.Length.ToString(CultureInfo.InvariantCulture),
                    },
                    payload,
                    cancellationToken: serverCt);
            }

            return LoopbackModelServer.ServeBytesWithRangeAsync(req, stream, payload, supportRange: false, cancellationToken: serverCt);
        });

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        ModelCatalogEntry entry = CreateEntry("range-start", "rstart.bin", server.HttpsUrl(), payload);
        await SeedPartAsync(store, entry, payload[..50_000], ct);
        using ModelDownloader downloader = CreateDownloader(store, server, new CatalogTimeProvider(), files: null);

        string installed = await downloader.DownloadAsync(entry, cancellationToken: ct).WaitAsync(Bound, ct);

        Assert.Equal(payload, await File.ReadAllBytesAsync(installed, ct));
        Assert.Equal([50_000L, -1L], server.Requests.Select(RangeStartOrMinusOne).ToArray());
    }

    [Fact(Timeout = 15_000)]
    public async Task Disk_full_during_write_fails_fast_with_DiskFull_and_keeps_resumable_part()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] payload = CreatePayload(250_000);
        await using LoopbackModelServer server = CreateRangeServer(payload);
        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        var clock = new CatalogTimeProvider();
        var files = new FakeFileOperations { DiskFullAfterBytes = 100_000 };
        using ModelDownloader downloader = CreateDownloader(store, server, clock, files);
        ModelCatalogEntry entry = CreateEntry("disk-full", "full.bin", server.HttpsUrl(), payload);

        var ex = await Assert.ThrowsAsync<ModelDownloadException>(() =>
            downloader.DownloadAsync(entry, cancellationToken: ct).WaitAsync(Bound, ct));

        Assert.Equal(ModelDownloadErrorKind.DiskFull, ex.Kind);
        Assert.Single(server.Requests);
        Assert.False(File.Exists(store.GetModelPath(entry)));
        long partBytes = new FileInfo(store.GetPartialPath(entry)).Length;
        Assert.InRange(partBytes, 1, 100_000);
        Assert.Equal(0, clock.ActiveTimerCount);
    }

    [Fact(Timeout = 15_000)]
    public async Task Unknown_free_space_skips_precheck_and_still_downloads()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] payload = CreatePayload(60_000);
        await using LoopbackModelServer server = CreateRangeServer(payload);
        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        using var downloader = new ModelDownloader(
            store,
            server.CreateClientHandler(),
            disposeHandler: true,
            timeProvider: new CatalogTimeProvider(),
            diskSpaceProvider: new ThrowingDiskSpaceProvider());
        ModelCatalogEntry entry = CreateEntry("unc-share", "unc.bin", server.HttpsUrl(), payload);

        string installed = await downloader.DownloadAsync(entry, cancellationToken: ct).WaitAsync(Bound, ct);

        Assert.Equal(payload, await File.ReadAllBytesAsync(installed, ct));
    }

    [Fact(Timeout = 15_000)]
    public async Task Verifying_phase_reports_hashing_progress_while_rehashing_complete_part()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] payload = CreatePayload(400_000);
        await using LoopbackModelServer server = CreateRangeServer(payload);
        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        ModelCatalogEntry entry = CreateEntry("verify-progress", "verify.bin", server.HttpsUrl(), payload);
        await SeedPartAsync(store, entry, payload, ct);
        using var downloader = new ModelDownloader(
            store,
            server.CreateClientHandler(),
            disposeHandler: true,
            options: new ModelDownloaderOptions { ProgressReportInterval = TimeSpan.Zero },
            timeProvider: new CatalogTimeProvider(),
            diskSpaceProvider: new FixedDiskSpaceProvider(long.MaxValue));
        var progress = new QueueProgress();

        await downloader.DownloadAsync(entry, progress, ct).WaitAsync(Bound, ct);

        long[] verified = progress.Events.Where(e => e.Phase == ModelDownloadPhase.Verifying).Select(e => e.BytesDownloaded).ToArray();
        Assert.True(verified.Length >= 3, $"expected hashing progress, got {verified.Length} Verifying reports");
        Assert.True(verified[0] < payload.Length);
        Assert.Equal(payload.Length, verified[^1]);
        Assert.Equal(verified.Order().ToArray(), verified);
        Assert.Equal(ModelDownloadPhase.Completed, progress.Events.Last().Phase);
        Assert.Empty(server.Requests);
    }

    [Fact(Timeout = 15_000)]
    public async Task ReadTimeout_timer_callback_firing_after_dispose_does_not_throw_ObjectDisposedException()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] payload = CreatePayload(120_000);
        await using LoopbackModelServer server = CreateRangeServer(payload);
        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        var lateTimerClock = new PostDisposeCallbackTimeProvider();

        using var downloader = new ModelDownloader(
            store,
            server.CreateClientHandler(),
            disposeHandler: true,
            options: new ModelDownloaderOptions { ReadTimeout = TimeSpan.FromSeconds(5) },
            timeProvider: lateTimerClock,
            diskSpaceProvider: new FixedDiskSpaceProvider(long.MaxValue));

        ModelCatalogEntry entry = CreateEntry("late-timer", "late.bin", server.HttpsUrl(), payload);

        string installed = await downloader.DownloadAsync(entry, cancellationToken: ct).WaitAsync(Bound, ct);
        Assert.Equal(payload, await File.ReadAllBytesAsync(installed, ct));
        Assert.True(lateTimerClock.CapturedTimerCount > 0);

        // Simulate a ThreadPool timer callback dispatched just as StreamResponseToPartAsync disposed readCts.
        Exception? callbackException = Record.Exception(() => lateTimerClock.FireAllCapturedCallbacks());
        Assert.Null(callbackException);
    }

    [Fact(Timeout = 15_000)]
    public async Task Late_single_flight_joiner_during_completed_callback_still_receives_Completed_event()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] payload = CreatePayload(100_000);
        await using LoopbackModelServer server = CreateRangeServer(payload);
        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        using ModelDownloader downloader = CreateDownloader(store, server, new CatalogTimeProvider(), files: null);
        ModelCatalogEntry entry = CreateEntry("late-joiner", "join.bin", server.HttpsUrl(), payload);

        var firstCompletedReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new BlockingCompletedProgress(firstCompletedReached, releaseFirstCompleted);
        var second = new QueueProgress();

        Task<string> t1 = downloader.DownloadAsync(entry, first, ct);
        await firstCompletedReached.Task.WaitAsync(Bound, ct);

        // Caller 2 joins synchronously under _inFlightGate while caller 1 is inside its Completed callback
        // (before RunFlightAsync's finally removes the flight from _inFlight).
        Task<string> t2 = downloader.DownloadAsync(entry, second, ct);

        releaseFirstCompleted.TrySetResult();

        string[] paths = await Task.WhenAll(t1, t2).WaitAsync(Bound, ct);
        Assert.Equal(paths[0], paths[1]);
        Assert.Single(server.Requests);
        Assert.Contains(second.Events, e => e.Phase == ModelDownloadPhase.Completed && e.BytesDownloaded == payload.Length);
        Assert.Equal(0, downloader.InFlightCount);
    }

    [Fact(Timeout = 15_000)]
    public async Task Dispose_cancels_in_flight_backoff_transfer_without_ObjectDisposedException()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] payload = CreatePayload(60_000);
        await using var server = new LoopbackModelServer((req, stream, serverCt) =>
            LoopbackModelServer.WriteResponseAsync(
                stream,
                503,
                "Service Unavailable",
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Content-Length"] = "0" },
                ReadOnlyMemory<byte>.Empty,
                cancellationToken: serverCt));

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        var clock = new CatalogTimeProvider();
        var downloader = new ModelDownloader(
            store,
            server.CreateClientHandler(),
            disposeHandler: true,
            options: new ModelDownloaderOptions
            {
                InitialRetryDelay = TimeSpan.FromSeconds(1),
                MaxRetries = 3,
            },
            timeProvider: clock,
            diskSpaceProvider: new FixedDiskSpaceProvider(long.MaxValue));

        ModelCatalogEntry entry = CreateEntry("dispose-backoff", "backoff.bin", server.HttpsUrl(), payload);
        Task<string> downloadTask = downloader.DownloadAsync(entry, cancellationToken: ct);

        await clock.WaitForActiveTimerWithDelayAsync(TimeSpan.FromSeconds(1), ct, downloadTask);

        downloader.Dispose();

        Exception ex = await Assert.ThrowsAnyAsync<Exception>(() => downloadTask.WaitAsync(Bound, ct));
        Assert.IsAssignableFrom<OperationCanceledException>(ex);
        Assert.IsNotType<ObjectDisposedException>(ex);
        Assert.Equal(0, clock.ActiveTimerCount);
        Assert.Equal(0, downloader.InFlightCount);
    }

    private static async Task AdvanceThroughInstallRetriesAsync(CatalogTimeProvider clock, Task observed, CancellationToken ct)
    {
        foreach (int delayMs in ModelDownloader.InstallRetryDelaysMs)
        {
            TimeSpan delay = TimeSpan.FromMilliseconds(delayMs);
            await clock.WaitForActiveTimerWithDelayAsync(delay, ct, observed);
            clock.Advance(delay);
        }
    }

    private static LoopbackModelServer CreateRangeServer(byte[] payload) =>
        new((req, stream, ct) => LoopbackModelServer.ServeBytesWithRangeAsync(req, stream, payload, cancellationToken: ct));

    private static ModelDownloader CreateDownloader(
        ModelStore store,
        LoopbackModelServer server,
        CatalogTimeProvider clock,
        FakeFileOperations? files)
    {
        return new ModelDownloader(
            store,
            server.CreateClientHandler(),
            disposeHandler: true,
            timeProvider: clock,
            diskSpaceProvider: new FixedDiskSpaceProvider(long.MaxValue))
        {
            FileOperations = files ?? (IModelFileOperations)ModelFileOperations.Instance,
        };
    }

    private static async Task SeedPartAsync(ModelStore store, ModelCatalogEntry entry, byte[] bytes, CancellationToken ct)
    {
        string partPath = store.GetPartialPath(entry);
        Directory.CreateDirectory(Path.GetDirectoryName(partPath)!);
        await File.WriteAllBytesAsync(partPath, bytes, ct);
    }

    private static long RangeStartOrMinusOne(RecordedHttpRequest request) =>
        request.TryGetRangeStart(out long start) ? start : -1L;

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

    private sealed class ThrowingDiskSpaceProvider : IDiskSpaceProvider
    {
        public long GetAvailableFreeSpace(string directoryPath) =>
            throw new ArgumentException("The drive name does not exist or is a UNC root.", nameof(directoryPath));
    }

    private sealed class QueueProgress : IProgress<ModelDownloadProgress>
    {
        public ConcurrentQueue<ModelDownloadProgress> Events { get; } = new();

        public void Report(ModelDownloadProgress value) => Events.Enqueue(value);
    }

    private sealed class BlockingCompletedProgress(
        TaskCompletionSource completedReached,
        TaskCompletionSource releaseCompleted) : IProgress<ModelDownloadProgress>
    {
        public void Report(ModelDownloadProgress value)
        {
            if (value.Phase == ModelDownloadPhase.Completed)
            {
                completedReached.TrySetResult();
                releaseCompleted.Task.Wait(TimeSpan.FromSeconds(5));
            }
        }
    }

    private sealed class PostDisposeCallbackTimeProvider : TimeProvider
    {
        private readonly ConcurrentQueue<(TimerCallback Callback, object? State)> _captured = new();

        public int CapturedTimerCount => _captured.Count;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _captured.Enqueue((callback, state));
            return new NoOpTimer();
        }

        public void FireAllCapturedCallbacks()
        {
            foreach ((TimerCallback callback, object? state) in _captured)
            {
                callback(state);
            }
        }

        private sealed class NoOpTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
