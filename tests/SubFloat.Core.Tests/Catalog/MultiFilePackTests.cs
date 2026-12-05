using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using SubFloat.Core.Catalog;
using SubFloat.Core.Tests.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Catalog;

/// <summary>
/// End-to-end, validation, store, and robustness tests for multi-file model packs (CTranslate2 Opus-MT)
/// and explicitly unpublished catalog entries.
/// </summary>
public sealed class MultiFilePackTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
    private const string PinnedRevision = "989c9fb9ec0123456789abcdef0123456789abcd";
    private const string ValidSha = "be07e048e1e599ad46341c8d2a135645097a538221678b7acdd1b1919c6e1b21";

    [Fact(Timeout = 15_000)]
    public async Task Three_file_pack_downloads_and_publishes_atomically_with_manifest()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] modelBytes = CreatePayload(180_000, seed: 11);
        byte[] configBytes = CreatePayload(2_048, seed: 23);
        byte[] spmBytes = CreatePayload(65_000, seed: 37);

        var filesByPath = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [$"/resolve/{PinnedRevision}/model.bin"] = modelBytes,
            [$"/resolve/{PinnedRevision}/config.json"] = configBytes,
            [$"/resolve/{PinnedRevision}/source.spm"] = spmBytes,
        };

        await using LoopbackModelServer server = CreateMultiFileServer(filesByPath);
        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        var clock = new CatalogTimeProvider();
        var filesOps = new FakeFileOperations();
        using ModelDownloader downloader = CreateDownloader(store, server, clock, filesOps);

        ModelCatalogEntry pack = CreateThreeFilePack("opus-pack-ok", server, modelBytes, configBytes, spmBytes);

        string installedDir = await downloader.DownloadAsync(pack, cancellationToken: ct).WaitAsync(Bound, ct);

        Assert.Equal(store.GetModelDirectory(pack), installedDir);
        Assert.Equal(store.GetModelPath(pack), installedDir);
        Assert.True(Directory.Exists(installedDir));
        Assert.False(Directory.Exists(store.GetStagingDirectory(pack)));

        Assert.Equal(modelBytes, await File.ReadAllBytesAsync(store.GetPackFilePath(pack, "model.bin"), ct));
        Assert.Equal(configBytes, await File.ReadAllBytesAsync(store.GetPackFilePath(pack, "config.json"), ct));
        Assert.Equal(spmBytes, await File.ReadAllBytesAsync(store.GetPackFilePath(pack, "source.spm"), ct));

        string manifestPath = store.GetManifestPath(pack);
        Assert.True(File.Exists(manifestPath));
        using JsonDocument manifestDoc = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath, ct));
        Assert.Equal("opus-pack-ok", manifestDoc.RootElement.GetProperty("modelId").GetString());
        Assert.Equal(3, manifestDoc.RootElement.GetProperty("files").GetArrayLength());

        // Manifest is written and flushed before the atomic directory move.
        string[] ops = filesOps.Calls.ToArray();
        int manifestMoveIdx = Array.FindLastIndex(ops, c => c.StartsWith("move:", StringComparison.Ordinal));
        int dirMoveIdx = Array.FindLastIndex(ops, c => c.StartsWith("movedir:", StringComparison.Ordinal));
        Assert.True(manifestMoveIdx >= 0 && dirMoveIdx > manifestMoveIdx);

        ModelInstallInfo cheapInfo = store.GetInstallInfo(pack);
        Assert.Equal(ModelInstallState.Installed, cheapInfo.State);
        Assert.True(cheapInfo.IsInstalled);
        Assert.Equal(pack.TotalBytes, cheapInfo.ExpectedBytes);
        Assert.Equal(pack.TotalBytes, cheapInfo.ExistingBytes);

        ModelInstallInfo verifiedInfo = await store.VerifyAsync(pack, ct).WaitAsync(Bound, ct);
        Assert.Equal(ModelInstallState.Verified, verifiedInfo.State);
        Assert.True(verifiedInfo.IsInstalled);

        Assert.Equal(3, server.Requests.Count);
        Assert.Equal(0, clock.ActiveTimerCount);
        Assert.Equal(0, downloader.InFlightCount);
    }

    [Fact(Timeout = 15_000)]
    public async Task Corrupt_file_in_pack_fails_with_HashMismatch_publishes_nothing_and_keeps_verified_files_in_staging()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] file1 = CreatePayload(95_000, seed: 1);
        byte[] file2Good = CreatePayload(40_000, seed: 2);
        byte[] file2Corrupt = (byte[])file2Good.Clone();
        file2Corrupt[^1] ^= 0xFF;
        byte[] file3 = CreatePayload(20_000, seed: 3);

        bool serveCorruptFile2 = true;
        await using var server = new LoopbackModelServer((req, stream, serverCt) =>
        {
            byte[] payload = req.Path switch
            {
                $"/resolve/{PinnedRevision}/model.bin" => file1,
                $"/resolve/{PinnedRevision}/config.json" => serveCorruptFile2 ? file2Corrupt : file2Good,
                $"/resolve/{PinnedRevision}/source.spm" => file3,
                _ => throw new InvalidOperationException($"Unexpected path {req.Path}"),
            };
            return LoopbackModelServer.ServeBytesWithRangeAsync(req, stream, payload, cancellationToken: serverCt);
        });

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        var clock = new CatalogTimeProvider();
        using ModelDownloader downloader = CreateDownloader(store, server, clock);

        ModelCatalogEntry pack = CreateThreeFilePack("opus-pack-corrupt", server, file1, file2Good, file3);

        var ex = await Assert.ThrowsAsync<ModelDownloadException>(() =>
            downloader.DownloadAsync(pack, cancellationToken: ct).WaitAsync(Bound, ct));
        Assert.Equal(ModelDownloadErrorKind.HashMismatch, ex.Kind);

        // Nothing published; verified file 1 kept in staging; corrupt file 2 part deleted.
        Assert.False(Directory.Exists(store.GetModelDirectory(pack)));
        Assert.False(store.GetInstallInfo(pack).IsInstalled);
        Assert.Equal(ModelInstallState.Partial, store.GetInstallInfo(pack).State);

        string stagingDir = store.GetStagingDirectory(pack);
        Assert.True(File.Exists(Path.Combine(stagingDir, "model.bin")));
        Assert.Equal(file1, await File.ReadAllBytesAsync(Path.Combine(stagingDir, "model.bin"), ct));
        Assert.False(File.Exists(Path.Combine(stagingDir, "config.json")));
        Assert.False(File.Exists(Path.Combine(stagingDir, "config.json.part")));

        // Fix file 2 on server and retry: file 1 must NOT be downloaded again.
        int requestsBeforeRetry = server.Requests.Count;
        serveCorruptFile2 = false;

        string installedDir = await downloader.DownloadAsync(pack, cancellationToken: ct).WaitAsync(Bound, ct);
        Assert.Equal(store.GetModelDirectory(pack), installedDir);
        Assert.True(store.GetInstallInfo(pack).IsInstalled);

        string[] retryPaths = server.Requests.Skip(requestsBeforeRetry).Select(r => r.Path).ToArray();
        Assert.Equal(
            [$"/resolve/{PinnedRevision}/config.json", $"/resolve/{PinnedRevision}/source.spm"],
            retryPaths);
    }

    [Fact(Timeout = 15_000)]
    public async Task Cancel_after_file_two_keeps_staging_and_resume_downloads_only_remaining_files()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] file1 = CreatePayload(90_000, seed: 5);
        byte[] file2 = CreatePayload(50_000, seed: 6);
        byte[] file3 = CreatePayload(70_000, seed: 7);

        var file3Reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFile3 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int file3Requests = 0;

        await using var server = new LoopbackModelServer(async (req, stream, serverCt) =>
        {
            if (req.Path == $"/resolve/{PinnedRevision}/source.spm"
                && Interlocked.Increment(ref file3Requests) == 1)
            {
                file3Reached.TrySetResult();
                await releaseFile3.Task.WaitAsync(serverCt);
                return;
            }

            byte[] payload = req.Path switch
            {
                $"/resolve/{PinnedRevision}/model.bin" => file1,
                $"/resolve/{PinnedRevision}/config.json" => file2,
                $"/resolve/{PinnedRevision}/source.spm" => file3,
                _ => throw new InvalidOperationException($"Unexpected path {req.Path}"),
            };
            await LoopbackModelServer.ServeBytesWithRangeAsync(req, stream, payload, cancellationToken: serverCt);
        });

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        var clock = new CatalogTimeProvider();
        using ModelDownloader downloader = CreateDownloader(store, server, clock);

        ModelCatalogEntry pack = CreateThreeFilePack("opus-pack-cancel", server, file1, file2, file3);

        using var firstCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task<string> firstDownload = downloader.DownloadAsync(pack, cancellationToken: firstCts.Token);
        await file3Reached.Task.WaitAsync(Bound, ct);
        await firstCts.CancelAsync();
        releaseFile3.TrySetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstDownload.WaitAsync(Bound, ct));

        Assert.False(Directory.Exists(store.GetModelDirectory(pack)));
        Assert.Equal(ModelInstallState.Partial, store.GetInstallInfo(pack).State);
        Assert.False(store.GetInstallInfo(pack).IsInstalled);

        string stagingDir = store.GetStagingDirectory(pack);
        Assert.True(File.Exists(Path.Combine(stagingDir, "model.bin")));
        Assert.True(File.Exists(Path.Combine(stagingDir, "config.json")));

        int requestsAfterCancel = server.Requests.Count;

        string installedDir = await downloader.DownloadAsync(pack, cancellationToken: ct).WaitAsync(Bound, ct);
        Assert.Equal(store.GetModelDirectory(pack), installedDir);
        Assert.Equal(ModelInstallState.Verified, (await store.VerifyAsync(pack, ct).WaitAsync(Bound, ct)).State);

        string[] resumePaths = server.Requests.Skip(requestsAfterCancel).Select(r => r.Path).ToArray();
        Assert.Equal([$"/resolve/{PinnedRevision}/source.spm"], resumePaths);
        Assert.DoesNotContain(resumePaths, p => p.EndsWith("model.bin", StringComparison.Ordinal));
        Assert.DoesNotContain(resumePaths, p => p.EndsWith("config.json", StringComparison.Ordinal));
    }

    [Fact(Timeout = 15_000)]
    public async Task Half_installed_pack_directory_without_manifest_or_missing_file_is_never_reported_installed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] file1 = CreatePayload(10_000, seed: 1);
        byte[] file2 = CreatePayload(4_000, seed: 2);
        byte[] file3 = CreatePayload(8_000, seed: 3);

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        ModelCatalogEntry pack = CreateStaticThreeFilePack("opus-half", file1, file2, file3);
        string finalDir = store.GetModelDirectory(pack);
        Directory.CreateDirectory(finalDir);

        // Case 1: Only 2 of 3 files, no manifest.
        await File.WriteAllBytesAsync(Path.Combine(finalDir, "model.bin"), file1, ct);
        await File.WriteAllBytesAsync(Path.Combine(finalDir, "config.json"), file2, ct);
        Assert.Equal(ModelInstallState.Corrupt, store.GetInstallInfo(pack).State);
        Assert.False(store.GetInstallInfo(pack).IsInstalled);
        Assert.Equal(ModelInstallState.Corrupt, (await store.VerifyAsync(pack, ct)).State);

        // Case 2: All 3 files present, still no manifest.
        await File.WriteAllBytesAsync(Path.Combine(finalDir, "source.spm"), file3, ct);
        Assert.Equal(ModelInstallState.Corrupt, store.GetInstallInfo(pack).State);
        Assert.False(store.GetInstallInfo(pack).IsInstalled);

        // Case 3: Valid manifest written, then file 3 removed -> Corrupt.
        await WriteManifestAsync(store.GetManifestPath(pack), pack, ct);
        Assert.Equal(ModelInstallState.Installed, store.GetInstallInfo(pack).State);
        File.Delete(Path.Combine(finalDir, "source.spm"));
        Assert.Equal(ModelInstallState.Corrupt, store.GetInstallInfo(pack).State);
        Assert.False(store.GetInstallInfo(pack).IsInstalled);

        // Case 4: File 3 restored with wrong size -> Corrupt on cheap check.
        await File.WriteAllBytesAsync(Path.Combine(finalDir, "source.spm"), file3[..100], ct);
        Assert.Equal(ModelInstallState.Corrupt, store.GetInstallInfo(pack).State);
        Assert.False(store.GetInstallInfo(pack).IsInstalled);

        // Case 5: File 3 exact size but flipped bit -> cheap check reports Installed, VerifyAsync reports Corrupt.
        byte[] badHashFile3 = (byte[])file3.Clone();
        badHashFile3[^1] ^= 0x01;
        await File.WriteAllBytesAsync(Path.Combine(finalDir, "source.spm"), badHashFile3, ct);
        Assert.Equal(ModelInstallState.Installed, store.GetInstallInfo(pack).State);
        ModelInstallInfo verified = await store.VerifyAsync(pack, ct);
        Assert.Equal(ModelInstallState.Corrupt, verified.State);
        Assert.False(verified.IsInstalled);
    }

    [Theory]
    [InlineData("../escape.bin")]
    [InlineData("sub/model.bin")]
    [InlineData("sub\\model.bin")]
    [InlineData("a..b.bin")]
    [InlineData("model.bin.part")]
    [InlineData("model.bin.PART")]
    [InlineData("CON")]
    [InlineData("aux.json")]
    [InlineData("NUL.spm")]
    [InlineData(".subfloat-manifest.json")]
    [InlineData("trailing.")]
    [InlineData("model.bin\n")]
    [InlineData("")]
    public void Validator_rejects_hostile_file_names_in_multi_file_pack(string hostileName)
    {
        ModelCatalogEntry pack = ModelCatalogEntry.CreatePack(
            id: "hostile-pack",
            role: ModelRole.Translation,
            files:
            [
                new ModelCatalogFile(
                    hostileName,
                    $"https://example.com/resolve/{PinnedRevision}/file.bin",
                    1024,
                    ValidSha),
            ],
            licence: "Apache-2.0",
            licenceUrl: "https://spdx.org/licenses/Apache-2.0.html",
            attribution: "Test Authors");

        Assert.NotEmpty(ModelCatalogValidator.ValidateEntry(pack));
    }

    [Fact]
    public void Validator_rejects_duplicate_names_unpinned_urls_oversized_packs_empty_published_files_and_bad_licences()
    {
        string pinnedUrl = $"https://example.com/resolve/{PinnedRevision}/a.bin";

        // Duplicate file names (case-insensitive for Windows safety).
        ModelCatalogEntry duplicateCase = ModelCatalogEntry.CreatePack(
            id: "dup-pack",
            role: ModelRole.Translation,
            files:
            [
                new ModelCatalogFile("model.bin", pinnedUrl, 1024, ValidSha),
                new ModelCatalogFile("Model.bin", pinnedUrl, 1024, ValidSha),
            ],
            licence: "Apache-2.0",
            licenceUrl: "https://spdx.org/licenses/Apache-2.0.html",
            attribution: "Test Authors");
        Assert.NotEmpty(ModelCatalogValidator.ValidateEntry(duplicateCase));

        // Unpinned revision URL.
        ModelCatalogEntry floatingUrl = ModelCatalogEntry.CreatePack(
            id: "floating-pack",
            role: ModelRole.Translation,
            files: [new ModelCatalogFile("model.bin", "https://huggingface.co/org/repo/resolve/main/model.bin", 1024, ValidSha)],
            licence: "Apache-2.0",
            licenceUrl: "https://spdx.org/licenses/Apache-2.0.html",
            attribution: "Test Authors");
        Assert.NotEmpty(ModelCatalogValidator.ValidateEntry(floatingUrl));

        // Per-file byte cap exceeded.
        ModelCatalogEntry oversizedFile = ModelCatalogEntry.CreatePack(
            id: "oversized-file-pack",
            role: ModelRole.Translation,
            files: [new ModelCatalogFile("model.bin", pinnedUrl, ModelCatalogValidator.MaxFileBytes + 1, ValidSha)],
            licence: "Apache-2.0",
            licenceUrl: "https://spdx.org/licenses/Apache-2.0.html",
            attribution: "Test Authors");
        Assert.NotEmpty(ModelCatalogValidator.ValidateEntry(oversizedFile));

        // Per-pack aggregate byte cap exceeded (3 * 12 GiB = 36 GiB > 32 GiB).
        long twelveGiB = 12L * 1024 * 1024 * 1024;
        ModelCatalogEntry oversizedPack = ModelCatalogEntry.CreatePack(
            id: "oversized-pack",
            role: ModelRole.Translation,
            files:
            [
                new ModelCatalogFile("part1.bin", pinnedUrl, twelveGiB, ValidSha),
                new ModelCatalogFile("part2.bin", pinnedUrl, twelveGiB, ValidSha),
                new ModelCatalogFile("part3.bin", pinnedUrl, twelveGiB, ValidSha),
            ],
            licence: "Apache-2.0",
            licenceUrl: "https://spdx.org/licenses/Apache-2.0.html",
            attribution: "Test Authors");
        Assert.NotEmpty(ModelCatalogValidator.ValidateEntry(oversizedPack));

        // Too many files (> MaxFilesPerPack).
        ModelCatalogFile[] tooMany = Enumerable.Range(0, ModelCatalogValidator.MaxFilesPerPack + 1)
            .Select(i => new ModelCatalogFile($"f{i}.bin", pinnedUrl, 16, ValidSha))
            .ToArray();
        ModelCatalogEntry tooManyFiles = ModelCatalogEntry.CreatePack(
            id: "too-many-files",
            role: ModelRole.Translation,
            files: tooMany,
            licence: "Apache-2.0",
            licenceUrl: "https://spdx.org/licenses/Apache-2.0.html",
            attribution: "Test Authors");
        Assert.NotEmpty(ModelCatalogValidator.ValidateEntry(tooManyFiles));

        // Empty file list on a Published entry is rejected.
        ModelCatalogEntry emptyPublished = ModelCatalogEntry.CreatePack(
            id: "empty-published",
            role: ModelRole.Translation,
            files: [],
            licence: "Apache-2.0",
            licenceUrl: "https://spdx.org/licenses/Apache-2.0.html",
            attribution: "Test Authors");
        Assert.NotEmpty(ModelCatalogValidator.ValidateEntry(emptyPublished));

        // CC-BY-4.0 requires attribution text; non-commercial rejected.
        ModelCatalogEntry ccByNoAttr = ModelCatalogEntry.CreatePack(
            id: "ccby-no-attr",
            role: ModelRole.Translation,
            files: [new ModelCatalogFile("model.bin", pinnedUrl, 1024, ValidSha)],
            licence: "CC-BY-4.0",
            licenceUrl: "https://spdx.org/licenses/CC-BY-4.0.html",
            attribution: "   ");
        Assert.NotEmpty(ModelCatalogValidator.ValidateEntry(ccByNoAttr));

        ModelCatalogEntry nonCommercial = ModelCatalogEntry.CreatePack(
            id: "nc-pack",
            role: ModelRole.Translation,
            files: [new ModelCatalogFile("model.bin", pinnedUrl, 1024, ValidSha)],
            licence: "CC-BY-NC-4.0",
            licenceUrl: "https://spdx.org/licenses/CC-BY-NC-4.0.html",
            attribution: "Some Author");
        Assert.NotEmpty(ModelCatalogValidator.ValidateEntry(nonCommercial));
    }

    [Fact(Timeout = 15_000)]
    public async Task Unpublished_entry_is_refused_with_NotPublished_and_default_only_activates_when_published()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // Synthetic unpublished default: the embedded catalog no longer carries unpublished entries, but the code path
        // must stay covered for future packs that are cataloged before they are hosted.
        string unpublishedJson = """
        {
          "entries": [
            {
              "id": "opus-mt-xx-yy",
              "role": "Translation",
              "publicationState": "Unpublished",
              "files": [],
              "upstreamSource": "Helsinki-NLP/opus-mt-xx-yy@989c9fb9ec",
              "conversionNote": "Convert locally to CTranslate2 int8; awaiting hosted URLs and SHA-256 hashes.",
              "licence": "Apache-2.0",
              "licenceUrl": "https://spdx.org/licenses/Apache-2.0.html",
              "attribution": "Helsinki-NLP OPUS-MT xx-yy (Apache-2.0)",
              "isDefault": true
            }
          ]
        }
        """;
        ModelCatalog unpublishedCatalog = ModelCatalog.LoadFromJson(unpublishedJson);

        // While the default pack is Unpublished, GetDefault(Translation) returns null.
        Assert.Null(unpublishedCatalog.GetDefault(ModelRole.Translation));

        ModelCatalogEntry pending = unpublishedCatalog.GetRequired("opus-mt-xx-yy");
        Assert.Equal(
            ModelCatalogEntry.CreateUnpublished(
                id: "opus-mt-xx-yy",
                role: ModelRole.Translation,
                upstreamSource: "Helsinki-NLP/opus-mt-xx-yy@989c9fb9ec",
                conversionNote: "Convert locally to CTranslate2 int8; awaiting hosted URLs and SHA-256 hashes.",
                licence: "Apache-2.0",
                licenceUrl: "https://spdx.org/licenses/Apache-2.0.html",
                attribution: "Helsinki-NLP OPUS-MT xx-yy (Apache-2.0)",
                isDefault: true),
            pending);
        Assert.Equal(ModelPublicationState.Unpublished, pending.PublicationState);
        Assert.False(pending.IsPublished);
        Assert.False(pending.IsMultiFile);
        Assert.True(pending.IsDefault);
        Assert.Empty(pending.GetFiles());
        Assert.Equal(0L, pending.TotalBytes);
        Assert.Empty(ModelCatalogValidator.ValidateEntry(pending));

        // Unpublished entry with files or missing provenance is rejected by validator.
        ModelCatalogEntry badUnpublishedWithFiles = pending with
        {
            Files = [new ModelCatalogFile("model.bin", $"https://example.com/resolve/{PinnedRevision}/model.bin", 100, ValidSha)],
        };
        Assert.NotEmpty(ModelCatalogValidator.ValidateEntry(badUnpublishedWithFiles));

        ModelCatalogEntry badUnpublishedNoNote = pending with { ConversionNote = "  " };
        Assert.NotEmpty(ModelCatalogValidator.ValidateEntry(badUnpublishedNoNote));

        ModelCatalogEntry badUnpublishedNoSource = pending with { UpstreamSource = null };
        Assert.NotEmpty(ModelCatalogValidator.ValidateEntry(badUnpublishedNoSource));

        // Store reports NotPublished (never installed), downloader refuses with typed NotPublished and 0 HTTP calls.
        await using var server = new LoopbackModelServer((req, stream, serverCt) =>
            throw new InvalidOperationException("Unpublished entry must never trigger HTTP requests."));
        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        using ModelDownloader downloader = CreateDownloader(store, server, new CatalogTimeProvider());

        ModelInstallInfo info = store.GetInstallInfo(pending);
        Assert.Equal(ModelInstallState.NotPublished, info.State);
        Assert.False(info.IsInstalled);

        ModelInstallInfo verified = await store.VerifyAsync(pending, ct).WaitAsync(Bound, ct);
        Assert.Equal(ModelInstallState.NotPublished, verified.State);
        Assert.False(verified.IsInstalled);

        var ex = await Assert.ThrowsAsync<ModelDownloadException>(() =>
            downloader.DownloadAsync(pending, cancellationToken: ct).WaitAsync(Bound, ct));
        Assert.Equal(ModelDownloadErrorKind.NotPublished, ex.Kind);
        Assert.Equal(pending.Id, ex.ModelId);
        Assert.Empty(server.Requests);

        // Once published, GetDefault(Translation) returns the default translation pack id.
        string publishedJson = $$"""
        {
          "entries": [
            {
              "id": "opus-mt-xx-yy",
              "role": "Translation",
              "publicationState": "Published",
              "files": [
                {
                  "name": "model.bin",
                  "downloadUrl": "https://example.com/resolve/{{PinnedRevision}}/model.bin",
                  "bytes": 1024,
                  "sha256": "{{ValidSha}}"
                }
              ],
              "licence": "Apache-2.0",
              "licenceUrl": "https://spdx.org/licenses/Apache-2.0.html",
              "attribution": "Helsinki-NLP OPUS-MT xx-yy (Apache-2.0)",
              "isDefault": true
            }
          ]
        }
        """;

        ModelCatalog publishedCatalog = ModelCatalog.LoadFromJson(publishedJson);
        ModelCatalogEntry? defaultTranslation = publishedCatalog.GetDefault(ModelRole.Translation);
        Assert.NotNull(defaultTranslation);
        Assert.Equal("opus-mt-xx-yy", defaultTranslation.Id);
    }

    [Fact]
    public void Embedded_catalog_has_no_unpublished_entries_once_opus_mt_packs_are_hosted()
    {
        ModelCatalog catalog = ModelCatalog.LoadDefault();

        // Every embedded entry is downloadable; a new unpublished placeholder must update this assertion deliberately.
        Assert.All(catalog.Entries, entry => Assert.Equal(ModelPublicationState.Published, entry.PublicationState));

        Assert.Equal("Apache-2.0", catalog.GetRequired("opus-mt-en-vi").Licence);
        Assert.Equal("Apache-2.0", catalog.GetRequired("opus-mt-vi-en").Licence);
        Assert.Equal("Apache-2.0", catalog.GetRequired("opus-mt-ja-en").Licence);
        Assert.Equal("Apache-2.0", catalog.GetRequired("opus-mt-ko-en").Licence);
        Assert.Equal("CC-BY-4.0", catalog.GetRequired("opus-mt-zh-en").Licence);
    }

    [Fact(Timeout = 15_000)]
    public async Task Multi_file_pack_progress_aggregates_monotonically_across_files()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] file1 = CreatePayload(120_000, seed: 31);
        byte[] file2 = CreatePayload(90_000, seed: 32);
        byte[] file3 = CreatePayload(110_000, seed: 33);

        var filesByPath = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [$"/resolve/{PinnedRevision}/model.bin"] = file1,
            [$"/resolve/{PinnedRevision}/config.json"] = file2,
            [$"/resolve/{PinnedRevision}/source.spm"] = file3,
        };

        await using LoopbackModelServer server = CreateMultiFileServer(filesByPath);
        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        var clock = new CatalogTimeProvider();
        using var downloader = new ModelDownloader(
            store,
            server.CreateClientHandler(),
            disposeHandler: true,
            options: new ModelDownloaderOptions { ProgressReportInterval = TimeSpan.Zero },
            timeProvider: clock,
            diskSpaceProvider: new FixedDiskSpaceProvider(long.MaxValue));

        ModelCatalogEntry pack = CreateThreeFilePack("opus-progress", server, file1, file2, file3);
        var progress = new QueueProgress();

        await downloader.DownloadAsync(pack, progress, ct).WaitAsync(Bound, ct);

        ModelDownloadProgress[] events = progress.Events.ToArray();
        Assert.NotEmpty(events);
        Assert.All(events, e => Assert.Equal(pack.TotalBytes, e.TotalBytes));

        long[] downloadingBytes = events
            .Where(e => e.Phase == ModelDownloadPhase.Downloading)
            .Select(e => e.BytesDownloaded)
            .ToArray();
        Assert.True(downloadingBytes.Length >= 3);
        Assert.Equal(downloadingBytes.Order().ToArray(), downloadingBytes);
        Assert.Equal(pack.TotalBytes, downloadingBytes[^1]);
        Assert.Equal(ModelDownloadPhase.Completed, events[^1].Phase);
        Assert.Equal(pack.TotalBytes, events[^1].BytesDownloaded);
    }

    [Fact(Timeout = 15_000)]
    public async Task Multi_file_pack_disk_space_precheck_uses_pack_total_before_any_http_request()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] file1 = CreatePayload(60_000, seed: 41);
        byte[] file2 = CreatePayload(60_000, seed: 42);
        byte[] file3 = CreatePayload(60_000, seed: 43);

        await using var server = new LoopbackModelServer((req, stream, serverCt) =>
            throw new InvalidOperationException("Disk-space precheck must fail before any HTTP request."));

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        using var downloader = new ModelDownloader(
            store,
            server.CreateClientHandler(),
            disposeHandler: true,
            options: new ModelDownloaderOptions { DiskSpaceMarginBytes = 0 },
            timeProvider: new CatalogTimeProvider(),
            diskSpaceProvider: new FixedDiskSpaceProvider(100_000)); // > any single file (60 KB), < pack total (180 KB)

        ModelCatalogEntry pack = CreateThreeFilePack("opus-disk-check", server, file1, file2, file3);

        var ex = await Assert.ThrowsAsync<ModelDownloadException>(() =>
            downloader.DownloadAsync(pack, cancellationToken: ct).WaitAsync(Bound, ct));

        Assert.Equal(ModelDownloadErrorKind.InsufficientDiskSpace, ex.Kind);
        Assert.Equal(180_000L, ex.RequiredBytes);
        Assert.Equal(100_000L, ex.AvailableBytes);
        Assert.Empty(server.Requests);
    }

    [Fact(Timeout = 15_000)]
    public async Task Concurrent_same_id_downloads_of_multi_file_pack_share_single_flight()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] file1 = CreatePayload(90_000, seed: 51);
        byte[] file2 = CreatePayload(40_000, seed: 52);
        byte[] file3 = CreatePayload(50_000, seed: 53);

        var firstRequestArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new LoopbackModelServer(async (req, stream, serverCt) =>
        {
            if (req.Path.EndsWith("model.bin", StringComparison.Ordinal))
            {
                firstRequestArrived.TrySetResult();
                await releaseFirst.Task.WaitAsync(serverCt);
            }

            byte[] payload = req.Path switch
            {
                $"/resolve/{PinnedRevision}/model.bin" => file1,
                $"/resolve/{PinnedRevision}/config.json" => file2,
                $"/resolve/{PinnedRevision}/source.spm" => file3,
                _ => throw new InvalidOperationException($"Unexpected path {req.Path}"),
            };
            await LoopbackModelServer.ServeBytesWithRangeAsync(req, stream, payload, cancellationToken: serverCt);
        });

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        using ModelDownloader downloader = CreateDownloader(store, server, new CatalogTimeProvider());

        ModelCatalogEntry pack1 = CreateThreeFilePack("opus-singleflight", server, file1, file2, file3);
        ModelCatalogEntry pack2 = CreateThreeFilePack("opus-singleflight", server, file1, file2, file3);
        Assert.Equal(pack1, pack2);

        var p1 = new QueueProgress();
        var p2 = new QueueProgress();

        Task<string> t1 = downloader.DownloadAsync(pack1, p1, ct);
        await firstRequestArrived.Task.WaitAsync(Bound, ct);
        Task<string> t2 = downloader.DownloadAsync(pack2, p2, ct);
        releaseFirst.TrySetResult();

        string[] paths = await Task.WhenAll(t1, t2).WaitAsync(Bound, ct);
        Assert.Equal(paths[0], paths[1]);
        Assert.Equal(3, server.Requests.Count);
        Assert.Equal(ModelDownloadPhase.Completed, p1.Events.Last().Phase);
        Assert.Equal(ModelDownloadPhase.Completed, p2.Events.Last().Phase);
        Assert.Equal(0, downloader.InFlightCount);
    }

    [Fact(Timeout = 15_000)]
    public async Task Pack_directory_rename_failure_retries_via_LC15_seam_and_keeps_staging_on_persistent_failure()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] file1 = CreatePayload(40_000, seed: 61);
        byte[] file2 = CreatePayload(10_000, seed: 62);
        byte[] file3 = CreatePayload(20_000, seed: 63);

        var filesByPath = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [$"/resolve/{PinnedRevision}/model.bin"] = file1,
            [$"/resolve/{PinnedRevision}/config.json"] = file2,
            [$"/resolve/{PinnedRevision}/source.spm"] = file3,
        };

        await using LoopbackModelServer server = CreateMultiFileServer(filesByPath);

        // Part A: single directory rename failure retries on TimeProvider and publishes with 3 requests.
        using (var dir = new TempDirectory())
        {
            var store = new ModelStore(dir.Path);
            var clock = new CatalogTimeProvider();
            var ops = new FakeFileOperations { DirectoryMoveFailures = 1 };
            using ModelDownloader downloader = CreateDownloader(store, server, clock, ops);
            ModelCatalogEntry pack = CreateThreeFilePack("opus-rename-once", server, file1, file2, file3);

            Task<string> task = downloader.DownloadAsync(pack, cancellationToken: ct);
            TimeSpan firstDelay = TimeSpan.FromMilliseconds(ModelDownloader.InstallRetryDelaysMs[0]);
            await clock.WaitForActiveTimerWithDelayAsync(firstDelay, ct, task);
            clock.Advance(firstDelay);

            string installed = await task.WaitAsync(Bound, ct);
            Assert.Equal(store.GetModelDirectory(pack), installed);
            Assert.Equal(2, ops.DirectoryMoveAttempts);
            Assert.Equal(3, server.Requests.Count);
            Assert.Equal(0, clock.ActiveTimerCount);
        }

        // Part B: persistent directory rename failure keeps verified staging and throws InstallFailed;
        // subsequent retry publishes with 0 additional HTTP requests.
        using (var dir = new TempDirectory())
        {
            var store = new ModelStore(dir.Path);
            var clock = new CatalogTimeProvider();
            var stuckOps = new FakeFileOperations { DirectoryMoveFailures = int.MaxValue };
            ModelCatalogEntry pack = CreateThreeFilePack("opus-rename-stuck", server, file1, file2, file3);

            int requestsBefore = server.Requests.Count;
            using (ModelDownloader downloader = CreateDownloader(store, server, clock, stuckOps))
            {
                Task<string> task = downloader.DownloadAsync(pack, cancellationToken: ct);
                foreach (int delayMs in ModelDownloader.InstallRetryDelaysMs)
                {
                    TimeSpan delay = TimeSpan.FromMilliseconds(delayMs);
                    await clock.WaitForActiveTimerWithDelayAsync(delay, ct, task);
                    clock.Advance(delay);
                }

                var ex = await Assert.ThrowsAsync<ModelDownloadException>(() => task.WaitAsync(Bound, ct));
                Assert.Equal(ModelDownloadErrorKind.InstallFailed, ex.Kind);
            }

            Assert.Equal(requestsBefore + 3, server.Requests.Count);
            Assert.False(Directory.Exists(store.GetModelDirectory(pack)));
            Assert.True(Directory.Exists(store.GetStagingDirectory(pack)));

            using (ModelDownloader retry = CreateDownloader(store, server, clock, new FakeFileOperations()))
            {
                string installed = await retry.DownloadAsync(pack, cancellationToken: ct).WaitAsync(Bound, ct);
                Assert.Equal(store.GetModelDirectory(pack), installed);
            }

            Assert.Equal(requestsBefore + 3, server.Requests.Count);
            Assert.False(Directory.Exists(store.GetStagingDirectory(pack)));
            Assert.True(store.GetInstallInfo(pack).IsInstalled);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task Uninstall_removes_pack_and_staging_safely_without_following_symlinks_and_is_idempotent()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] file1 = CreatePayload(16_000, seed: 71);
        byte[] file2 = CreatePayload(4_000, seed: 72);
        byte[] file3 = CreatePayload(8_000, seed: 73);

        using var dir = new TempDirectory();
        using var outsideDir = new TempDirectory();
        string sentinelPath = Path.Combine(outsideDir.Path, "secret.txt");
        await File.WriteAllTextAsync(sentinelPath, "do-not-delete", ct);

        var store = new ModelStore(dir.Path);
        ModelCatalogEntry pack = CreateStaticThreeFilePack("opus-uninstall", file1, file2, file3);

        // Create installed directory + nested symlink pointing outside + staging directory.
        string finalDir = store.GetModelDirectory(pack);
        Directory.CreateDirectory(finalDir);
        await File.WriteAllBytesAsync(Path.Combine(finalDir, "model.bin"), file1, ct);
        await File.WriteAllBytesAsync(Path.Combine(finalDir, "config.json"), file2, ct);
        await File.WriteAllBytesAsync(Path.Combine(finalDir, "source.spm"), file3, ct);
        await WriteManifestAsync(store.GetManifestPath(pack), pack, ct);
        Directory.CreateSymbolicLink(Path.Combine(finalDir, "escape-link"), outsideDir.Path);

        string stagingDir = store.GetStagingDirectory(pack);
        Directory.CreateDirectory(stagingDir);
        await File.WriteAllBytesAsync(Path.Combine(stagingDir, "model.bin.part"), file1[..100], ct);

        Assert.True(store.Delete(pack));
        Assert.False(Directory.Exists(finalDir));
        Assert.False(Directory.Exists(stagingDir));
        Assert.Equal(ModelInstallState.NotInstalled, store.GetInstallInfo(pack).State);
        Assert.True(File.Exists(sentinelPath));
        Assert.Equal("do-not-delete", await File.ReadAllTextAsync(sentinelPath, ct));

        // Idempotent second call.
        Assert.False(store.Delete(pack));

        // Top-level model directory itself is a symlink to outside directory -> must unlink only the symlink.
        Directory.CreateSymbolicLink(finalDir, outsideDir.Path);
        Assert.True(store.Delete(pack));
        Assert.False(Directory.Exists(finalDir));
        Assert.True(File.Exists(sentinelPath));

        // Unsafe traversal id rejected.
        ModelCatalogEntry unsafePack = pack with { Id = "../escape" };
        Assert.Throws<ModelCatalogValidationException>(() => store.Delete(unsafePack));
    }

    [Fact(Timeout = 15_000)]
    public async Task Legacy_single_file_entry_coexists_with_multi_file_packs_in_json_and_still_installs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] legacyBytes = CreatePayload(100_000, seed: 81);
        string legacySha = Convert.ToHexStringLower(SHA256.HashData(legacyBytes));

        await using LoopbackModelServer server = CreateMultiFileServer(new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [$"/resolve/{PinnedRevision}/legacy.bin"] = legacyBytes,
        });

        string json = $$"""
        {
          "entries": [
            {
              "id": "legacy-asr",
              "role": "Asr",
              "fileName": "legacy.bin",
              "downloadUrl": "{{server.HttpsUrl($"/resolve/{PinnedRevision}/legacy.bin")}}",
              "bytes": {{legacyBytes.Length}},
              "sha256": "{{legacySha}}",
              "licence": "MIT",
              "licenceUrl": "https://spdx.org/licenses/MIT.html",
              "attribution": "Legacy Authors",
              "isDefault": true
            },
            {
              "id": "pack-unpublished",
              "role": "Translation",
              "publicationState": "Unpublished",
              "files": [],
              "upstreamSource": "Helsinki-NLP/opus-mt-en-vi@989c9fb9ec",
              "conversionNote": "Local CTranslate2 int8 conversion pending hosting.",
              "licence": "Apache-2.0",
              "licenceUrl": "https://spdx.org/licenses/Apache-2.0.html",
              "attribution": "Helsinki-NLP",
              "isDefault": true
            }
          ]
        }
        """;

        ModelCatalog catalog = ModelCatalog.LoadFromJson(json);
        Assert.Equal(2, catalog.Entries.Count);

        ModelCatalogEntry legacy = catalog.GetRequired("legacy-asr");
        Assert.False(legacy.IsMultiFile);
        Assert.True(legacy.IsPublished);

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        using ModelDownloader downloader = CreateDownloader(store, server, new CatalogTimeProvider());

        string installedPath = await downloader.DownloadAsync(legacy, cancellationToken: ct).WaitAsync(Bound, ct);
        Assert.Equal(store.GetModelPath(legacy), installedPath);
        Assert.Equal(legacyBytes, await File.ReadAllBytesAsync(installedPath, ct));
        Assert.Equal(ModelInstallState.Verified, (await store.VerifyAsync(legacy, ct).WaitAsync(Bound, ct)).State);
    }

    [Fact(Timeout = 15_000)]
    public async Task Corrupt_installed_pack_is_replaced_atomically_on_redownload()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] file1 = CreatePayload(32_000, seed: 91);
        byte[] file2 = CreatePayload(8_000, seed: 92);
        byte[] file3 = CreatePayload(16_000, seed: 93);

        await using LoopbackModelServer server = CreateMultiFileServer(new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [$"/resolve/{PinnedRevision}/model.bin"] = file1,
            [$"/resolve/{PinnedRevision}/config.json"] = file2,
            [$"/resolve/{PinnedRevision}/source.spm"] = file3,
        });

        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        using ModelDownloader downloader = CreateDownloader(store, server, new CatalogTimeProvider());
        ModelCatalogEntry pack = CreateThreeFilePack("opus-replace", server, file1, file2, file3);

        // Pre-seed a half-installed corrupt directory at the final path.
        string finalDir = store.GetModelDirectory(pack);
        Directory.CreateDirectory(finalDir);
        await File.WriteAllBytesAsync(Path.Combine(finalDir, "model.bin"), file1[..100], ct);
        Assert.Equal(ModelInstallState.Corrupt, store.GetInstallInfo(pack).State);

        string installedDir = await downloader.DownloadAsync(pack, cancellationToken: ct).WaitAsync(Bound, ct);
        Assert.Equal(finalDir, installedDir);
        Assert.Equal(ModelInstallState.Verified, (await store.VerifyAsync(pack, ct).WaitAsync(Bound, ct)).State);
        Assert.Equal(file1, await File.ReadAllBytesAsync(store.GetPackFilePath(pack, "model.bin"), ct));
        Assert.Equal(file2, await File.ReadAllBytesAsync(store.GetPackFilePath(pack, "config.json"), ct));
        Assert.Equal(file3, await File.ReadAllBytesAsync(store.GetPackFilePath(pack, "source.spm"), ct));
        Assert.False(Directory.Exists(store.GetStagingDirectory(pack)));
    }

    [Fact]
    public void ModelStore_rejects_unvalidated_pack_with_hostile_file_name()
    {
        using var dir = new TempDirectory();
        var store = new ModelStore(dir.Path);
        ModelCatalogEntry unsafePack = ModelCatalogEntry.CreatePack(
            id: "valid-pack-id",
            role: ModelRole.Translation,
            files: [new ModelCatalogFile("../escape.bin", $"https://example.com/resolve/{PinnedRevision}/a.bin", 16, ValidSha)],
            licence: "Apache-2.0",
            licenceUrl: "https://spdx.org/licenses/Apache-2.0.html",
            attribution: "Test Authors");

        Directory.CreateDirectory(store.GetStagingDirectory(unsafePack));

        Assert.Throws<ModelCatalogValidationException>(() => store.GetInstallInfo(unsafePack));
        Assert.Throws<ModelCatalogValidationException>(() => store.GetPackFilePath(unsafePack, "../escape.bin"));
    }

    private static LoopbackModelServer CreateMultiFileServer(IReadOnlyDictionary<string, byte[]> filesByPath) =>
        new((req, stream, ct) =>
        {
            if (!filesByPath.TryGetValue(req.Path, out byte[]? payload))
            {
                return LoopbackModelServer.WriteResponseAsync(
                    stream,
                    404,
                    "Not Found",
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Content-Length"] = "0" },
                    ReadOnlyMemory<byte>.Empty,
                    cancellationToken: ct);
            }

            return LoopbackModelServer.ServeBytesWithRangeAsync(req, stream, payload, cancellationToken: ct);
        });

    private static ModelDownloader CreateDownloader(
        ModelStore store,
        LoopbackModelServer server,
        CatalogTimeProvider clock,
        FakeFileOperations? files = null) =>
        new(
            store,
            server.CreateClientHandler(),
            disposeHandler: true,
            timeProvider: clock,
            diskSpaceProvider: new FixedDiskSpaceProvider(long.MaxValue))
        {
            FileOperations = files ?? (IModelFileOperations)ModelFileOperations.Instance,
        };

    private static ModelCatalogEntry CreateThreeFilePack(
        string id,
        LoopbackModelServer server,
        byte[] modelBytes,
        byte[] configBytes,
        byte[] spmBytes) => ModelCatalogEntry.CreatePack(
            id: id,
            role: ModelRole.Translation,
            files:
            [
                new ModelCatalogFile(
                    "model.bin",
                    server.HttpsUrl($"/resolve/{PinnedRevision}/model.bin"),
                    modelBytes.Length,
                    Convert.ToHexStringLower(SHA256.HashData(modelBytes))),
                new ModelCatalogFile(
                    "config.json",
                    server.HttpsUrl($"/resolve/{PinnedRevision}/config.json"),
                    configBytes.Length,
                    Convert.ToHexStringLower(SHA256.HashData(configBytes))),
                new ModelCatalogFile(
                    "source.spm",
                    server.HttpsUrl($"/resolve/{PinnedRevision}/source.spm"),
                    spmBytes.Length,
                    Convert.ToHexStringLower(SHA256.HashData(spmBytes))),
            ],
            licence: "Apache-2.0",
            licenceUrl: "https://spdx.org/licenses/Apache-2.0.html",
            attribution: "Helsinki-NLP OPUS-MT (Apache-2.0)");

    private static ModelCatalogEntry CreateStaticThreeFilePack(
        string id,
        byte[] modelBytes,
        byte[] configBytes,
        byte[] spmBytes) => ModelCatalogEntry.CreatePack(
            id: id,
            role: ModelRole.Translation,
            files:
            [
                new ModelCatalogFile(
                    "model.bin",
                    $"https://example.com/resolve/{PinnedRevision}/model.bin",
                    modelBytes.Length,
                    Convert.ToHexStringLower(SHA256.HashData(modelBytes))),
                new ModelCatalogFile(
                    "config.json",
                    $"https://example.com/resolve/{PinnedRevision}/config.json",
                    configBytes.Length,
                    Convert.ToHexStringLower(SHA256.HashData(configBytes))),
                new ModelCatalogFile(
                    "source.spm",
                    $"https://example.com/resolve/{PinnedRevision}/source.spm",
                    spmBytes.Length,
                    Convert.ToHexStringLower(SHA256.HashData(spmBytes))),
            ],
            licence: "Apache-2.0",
            licenceUrl: "https://spdx.org/licenses/Apache-2.0.html",
            attribution: "Helsinki-NLP OPUS-MT (Apache-2.0)");

    private static Task WriteManifestAsync(string manifestPath, ModelCatalogEntry pack, CancellationToken ct)
    {
        var manifest = new
        {
            schemaVersion = 1,
            modelId = pack.Id,
            files = pack.GetFiles().Select(f => new { name = f.Name, bytes = f.Bytes, sha256 = f.Sha256 }).ToArray(),
        };
        string json = JsonSerializer.Serialize(manifest);
        return File.WriteAllTextAsync(manifestPath, json, ct);
    }

    private static byte[] CreatePayload(int length, int seed)
    {
        var data = new byte[length];
        for (int i = 0; i < length; i++)
        {
            data[i] = (byte)((i * 131 + seed * 17 + 3) & 0xFF);
        }

        return data;
    }

    private sealed class FixedDiskSpaceProvider(long availableBytes) : IDiskSpaceProvider
    {
        public long GetAvailableFreeSpace(string directoryPath) => availableBytes;
    }

    private sealed class QueueProgress : IProgress<ModelDownloadProgress>
    {
        public ConcurrentQueue<ModelDownloadProgress> Events { get; } = new();

        public void Report(ModelDownloadProgress value) => Events.Enqueue(value);
    }
}
