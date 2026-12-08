using System.Collections.Concurrent;
using System.Globalization;
using SubFloat.Core.Localization;
using Xunit;

namespace SubFloat.Core.Tests.Localization;

public sealed class LocalizerTests
{
    [Fact]
    public void DefaultCulture_IsVietnamese()
    {
        var localizer = new Localizer();
        Assert.Equal("vi", localizer.CurrentCulture.TwoLetterISOLanguageName);
    }

    [Fact]
    public void GetString_ReturnsLocalizedValueForAreaAndKey()
    {
        var localizer = new Localizer();
        Assert.Equal("SubFloat", localizer.GetString("Common", "AppName"));
        Assert.Equal("Tải mô hình", localizer.GetString("Common", "Action_DownloadModel"));

        localizer.SetCulture("en");
        Assert.Equal("Download model", localizer.GetString("Common", "Action_DownloadModel"));
    }

    [Fact]
    public void SetCulture_RaisesCultureChangedWhenCultureChanges()
    {
        var localizer = new Localizer();
        var raised = 0;
        localizer.CultureChanged += (_, _) => raised++;

        localizer.SetCulture("en");
        Assert.Equal(1, raised);
        Assert.Equal("en", localizer.CurrentCulture.TwoLetterISOLanguageName);

        // Setting the same culture again should not raise
        localizer.SetCulture(new CultureInfo("en"));
        Assert.Equal(1, raised);
    }

    [Fact]
    public void Format_SubstitutesArguments()
    {
        var localizer = new Localizer();
        localizer.SetCulture("en");
        var text = localizer.Format("Common", "Status_DownloadingModel", "base");
        Assert.Contains("base", text);
    }

    [Fact]
    public void MissingAreaOrKey_ReturnsEmptySafelyWithoutThrowingOrLeakingKey()
    {
        var localizer = new Localizer();

        string missingKey = localizer.GetString("Common", "Secret_Missing_Key");
        string missingArea = localizer.GetString("Unknown_Area", "Some_Key");
        string missingFormat = localizer.Format("Common", "Secret_Missing_Key", "arg");
        string emptyArgs = localizer.GetString("", "");

        Assert.Equal(string.Empty, missingKey);
        Assert.Equal(string.Empty, missingArea);
        Assert.Equal(string.Empty, missingFormat);
        Assert.Equal(string.Empty, emptyArgs);
    }

    [Fact]
    public void UnsupportedCulture_FallsBackToEnglishNeutralResource()
    {
        var localizer = new Localizer();
        localizer.SetCulture("ja");

        Assert.Equal("Download model", localizer.GetString("Common", "Action_DownloadModel"));
    }

    [Fact]
    public async Task SetCulture_IsAtomicAndRaisesCultureChangedOnceUnderConcurrency()
    {
        var localizer = new Localizer();
        int raised = 0;
        localizer.CultureChanged += (_, _) => Interlocked.Increment(ref raised);

        using var start = new ManualResetEventSlim(false);
        var tasks = Enumerable.Range(0, 64)
            .Select(_ => Task.Run(() =>
            {
                start.Wait(TestContext.Current.CancellationToken);
                for (int i = 0; i < 100; i++)
                {
                    localizer.SetCulture("en");
                }
            }, TestContext.Current.CancellationToken))
            .ToArray();

        start.Set();
        await Task.WhenAll(tasks);

        Assert.Equal(1, raised);
        Assert.Equal("en", localizer.CurrentCulture.TwoLetterISOLanguageName);
    }

    [Fact]
    public void Format_WithNullArgs_ReturnsTemplateSafelyWithoutThrowing()
    {
        var localizer = new Localizer();
        localizer.SetCulture("en");

        string result = localizer.Format("Common", "Status_DownloadingModel", null);

        Assert.Equal("Downloading model {0}...", result);
    }

    [Theory]
    [InlineData("not-a-culture-xyz")]
    [InlineData("xx-INVALID")]
    [InlineData("12345")]
    public void SetCulture_RejectsUnknownCultureNamesWithoutChangingCurrentCulture(string badCulture)
    {
        var localizer = new Localizer();
        int raised = 0;
        localizer.CultureChanged += (_, _) => raised++;

        Assert.Throws<CultureNotFoundException>(() => localizer.SetCulture(badCulture));
        Assert.Equal("vi", localizer.CurrentCulture.TwoLetterISOLanguageName);
        Assert.Equal(0, raised);
    }

