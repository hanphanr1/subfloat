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
        var store = new LicenceAcceptanceStore(settings.LicenceAcceptances, clock);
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
        var store = new LicenceAcceptanceStore([], clock);
        ModelCatalogEntry entry = ModelCatalog.LoadDefault().GetRequired("whisper-tiny");

        store.RecordAcceptance(entry);
        Assert.True(store.HasAccepted(entry));

        ModelCatalogEntry changedLicence = entry with { Licence = "Apache-2.0" };
        ModelCatalogEntry changedUrl = entry with { LicenceUrl = "https://spdx.org/licenses/Apache-2.0.html" };

        Assert.False(store.HasAccepted(changedLicence));
        Assert.False(store.HasAccepted(changedUrl));
    }
}
