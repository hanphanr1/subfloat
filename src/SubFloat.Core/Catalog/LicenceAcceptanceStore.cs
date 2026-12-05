using SubFloat.Core.Settings;

namespace SubFloat.Core.Catalog;

/// <summary>Tracks user acceptance of model licences before download (SPEC §4.5).</summary>
public interface ILicenceAcceptanceStore
{
    /// <summary>Returns <c>true</c> only if the user accepted the exact model id, licence id, and licence URL.</summary>
    bool HasAccepted(ModelCatalogEntry entry);

    /// <summary>Records acceptance of <paramref name="entry"/> using the configured clock and returns the stored record.</summary>
    LicenceAcceptance RecordAcceptance(ModelCatalogEntry entry);

    /// <summary>Returns a point-in-time snapshot of recorded acceptances, newest last.</summary>
    IReadOnlyList<LicenceAcceptance> GetAcceptances();
}

/// <summary>
/// Thread-safe licence acceptance store backed by <see cref="AppSettings.LicenceAcceptances"/>.
/// Deduplicates entries by model id so the list stays bounded by the number of distinct models, newest last.
/// <para>
/// Copy-on-write: a change builds a new list and publishes it by replacing <see cref="AppSettings.LicenceAcceptances"/>,
/// so a settings serializer running on another thread (e.g. from <c>onChanged</c>) never sees a list being modified.
/// Published lists must be treated as read-only by everyone else.
/// </para>
/// </summary>
public sealed class LicenceAcceptanceStore : ILicenceAcceptanceStore
{
    private readonly Lock _gate = new();
    private readonly AppSettings _settings;
    private readonly TimeProvider _timeProvider;
    private readonly Action? _onChanged;

    public LicenceAcceptanceStore(
        AppSettings settings,
        TimeProvider? timeProvider = null,
        Action? onChanged = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _onChanged = onChanged;
    }

    public bool HasAccepted(ModelCatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        List<LicenceAcceptance> acceptances = Current();
        for (int i = acceptances.Count - 1; i >= 0; i--)
        {
            LicenceAcceptance? record = acceptances[i];
            if (record is null)
            {
                continue;
            }

            if (string.Equals(record.ModelId, entry.Id, StringComparison.OrdinalIgnoreCase))
            {
                return string.Equals(record.Licence, entry.Licence, StringComparison.Ordinal)
                    && string.Equals(record.LicenceUrl, entry.LicenceUrl, StringComparison.Ordinal);
            }
        }

        return false;
    }

    public LicenceAcceptance RecordAcceptance(ModelCatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ModelCatalogValidator.ValidateEntryAndThrow(entry);

        var record = new LicenceAcceptance
        {
            ModelId = entry.Id,
            Licence = entry.Licence,
            LicenceUrl = entry.LicenceUrl,
            AcceptedAt = _timeProvider.GetUtcNow(),
        };

        lock (_gate)
        {
            List<LicenceAcceptance> current = _settings.LicenceAcceptances ?? [];
            var next = new List<LicenceAcceptance>(current.Count + 1);
            foreach (LicenceAcceptance? existing in current)
            {
                if (existing is not null && !string.Equals(existing.ModelId, entry.Id, StringComparison.OrdinalIgnoreCase))
                {
                    next.Add(existing);
                }
            }

            next.Add(record);
            _settings.LicenceAcceptances = next;
        }

        // Raise callback outside lock (RULES-LIGHT stability rule).
        _onChanged?.Invoke();
        return record;
    }

    public IReadOnlyList<LicenceAcceptance> GetAcceptances()
    {
        List<LicenceAcceptance> acceptances = Current();
        var copy = new List<LicenceAcceptance>(acceptances.Count);
        for (int i = 0; i < acceptances.Count; i++)
        {
            LicenceAcceptance? item = acceptances[i];
            if (item is null)
            {
                continue;
            }

            copy.Add(new LicenceAcceptance
            {
                ModelId = item.ModelId,
                Licence = item.Licence,
                LicenceUrl = item.LicenceUrl,
                AcceptedAt = item.AcceptedAt,
            });
        }

        return copy;
    }

    private List<LicenceAcceptance> Current()
    {
        lock (_gate)
        {
            return _settings.LicenceAcceptances ?? [];
        }
    }
}
