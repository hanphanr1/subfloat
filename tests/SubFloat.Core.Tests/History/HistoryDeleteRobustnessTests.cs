using SubFloat.Core.History;
using SubFloat.Core.Tests.Settings;
using Xunit;

namespace SubFloat.Core.Tests.History;

/// <summary>MINOR-3 (LC-14 r1): delete all / delete session / purge keep going past files that cannot be deleted.</summary>
public sealed class HistoryDeleteRobustnessTests
{
    [Fact]
    public void DeleteAll_ContinuesPastUndeletableFiles_AndReportsOnlyTheirFileNames()
    {
        using var dir = new TempDirectory();
        var clock = new ManualTimeProvider();
        var store = new HistoryStore(dir.Path, clock);
        string[] ids = CreateSessions(store, clock, count: 4);

        string readOnlyName = ids[1] + ".jsonl";
        string lockedName = ids[2] + ".jsonl";
        store.DeleteFileAction = path =>
        {
            string name = Path.GetFileName(path);
            if (name == readOnlyName)
            {
                throw new UnauthorizedAccessException("Access denied: " + path);
            }

            if (name == lockedName)
            {
                throw new IOException("The file is in use: " + path);
            }

            File.Delete(path);
        };

        int deleted = store.DeleteAll(out IReadOnlyList<string> failed);

        Assert.Equal(2, deleted);
        Assert.Equal(new[] { lockedName, readOnlyName }.Order(StringComparer.Ordinal), failed.Order(StringComparer.Ordinal));
        Assert.False(File.Exists(dir.Combine(ids[0] + ".jsonl")));
        Assert.False(File.Exists(dir.Combine(ids[3] + ".jsonl")));
        Assert.True(File.Exists(dir.Combine(readOnlyName)));
        Assert.True(File.Exists(dir.Combine(lockedName)));

        // The count-only overload never throws either.
        Assert.Equal(0, store.DeleteAll());
    }

    [Fact]
    public void DeleteAll_WhenEverythingIsDeleted_ReportsNoFailures()
    {
        using var dir = new TempDirectory();
        var clock = new ManualTimeProvider();
        var store = new HistoryStore(dir.Path, clock);
        CreateSessions(store, clock, count: 2);

        Assert.Equal(2, store.DeleteAll(out IReadOnlyList<string> failed));
        Assert.Empty(failed);
    }

    [Fact]
    public void DeleteSession_WhenFileCannotBeDeleted_ReturnsFalseAndReportsName()
    {
        using var dir = new TempDirectory();
        var clock = new ManualTimeProvider();
        var store = new HistoryStore(dir.Path, clock);
        string id = CreateSessions(store, clock, count: 1)[0];
        store.DeleteFileAction = static path => throw new IOException("Locked: " + path);

        Assert.False(store.DeleteSession(id, out IReadOnlyList<string> failed));
        Assert.Equal([id + ".jsonl"], failed);
        Assert.False(store.DeleteSession(id));
        Assert.True(File.Exists(dir.Combine(id + ".jsonl")));

        store.DeleteFileAction = File.Delete;
        Assert.True(store.DeleteSession(id, out failed));
        Assert.Empty(failed);
    }

    [Fact]
    public void PurgeExpiredSessions_ContinuesPastUndeletableFiles_AndStillProtectsActiveWriters()
    {
        using var dir = new TempDirectory();
        var clock = new ManualTimeProvider();
        var store = new HistoryStore(dir.Path, clock);
        string[] old = CreateSessions(store, clock, count: 3);

        using HistorySessionWriter active = store.StartSession(title: "Active");
        active.Append(TimeSpan.Zero, TimeSpan.FromSeconds(1), "Still recording");

        string stuckName = old[0] + ".jsonl";
        store.DeleteFileAction = path =>
        {
            if (Path.GetFileName(path) == stuckName)
            {
                throw new UnauthorizedAccessException("Read-only: " + path);
            }

            File.Delete(path);
        };

        clock.Advance(TimeSpan.FromDays(40));
        int removed = store.PurgeExpiredSessions(retentionDays: 30, out IReadOnlyList<string> failed);

        Assert.Equal(2, removed);
        Assert.Equal([stuckName], failed);
        Assert.True(File.Exists(dir.Combine(stuckName)));
        Assert.True(File.Exists(dir.Combine(active.Session.Id + ".jsonl")));
        Assert.True(active.IsRecording);

        Assert.Equal(0, store.PurgeExpiredSessions(new Core.Settings.HistorySettings { Enabled = true, RetentionDays = 30 }, out failed));
        Assert.Equal([stuckName], failed);
    }

    [Fact]
    public void DeleteAll_InReadOnlyFolderOnUnix_DoesNotThrowAndReportsEveryFile()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix directory modes only.");
            return;
        }

        using var dir = new TempDirectory();
        var clock = new ManualTimeProvider();
        var store = new HistoryStore(dir.Path, clock);
        string[] ids = CreateSessions(store, clock, count: 2);

        UnixFileMode originalMode = File.GetUnixFileMode(dir.Path);
        File.SetUnixFileMode(dir.Path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            SkipIfFolderStillWritable(dir.Path);

            string[] expectedNames = [.. ids.Select(id => id + ".jsonl").Order(StringComparer.Ordinal)];

            int deleted = store.DeleteAll(out IReadOnlyList<string> failed);
            Assert.Equal(0, deleted);
            Assert.Equal(expectedNames, failed.Order(StringComparer.Ordinal));
            Assert.All(failed, name => Assert.DoesNotContain(Path.DirectorySeparatorChar, name));

            clock.Advance(TimeSpan.FromDays(2));
            int purged = store.PurgeExpiredSessions(retentionDays: 1, out IReadOnlyList<string> purgeFailed);
            Assert.Equal(0, purged);
            Assert.Equal(expectedNames, purgeFailed.Order(StringComparer.Ordinal));
            Assert.All(ids, id => Assert.True(File.Exists(dir.Combine(id + ".jsonl"))));
        }
        finally
        {
            File.SetUnixFileMode(dir.Path, originalMode);
        }
    }

    private static string[] CreateSessions(HistoryStore store, ManualTimeProvider clock, int count)
    {
        var ids = new string[count];
        for (int i = 0; i < count; i++)
        {
            using HistorySessionWriter writer = store.StartSession();
            writer.Append(TimeSpan.Zero, TimeSpan.FromSeconds(1), "Line");
            ids[i] = writer.Session.Id;
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        return ids;
    }

    private static void SkipIfFolderStillWritable(string path)
    {
        string probe = Path.Combine(path, "probe.tmp");
        try
        {
            File.WriteAllText(probe, "x");
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }

        File.Delete(probe);
        Assert.Skip("This user can write to a read-only folder (running with elevated privileges).");
    }
}