    [Fact]
    public void SetCulture_RaisesCultureChangedOutsideLock_DoesNotDeadlockAcrossThreads()
    {
        var localizer = new Localizer();
        int nestedInvoked = 0;
        localizer.CultureChanged += (_, args) =>
        {
            if (args.Version == 1 && Interlocked.Exchange(ref nestedInvoked, 1) == 0)
            {
                // Mimics Dispatcher.Invoke waiting on another thread that calls SetCulture.
                bool finished = Task.Run(() => localizer.SetCulture("vi")).Wait(TimeSpan.FromSeconds(3));
                Assert.True(finished, "CultureChanged handler deadlocked waiting on a cross-thread SetCulture call.");
            }
        };

        localizer.SetCulture("en");

        Assert.Equal(1, nestedInvoked);
        Assert.Equal("vi", localizer.CurrentCulture.TwoLetterISOLanguageName);
    }

    [Fact]
    public async Task SetCulture_SlowCultureChangedHandler_DoesNotBlockConcurrentSetCulture()
    {
        var localizer = new Localizer();
        using var enteredHandler = new ManualResetEventSlim(false);
        using var releaseHandler = new ManualResetEventSlim(false);
        int blockedOnce = 0;

        localizer.CultureChanged += (_, _) =>
        {
            if (Interlocked.Exchange(ref blockedOnce, 1) == 0)
            {
                enteredHandler.Set();
                releaseHandler.Wait(TimeSpan.FromSeconds(10));
            }
        };

        CancellationToken ct = TestContext.Current.CancellationToken;
        Exception? firstFailure = null;
        var firstThread = new Thread(() =>
        {
            try
            {
                localizer.SetCulture("en");
            }
            catch (Exception ex)
            {
                firstFailure = ex;
            }
        })
        {
            IsBackground = true,
            Name = "LocalizerTests.SlowHandler",
        };
        firstThread.Start();

        bool firstJoined = false;
        try
        {
            Assert.True(enteredHandler.Wait(TimeSpan.FromSeconds(10), ct));

            var secondDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondThread = new Thread(() =>
            {
                try
                {
                    localizer.SetCulture("vi");
                    secondDone.TrySetResult();
                }
                catch (Exception ex)
                {
                    secondDone.TrySetException(ex);
                }
            })
            {
                IsBackground = true,
                Name = "LocalizerTests.ConcurrentSetCulture",
            };
            secondThread.Start();

            await secondDone.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.True(secondThread.Join(TimeSpan.FromSeconds(5)));
            Assert.Equal("vi", localizer.CurrentCulture.TwoLetterISOLanguageName);
        }
        finally
        {
            releaseHandler.Set();
            firstJoined = firstThread.Join(TimeSpan.FromSeconds(10));
        }

        Assert.True(firstJoined, "Timed out waiting for first SetCulture thread to exit.");
        Assert.Null(firstFailure);
    }

    [Fact]
    public async Task SetCulture_AssignsUniqueMonotonicVersionsOutsideLockUnderConcurrency()
    {
        var localizer = new Localizer();
        var observed = new ConcurrentBag<(long Version, string CultureName)>();
        localizer.CultureChanged += (_, args) => observed.Add((args.Version, args.Culture.Name));

        using var start = new ManualResetEventSlim(false);
        var tasks = Enumerable.Range(0, 8)
            .Select(worker => Task.Run(() =>
            {
                start.Wait(TestContext.Current.CancellationToken);
                for (int i = 0; i < 500; i++)
                {
                    localizer.SetCulture(((worker + i) & 1) == 0 ? "en" : "vi");
                }
            }, TestContext.Current.CancellationToken))
            .ToArray();

        start.Set();
        await Task.WhenAll(tasks);

        var ordered = observed.OrderBy(static x => x.Version).ToArray();
        Assert.NotEmpty(ordered);
        for (int i = 0; i < ordered.Length; i++)
        {
            Assert.Equal(i + 1, ordered[i].Version);
            if (i > 0)
            {
                Assert.False(
                    string.Equals(ordered[i].CultureName, ordered[i - 1].CultureName, StringComparison.OrdinalIgnoreCase),
                    $"Adjacent versions {ordered[i - 1].Version} and {ordered[i].Version} had the same culture '{ordered[i].CultureName}'.");
            }
        }

        Assert.Equal(localizer.CurrentCulture.Name, ordered[^1].CultureName);
    }

