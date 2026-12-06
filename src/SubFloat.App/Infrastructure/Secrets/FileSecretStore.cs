using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using SubFloat.Core.Settings;

namespace SubFloat.App.Infrastructure.Secrets;

/// <summary>
/// <see cref="ISecretStore"/> kept in one sealed file (<see cref="AppPaths.SecretsFile"/>), apart from <c>settings.json</c>.
/// The whole payload is sealed by an <see cref="ISecretProtector"/> (DPAPI CurrentUser on Windows), so neither names nor
/// values are stored in plain text. Removing the last secret deletes the file.
/// </summary>
/// <remarks>
/// <para>
/// Nothing is read until the first call (no I/O at startup). After that the opened secrets stay in memory, bounded by
/// <see cref="MaxEntries"/> × <see cref="MaxSecretChars"/>, so a translation request never re-reads the file.
/// Writes are atomic (temp file + replace); a failed write leaves the previous file and the in-memory state unchanged.
/// Plain byte buffers used for sealing and opening are zeroed after use.
/// </para>
/// <para>
/// A file that cannot be opened (another Windows user, corruption, oversized) reads as empty; the next
/// <see cref="Set"/> replaces it and <see cref="Remove"/> deletes it. Exception messages never contain secret values.
/// </para>
/// </remarks>
public sealed class FileSecretStore : ISecretStore
{
    /// <summary>Largest secret file that is read (64 KiB); anything bigger is treated as unreadable.</summary>
    public const int MaxFileBytes = 64 * 1024;

    /// <summary>Longest secret value accepted, in UTF-16 code units.</summary>
    public const int MaxSecretChars = 8 * 1024;

    /// <summary>Longest secret name accepted, in UTF-16 code units.</summary>
    public const int MaxNameChars = 128;

    /// <summary>Most secrets kept in one file.</summary>
    public const int MaxEntries = 16;

    private const byte FormatVersion = 1;
    private static readonly byte[] Magic = "SFSE"u8.ToArray();

    private readonly string _filePath;
    private readonly ISecretProtector _protector;
    private readonly Lock _gate = new();
    private Dictionary<string, Secret>? _secrets;

