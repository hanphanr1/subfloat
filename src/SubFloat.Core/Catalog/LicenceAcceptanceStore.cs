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
/// Thread-safe licence acceptance store backed by <see cref="AppSettings.LicenceAcceptances"/> (or any list).
/// Deduplicates entries by model id so the list stays bounded by the number of distinct models, newest last.
/// </summary>
public sealed class LicenceAcceptanceStore : ILicenceAcceptanceStore
{
    private readonly Lock _gate = new();
    private readonly IList<LicenceAcceptance> _acceptances;
    private readonly TimeProvider _timeProvider;
    private readonly Action? _onChanged;

    public LicenceAcceptanceStore(
        AppSettings settings,
        TimeProvider? timeProvider = null,
        Action? onChanged = null)
        : this((settings ?? throw new ArgumentNullException(nameof(settings))).LicenceAcceptances, timeProvider, onChanged)
    {
    }

    public LicenceAcceptanceStore(
        IList<LicenceAcceptance> acceptances,
        TimeProvider? timeProvider = null,
        Action? onChanged = null)
    {
        ArgumentNullException.ThrowIfNull(acceptances);
        _acceptances = acceptances;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _onChanged = onChanged;
    }

    public bool HasAccepted(ModelCatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        lock (_gate)
        {
            for (int i = _acceptances.Count - 1; i >= 0; i--)
            {
                LicenceAcceptance record = _acceptances[i];
                if (string.Equals(record.ModelId, entry.Id, StringComparison.OrdinalIgnoreCase))
                {
                    return string.Equals(record.Licence, entry.Licence, StringComparison.Ordinal)
                        && string.Equals(record.LicenceUrl, entry.LicenceUrl, StringComparison.Ordinal);
                }
            }

            return false;
        }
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
            for (int i = _acceptances.Count - 1; i >= 0; i--)
            {
                if (string.Equals(_acceptances[i].ModelId, entry.Id, StringComparison.OrdinalIgnoreCase))
                {
                    _acceptances.RemoveAt(i);
                }
            }

            _acceptances.Add(record);
        }

        // Raise callback outside lock (RULES-LIGHT stability rule).
        _onChanged?.Invoke();
        return record;
    }

    public IReadOnlyList<LicenceAcceptance> GetAcceptances()
    {
        lock (_gate)
        {
            var copy = new LicenceAcceptance[_acceptances.Count];
            for (int i = 0; i < _acceptances.Count; i++)
            {
                LicenceAcceptance item = _acceptances[i];
                copy[i] = new LicenceAcceptance
                {
                    ModelId = item.ModelId,
                    Licence = item.Licence,
                    LicenceUrl = item.LicenceUrl,
                    AcceptedAt = item.AcceptedAt,
                };
            }

            return copy;
        }
    }
}