    [Fact]
    public void SetCulture_RejectsInvariantAndEmptyNameCultures_WithoutChangingCultureOrVersion()
    {
        var localizer = new Localizer();
        var events = new List<(string CultureName, long Version)>();
        localizer.CultureChanged += (_, args) => events.Add((args.Culture.Name, args.Version));

        // Reject from initial state (default "vi")
        CultureNotFoundException initialEx = Assert.Throws<CultureNotFoundException>(
            () => localizer.SetCulture(CultureInfo.InvariantCulture));
        Assert.Equal("culture", initialEx.ParamName);
        Assert.Contains("Unknown culture ''", initialEx.Message);
        Assert.Equal("vi", localizer.CurrentCulture.Name);
        Assert.Empty(events);

        // Advance once so we can verify Version does not advance across subsequent rejections
        localizer.SetCulture("en");
        Assert.Single(events);
        Assert.Equal(("en", 1L), events[0]);

        CultureInfo[] rejectedCultures =
        [
            CultureInfo.InvariantCulture,
            new CultureInfo(string.Empty),
            CultureInfo.GetCultureInfo(string.Empty),
        ];

        foreach (CultureInfo rejected in rejectedCultures)
        {
            CultureNotFoundException ex = Assert.Throws<CultureNotFoundException>(() => localizer.SetCulture(rejected));
            Assert.Equal("culture", ex.ParamName);
            Assert.Contains("Unknown culture ''", ex.Message);
            Assert.Equal("en", localizer.CurrentCulture.Name);
            Assert.Single(events);
        }

        // Next valid transition must still receive Version == 2 (no skipped version on rejection)
        localizer.SetCulture("vi");
        Assert.Equal(2, events.Count);
        Assert.Equal(("vi", 2L), events[1]);
        Assert.Equal("vi", localizer.CurrentCulture.Name);
    }

    [Fact]
    public void CultureChanged_VersionCheckingSubscribers_EndOnFinalCulture_WhenHandlerReentrantlySetsCulture()
    {
        var localizer = new Localizer();
        var sub1 = new VersionCheckingSubscriber("vi");
        var sub2 = new VersionCheckingSubscriber("vi");
        var sub3 = new VersionCheckingSubscriber("vi");

        localizer.CultureChanged += (_, args) =>
        {
            sub1.OnCultureChanged(args);
            if (args.Version == 1)
            {
                localizer.SetCulture("vi");
            }
        };
        localizer.CultureChanged += (_, args) => sub2.OnCultureChanged(args);
        localizer.CultureChanged += (_, args) => sub3.OnCultureChanged(args);

        localizer.SetCulture("en");

        Assert.Equal("vi", localizer.CurrentCulture.Name);

        // H1 receives in order; H2 and H3 receive stale en/v1 AFTER vi/v2
        Assert.Equal([(1L, "en"), (2L, "vi")], sub1.Received);
        Assert.Equal([(2L, "vi"), (1L, "en")], sub2.Received);
        Assert.Equal([(2L, "vi"), (1L, "en")], sub3.Received);

        // All three subscribers applying only strictly higher versions end on "vi" at version 2
        Assert.Equal("vi", sub1.AppliedCulture);
        Assert.Equal(2L, sub1.LastVersion);
        Assert.Equal("vi", sub2.AppliedCulture);
        Assert.Equal(2L, sub2.LastVersion);
        Assert.Equal("vi", sub3.AppliedCulture);
        Assert.Equal(2L, sub3.LastVersion);
    }

