using System.Text.Json;
using System.Text.Json.Serialization;

namespace SubFloat.Core.Catalog;

/// <summary>
/// Validated, immutable catalog of downloadable models loaded from the embedded <c>catalog.json</c>
/// resource or a caller-supplied JSON document.
/// </summary>
public sealed class ModelCatalog
{
    /// <summary>Manifest resource name for the embedded catalog JSON.</summary>
    public const string EmbeddedResourceName = "SubFloat.Core.Catalog.catalog.json";

    /// <summary>Maximum catalog JSON payload accepted by <see cref="LoadFromStream"/> (256 KiB).</summary>
    public const int MaxCatalogJsonBytes = 256 * 1024;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
        Converters =
        {
            new StrictModelRoleConverter(),
            new StrictModelPublicationStateConverter(),
        },
    };

    private static readonly Lazy<ModelCatalog> DefaultCatalog = new(LoadEmbeddedCatalog, LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly Dictionary<string, ModelCatalogEntry> _byId;

    private ModelCatalog(IReadOnlyList<ModelCatalogEntry> entries)
    {
        Entries = entries;
        _byId = new Dictionary<string, ModelCatalogEntry>(entries.Count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < entries.Count; i++)
        {
            ModelCatalogEntry entry = entries[i];
            _byId[entry.Id] = entry;
        }
    }

    public IReadOnlyList<ModelCatalogEntry> Entries { get; }

    /// <summary>Returns the lazily loaded, validated embedded catalog.</summary>
    public static ModelCatalog LoadDefault() => DefaultCatalog.Value;

    /// <summary>Parses and validates a model catalog from a JSON string.</summary>
    public static ModelCatalog LoadFromJson(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxCatalogJsonBytes)
        {
            throw new ModelCatalogValidationException([$"Catalog JSON exceeds the {MaxCatalogJsonBytes} byte limit."]);
        }

        CatalogDocument? doc;
        try
        {
            doc = JsonSerializer.Deserialize<CatalogDocument>(json, SerializerOptions);
        }
        catch (JsonException ex)
        {
            throw new ModelCatalogValidationException([$"Malformed catalog JSON: {ex.Message}"]);
        }

        return BuildValidated(doc);
    }

    /// <summary>Parses and validates a model catalog from a stream bounded to <see cref="MaxCatalogJsonBytes"/>.</summary>
    public static ModelCatalog LoadFromStream(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        using var ms = new MemoryStream();
        byte[] buffer = new byte[4096];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (ms.Length + read > MaxCatalogJsonBytes)
            {
                throw new ModelCatalogValidationException([$"Catalog JSON exceeds the {MaxCatalogJsonBytes} byte limit."]);
            }

            ms.Write(buffer, 0, read);
        }

        ms.Position = 0;
        CatalogDocument? doc;
        try
        {
            doc = JsonSerializer.Deserialize<CatalogDocument>(ms, SerializerOptions);
        }
        catch (JsonException ex)
        {
            throw new ModelCatalogValidationException([$"Malformed catalog JSON: {ex.Message}"]);
        }

        return BuildValidated(doc);
    }

    public ModelCatalogEntry? FindById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        return _byId.TryGetValue(id.Trim(), out ModelCatalogEntry? entry) ? entry : null;
    }

    public ModelCatalogEntry GetRequired(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return FindById(id) ?? throw new KeyNotFoundException($"Model '{id}' is not in the catalog.");
    }

    public IReadOnlyList<ModelCatalogEntry> GetByRole(ModelRole role)
    {
        var matches = new List<ModelCatalogEntry>();
        for (int i = 0; i < Entries.Count; i++)
        {
            if (Entries[i].Role == role)
            {
                matches.Add(Entries[i]);
            }
        }

        return matches;
    }

    /// <summary>
    /// Returns the default published model for <paramref name="role"/>, or <c>null</c> when no default is declared
    /// or the designated default entry is still <see cref="ModelPublicationState.Unpublished"/>.
    /// </summary>
    public ModelCatalogEntry? GetDefault(ModelRole role)
    {
        for (int i = 0; i < Entries.Count; i++)
        {
            if (Entries[i].Role == role && Entries[i].IsDefault && Entries[i].IsPublished)
            {
                return Entries[i];
            }
        }

        return null;
    }

    private static ModelCatalog LoadEmbeddedCatalog()
    {
        using Stream? stream = typeof(ModelCatalog).Assembly.GetManifestResourceStream(EmbeddedResourceName);
        if (stream is null)
        {
            throw new InvalidOperationException($"Embedded model catalog resource '{EmbeddedResourceName}' was not found.");
        }

        return LoadFromStream(stream);
    }

    private static ModelCatalog BuildValidated(CatalogDocument? doc)
    {
        if (doc?.Entries is null)
        {
            throw new ModelCatalogValidationException(["Catalog JSON must contain an 'entries' array."]);
        }

        var snapshot = new ModelCatalogEntry[doc.Entries.Count];
        for (int i = 0; i < doc.Entries.Count; i++)
        {
            CatalogEntryDto? dto = doc.Entries[i];
            snapshot[i] = dto is null ? null! : dto.ToEntry();
        }

        ModelCatalogValidator.ValidateCatalogAndThrow(snapshot);
        return new ModelCatalog(snapshot);
    }

    private sealed class CatalogDocument
    {
        public List<CatalogEntryDto?>? Entries { get; set; }
    }

    private sealed class CatalogEntryDto
    {
        public string? Id { get; set; }
        public ModelRole Role { get; set; }
        public string? FileName { get; set; }
        public string? DownloadUrl { get; set; }
        public long Bytes { get; set; }
        public string? Sha256 { get; set; }
        public ModelCatalogArchive? Archive { get; set; }
        public List<ModelCatalogFile>? Files { get; set; }
        public ModelPublicationState PublicationState { get; set; } = ModelPublicationState.Published;
        public string? UpstreamSource { get; set; }
        public string? ConversionNote { get; set; }
        public string? Licence { get; set; }
        public string? LicenceUrl { get; set; }
        public string? Attribution { get; set; }
        public bool IsDefault { get; set; }

        public ModelCatalogEntry ToEntry() => new(
            Id: Id ?? string.Empty,
            Role: Role,
            FileName: FileName ?? string.Empty,
            DownloadUrl: DownloadUrl ?? string.Empty,
            Bytes: Bytes,
            Sha256: Sha256 ?? string.Empty,
            Licence: Licence ?? string.Empty,
            LicenceUrl: LicenceUrl ?? string.Empty,
            Attribution: Attribution ?? string.Empty,
            IsDefault: IsDefault)
        {
            Archive = Archive,
            Files = Files?.ToArray(),
            PublicationState = PublicationState,
            UpstreamSource = UpstreamSource,
            ConversionNote = ConversionNote,
        };
    }

    private sealed class StrictModelRoleConverter : JsonConverter<ModelRole>
    {
        public override ModelRole Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.String)
            {
                throw new JsonException("Model role must be a string.");
            }

            string? text = reader.GetString();
            if (Enum.TryParse<ModelRole>(text, ignoreCase: true, out ModelRole role) && Enum.IsDefined(role))
            {
                return role;
            }

            throw new JsonException($"Unknown model role '{text}'.");
        }

        public override void Write(Utf8JsonWriter writer, ModelRole value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString());
    }

    private sealed class StrictModelPublicationStateConverter : JsonConverter<ModelPublicationState>
    {
        public override ModelPublicationState Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.String)
            {
                throw new JsonException("Model publicationState must be a string.");
            }

            string? text = reader.GetString();
            if (Enum.TryParse<ModelPublicationState>(text, ignoreCase: true, out ModelPublicationState state) && Enum.IsDefined(state))
            {
                return state;
            }

            throw new JsonException($"Unknown model publicationState '{text}'.");
        }

        public override void Write(Utf8JsonWriter writer, ModelPublicationState value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString());
    }
}