    public FileSecretStore(string filePath, ISecretProtector protector)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(protector);
        _filePath = Path.GetFullPath(filePath);
        _protector = protector;
    }

    public bool TryGet(string name, [NotNullWhen(true)] out Secret? secret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (_gate)
        {
            return LoadedLocked().TryGetValue(name, out secret);
        }
    }

    public bool Contains(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (_gate)
        {
            return LoadedLocked().ContainsKey(name);
        }
    }

    public void Set(string name, Secret secret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(secret);
        if (name.Length > MaxNameChars)
        {
            throw new ArgumentException($"Secret names are limited to {MaxNameChars} characters.", nameof(name));
        }

        if (secret.Reveal().Length > MaxSecretChars)
        {
            throw new ArgumentException($"Secrets are limited to {MaxSecretChars} characters.", nameof(secret));
        }

        lock (_gate)
        {
            Dictionary<string, Secret> current = LoadedLocked();
            if (!current.ContainsKey(name) && current.Count >= MaxEntries)
            {
                throw new InvalidOperationException($"The secret store holds at most {MaxEntries} entries.");
            }

            var next = new Dictionary<string, Secret>(current, StringComparer.Ordinal) { [name] = secret };
            WriteLocked(next);
            _secrets = next;
        }
    }

    public bool Remove(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (_gate)
        {
            Dictionary<string, Secret> current = LoadedLocked();
            if (!current.ContainsKey(name))
            {
                // Nothing readable is left: also clear an unreadable leftover so "remove" always ends with no file.
                if (current.Count == 0)
                {
                    DeleteFileLocked();
                }

                return false;
            }

            var next = new Dictionary<string, Secret>(current, StringComparer.Ordinal);
            next.Remove(name);
            if (next.Count == 0)
            {
                DeleteFileLocked();
            }
            else
            {
                WriteLocked(next);
            }

            _secrets = next;
            return true;
        }
    }

    /// <summary>Never shows the path (it contains the user name) or any secret.</summary>
    public override string ToString() => nameof(FileSecretStore);

    private Dictionary<string, Secret> LoadedLocked() => _secrets ??= ReadFileLocked();

    private Dictionary<string, Secret> ReadFileLocked()
    {
        byte[]? opened = null;
        try
        {
            var info = new FileInfo(_filePath);
            if (!info.Exists || info.Length > MaxFileBytes || info.Length <= Magic.Length + 1)
            {
                return new Dictionary<string, Secret>(StringComparer.Ordinal);
            }

            byte[] raw = File.ReadAllBytes(_filePath);
            if (raw.Length > MaxFileBytes
                || !raw.AsSpan(0, Magic.Length).SequenceEqual(Magic)
                || raw[Magic.Length] != FormatVersion)
            {
                return new Dictionary<string, Secret>(StringComparer.Ordinal);
            }

            opened = _protector.Unprotect(raw[(Magic.Length + 1)..]);
            return Parse(opened);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or InvalidDataException)
        {
            return new Dictionary<string, Secret>(StringComparer.Ordinal);
        }
        finally
        {
            if (opened is not null)
            {
                CryptographicOperations.ZeroMemory(opened);
            }
        }
    }

    private void WriteLocked(Dictionary<string, Secret> secrets)
    {
        byte[] plain = Serialize(secrets);
        byte[] sealedPayload;
        try
        {
            sealedPayload = _protector.Protect(plain);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }

        string? directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string temp = _filePath + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(Magic);
                stream.WriteByte(FormatVersion);
                stream.Write(sealedPayload);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, _filePath, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    private void DeleteFileLocked()
    {
        File.Delete(_filePath);
        TryDelete(_filePath + ".tmp");
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // Layout (little-endian): int32 count, then per entry int32 nameBytes, name UTF-8, int32 valueBytes, value UTF-8.
    private static byte[] Serialize(Dictionary<string, Secret> secrets)
    {
        int size = sizeof(int);
        foreach ((string name, Secret secret) in secrets)
        {
            size += (2 * sizeof(int)) + Encoding.UTF8.GetByteCount(name) + Encoding.UTF8.GetByteCount(secret.Reveal());
        }

        byte[] buffer = new byte[size];
        Span<byte> span = buffer;
        BinaryPrimitives.WriteInt32LittleEndian(span, secrets.Count);
        int offset = sizeof(int);
        foreach ((string name, Secret secret) in secrets)
        {
            offset += WriteString(span[offset..], name);
            offset += WriteString(span[offset..], secret.Reveal());
        }

        return buffer;
    }

    private static int WriteString(Span<byte> destination, string value)
    {
        int written = Encoding.UTF8.GetBytes(value, destination[sizeof(int)..]);
        BinaryPrimitives.WriteInt32LittleEndian(destination, written);
        return sizeof(int) + written;
    }

    private static Dictionary<string, Secret> Parse(ReadOnlySpan<byte> payload)
    {
        int count = ReadInt(payload, 0);
        if (count < 0 || count > MaxEntries)
        {
            throw new InvalidDataException("Secret file has an invalid entry count.");
        }

        var result = new Dictionary<string, Secret>(count, StringComparer.Ordinal);
        int offset = sizeof(int);
        for (int i = 0; i < count; i++)
        {
            string name = ReadString(payload, ref offset, MaxNameChars);
            string value = ReadString(payload, ref offset, MaxSecretChars);
            if (name.Length == 0 || value.Length == 0)
            {
                throw new InvalidDataException("Secret file has an empty entry.");
            }

            result[name] = new Secret(value);
        }

        if (offset != payload.Length)
        {
            throw new InvalidDataException("Secret file has trailing data.");
        }

        return result;
    }

    private static string ReadString(ReadOnlySpan<byte> payload, ref int offset, int maxChars)
    {
        int length = ReadInt(payload, offset);
        offset += sizeof(int);
        if (length < 0 || length > maxChars * 4 || length > payload.Length - offset)
        {
            throw new InvalidDataException("Secret file has an invalid entry length.");
        }

        string value = Encoding.UTF8.GetString(payload.Slice(offset, length));
        offset += length;
        return value;
    }

    private static int ReadInt(ReadOnlySpan<byte> payload, int offset)
    {
        if (offset < 0 || payload.Length - offset < sizeof(int))
        {
            throw new InvalidDataException("Secret file is truncated.");
        }

        return BinaryPrimitives.ReadInt32LittleEndian(payload[offset..]);
    }
}