    [Fact]
    public async Task CultureChanged_VersionCheckingSubscribers_EndOnFinalCulture_UnderForcedInterleaving()
    {
        var localizer = new Localizer();
        var sub1 = new VersionCheckingSubscriber("vi");
        var sub2 = new VersionCheckingSubscriber("vi");
        var sub3 = new VersionCheckingSubscriber("vi");

        using var enteredV1 = new ManualResetEventSlim(false);
        using var releaseV1 = new ManualResetEventSlim(false);
        int heldOnce = 0;

        localizer.CultureChanged += (_, args) =>
        {
            sub1.OnCultureChanged(args);
            if (args.Version == 1 && Interlocked.Exchange(ref heldOnce, 1) == 0)
            {
                enteredV1.Set();
                Assert.True(releaseV1.Wait(TimeSpan.FromSeconds(5)), "Timed out waiting for concurrent v2 delivery.");
            }
        };
        localizer.CultureChanged += (_, args) => sub2.OnCultureChanged(args);
        localizer.CultureChanged += (_, args) => sub3.OnCultureChanged(args);

        CancellationToken ct = TestContext.Current.CancellationToken;
        Exception? firstFailure = null;
        var firstThread = new Thread(() =>
        {
            try
            {
                localizer.SetCulture("en");
            }
            catch (Exception ex)
            {
                firstFailure = ex;
            }
        })
        {
            IsBackground = true,
            Name = "LocalizerTests.ForcedInterleavingV1",
        };
        firstThread.Start();

        bool firstJoined = false;
        try
        {
            Assert.True(enteredV1.Wait(TimeSpan.FromSeconds(10), ct));

            var secondDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondThread = new Thread(() =>
            {
                try
                {
                    localizer.SetCulture("vi");
                    secondDone.TrySetResult();
                }
                catch (Exception ex)
                {
                    secondDone.TrySetException(ex);
                }
            })
            {
                IsBackground = true,
                Name = "LocalizerTests.ForcedInterleavingV2",
            };
            secondThread.Start();

            await secondDone.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.True(secondThread.Join(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            releaseV1.Set();
            firstJoined = firstThread.Join(TimeSpan.FromSeconds(10));
        }

        Assert.True(firstJoined, "Timed out waiting for first SetCulture thread to exit.");
        Assert.Null(firstFailure);

        Assert.Equal("vi", localizer.CurrentCulture.Name);

        // Forced interleaving delivers stale en/v1 after vi/v2 to H2 and H3
        Assert.Equal([(1L, "en"), (2L, "vi")], sub1.Received);
        Assert.Equal([(2L, "vi"), (1L, "en")], sub2.Received);
        Assert.Equal([(2L, "vi"), (1L, "en")], sub3.Received);

        Assert.Equal("vi", sub1.AppliedCulture);
        Assert.Equal(2L, sub1.LastVersion);
        Assert.Equal("vi", sub2.AppliedCulture);
        Assert.Equal(2L, sub2.LastVersion);
        Assert.Equal("vi", sub3.AppliedCulture);
        Assert.Equal(2L, sub3.LastVersion);
    }

    [Fact]
    public void SetCulture_AcceptsKnownSystemCultureWithoutDedicatedResources_AndFallsBackToEnglish()
    {
        var localizer = new Localizer();
        var events = new List<(string CultureName, long Version)>();
        localizer.CultureChanged += (_, args) => events.Add((args.Culture.Name, args.Version));

        localizer.SetCulture("fr");

        Assert.Equal("fr", localizer.CurrentCulture.Name);
        Assert.Single(events);
        Assert.Equal(("fr", 1L), events[0]);
        Assert.Equal("Download model", localizer.GetString("Common", "Action_DownloadModel"));
        Assert.Equal("Downloading model base...", localizer.Format("Common", "Status_DownloadingModel", "base"));
    }

    private sealed class VersionCheckingSubscriber(string initialCulture)
    {
        private readonly Lock _gate = new();
        private readonly List<(long Version, string CultureName)> _received = [];
        private long _lastVersion;
        private string _appliedCulture = initialCulture;

        public long LastVersion
        {
            get
            {
                lock (_gate)
                {
                    return _lastVersion;
                }
            }
        }

        public string AppliedCulture
        {
            get
            {
                lock (_gate)
                {
                    return _appliedCulture;
                }
            }
        }

        public IReadOnlyList<(long Version, string CultureName)> Received
        {
            get
            {
                lock (_gate)
                {
                    return [.. _received];
                }
            }
        }

        public void OnCultureChanged(CultureChangedEventArgs args)
        {
            lock (_gate)
            {
                _received.Add((args.Version, args.Culture.Name));
                if (args.Version > _lastVersion)
                {
                    _lastVersion = args.Version;
                    _appliedCulture = args.Culture.Name;
                }
            }
        }
    }
}
