using SubFloat.Core.Catalog;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Catalog;

public sealed class LicenceAcceptanceStoreTests
{
    [Fact]
    public void RecordAcceptance_persists_with_fake_clock_and_validates_with_AppSettings()
    {
        var clock = new CatalogTimeProvider();
        var settings = new AppSettings();
        var store = new LicenceAcceptanceStore(settings, clock);
        ModelCatalogEntry entry = ModelCatalog.LoadDefault().GetRequired("whisper-tiny");

        Assert.False(store.HasAccepted(entry));

        LicenceAcceptance first = store.RecordAcceptance(entry);
        Assert.True(store.HasAccepted(entry));
        Assert.Equal(entry.Id, first.ModelId);
        Assert.Equal(entry.Licence, first.Licence);
        Assert.Equal(entry.LicenceUrl, first.LicenceUrl);
        Assert.Equal(clock.GetUtcNow(), first.AcceptedAt);
        Assert.Single(settings.LicenceAcceptances);

        // Must survive SettingsValidator without any corrections.
        SettingsCorrections corrections = SettingsValidator.Validate(settings);
        Assert.Empty(corrections);

        // Re-accepting updates timestamp and keeps bounded deduplicated list (newest last).
        ModelCatalogEntry secondEntry = ModelCatalog.LoadDefault().GetRequired("whisper-base");
        clock.Advance(TimeSpan.FromMinutes(1));
        store.RecordAcceptance(secondEntry);

        clock.Advance(TimeSpan.FromMinutes(5));
        LicenceAcceptance updated = store.RecordAcceptance(entry);
        Assert.Equal(2, settings.LicenceAcceptances.Count);
        Assert.Equal(entry.Id, settings.LicenceAcceptances[^1].ModelId);
        Assert.Equal(clock.GetUtcNow(), updated.AcceptedAt);
    }

    [Fact]
    public void HasAccepted_returns_false_if_licence_or_url_changes()
    {
        var clock = new CatalogTimeProvider();
        var store = new LicenceAcceptanceStore(new AppSettings(), clock);
        ModelCatalogEntry entry = ModelCatalog.LoadDefault().GetRequired("whisper-tiny");

        store.RecordAcceptance(entry);
        Assert.True(store.HasAccepted(entry));

        ModelCatalogEntry changedLicence = entry with { Licence = "Apache-2.0" };
        ModelCatalogEntry changedUrl = entry with { LicenceUrl = "https://spdx.org/licenses/Apache-2.0.html" };

        Assert.False(store.HasAccepted(changedLicence));
        Assert.False(store.HasAccepted(changedUrl));
    }

    [Fact]
    public void RecordAcceptance_publishes_a_new_list_and_never_mutates_one_a_serializer_may_be_reading()
    {
        var settings = new AppSettings();
        var store = new LicenceAcceptanceStore(settings, new CatalogTimeProvider());
        ModelCatalog catalog = ModelCatalog.LoadDefault();

        store.RecordAcceptance(catalog.GetRequired("whisper-tiny"));
        List<LicenceAcceptance> published = settings.LicenceAcceptances;
        LicenceAcceptance[] before = [.. published];

        store.RecordAcceptance(catalog.GetRequired("whisper-base"));
        store.RecordAcceptance(catalog.GetRequired("whisper-tiny"));

        Assert.Equal(before, published);
        Assert.NotSame(published, settings.LicenceAcceptances);
        Assert.Equal(["whisper-base", "whisper-tiny"], settings.LicenceAcceptances.Select(a => a.ModelId).ToArray());
    }

    [Fact(Timeout = 15_000)]
    public async Task Concurrent_acceptances_while_settings_are_serialized_never_observe_a_modified_collection()
    {
        var settings = new AppSettings();
        var store = new LicenceAcceptanceStore(settings, new CatalogTimeProvider());
        ModelCatalogEntry[] entries = [.. ModelCatalog.LoadDefault().Entries.Take(4)];
        using var writersDone = new CancellationTokenSource();

        Task reader = Task.Run(() =>
        {
            while (!writersDone.IsCancellationRequested)
            {
                _ = SettingsJson.Serialize(settings);
            }
        }, TestContext.Current.CancellationToken);

        Task[] writers = [.. Enumerable.Range(0, 4).Select(w => Task.Run(() =>
        {
            for (int i = 0; i < 300; i++)
            {
                store.RecordAcceptance(entries[(w + i) % entries.Length]);
            }
        }, TestContext.Current.CancellationToken))];

        try
        {
            await Task.WhenAll(writers).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }
        finally
        {
            await writersDone.CancelAsync();
        }

        await reader.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(entries.Length, settings.LicenceAcceptances.Count);
        Assert.All(entries, e => Assert.True(store.HasAccepted(e)));
    }

    [Fact]
    public void Null_elements_in_LicenceAcceptances_are_ignored_without_throwing()
    {
        ModelCatalogEntry tiny = ModelCatalog.LoadDefault().GetRequired("whisper-tiny");
        ModelCatalogEntry baseModel = ModelCatalog.LoadDefault().GetRequired("whisper-base");
        var settings = new AppSettings
        {
            LicenceAcceptances =
            [
                null!,
                new LicenceAcceptance
                {
                    ModelId = tiny.Id,
                    Licence = tiny.Licence,
                    LicenceUrl = tiny.LicenceUrl,
                    AcceptedAt = new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero),
                },
                null!,
            ],
        };

        var store = new LicenceAcceptanceStore(settings, new CatalogTimeProvider());

        Assert.True(store.HasAccepted(tiny));
        Assert.False(store.HasAccepted(baseModel));

        IReadOnlyList<LicenceAcceptance> snapshot = store.GetAcceptances();
        Assert.Single(snapshot);
        Assert.Equal(tiny.Id, snapshot[0].ModelId);

        store.RecordAcceptance(baseModel);
        Assert.Equal(2, settings.LicenceAcceptances.Count);
        Assert.DoesNotContain(settings.LicenceAcceptances, item => item is null);
        Assert.True(store.HasAccepted(baseModel));
    }
}
