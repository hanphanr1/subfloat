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
/// A file that can never be opened (another Windows user, corruption, oversized) reads as empty; the next
/// <see cref="Set"/> replaces it and <see cref="Remove"/> deletes it. A file that is only busy for a moment (a backup or
/// scanner holding it) also reads as empty, but nothing is cached, so the next call reads it again; while it is busy,
/// <see cref="Set"/> refuses (so other secrets are not overwritten) and <see cref="Remove"/> leaves the file alone.
/// Exception messages never contain secret values.
/// </para>
/// </remarks>
public sealed class FileSecretStore : ISecretStore
{
    /// <summary>
    /// Largest secret file that is written or read (512 KiB); anything bigger is treated as unreadable. It covers the
    /// worst case <see cref="MaxEntries"/> × (<see cref="MaxNameChars"/> + <see cref="MaxSecretChars"/>) at 3 UTF-8 bytes
    /// per character (about 393 KB) plus the protector's overhead, and <see cref="Set"/> refuses anything that would not
    /// fit, so whatever is accepted can always be read back.
    /// </summary>
    public const int MaxFileBytes = 512 * 1024;

    /// <summary>Longest secret value accepted, in UTF-16 code units.</summary>
    public const int MaxSecretChars = 8 * 1024;

    /// <summary>Longest secret name accepted, in UTF-16 code units.</summary>
    public const int MaxNameChars = 128;

    /// <summary>Most secrets kept in one file.</summary>
    public const int MaxEntries = 16;

    private const byte FormatVersion = 1;
    private const string TempSuffix = ".tmp";
    private static readonly byte[] Magic = "SFSE"u8.ToArray();
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private enum ReadOutcome
    {
        /// <summary>The file was read, or there is no file.</summary>
        Loaded,

        /// <summary>The file exists but can never be opened (corrupt, oversized, sealed for another user).</summary>
        Unreadable,

        /// <summary>The file could not be read right now (locked, access briefly denied); try again later.</summary>
        Busy,
    }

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
            secret = null;
            return TryLoadLocked() is { } current && current.TryGetValue(name, out secret);
        }
    }

    public bool Contains(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (_gate)
        {
            return TryLoadLocked() is { } current && current.ContainsKey(name);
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
            // Writing over a file that could not be read now would drop the secrets inside it.
            Dictionary<string, Secret> current = TryLoadLocked()
                ?? throw new IOException("The secret file is in use; try again.");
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
            if (TryLoadLocked() is not { } current)
            {
                // Busy right now: never delete a file whose contents were not seen.
                return false;
            }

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

    /// <summary>The cached secrets, reading the file on first use; <see langword="null"/> while the file is busy.</summary>
    private Dictionary<string, Secret>? TryLoadLocked()
    {
        if (_secrets is not null)
        {
            return _secrets;
        }

        ReadOutcome outcome = ReadFileLocked(out Dictionary<string, Secret> read);
        if (outcome == ReadOutcome.Busy)
        {
            return null;
        }

        _secrets = read;
        return read;
    }

    private ReadOutcome ReadFileLocked(out Dictionary<string, Secret> secrets)
    {
        secrets = new Dictionary<string, Secret>(StringComparer.Ordinal);
        byte[]? raw = null;
        byte[]? opened = null;
        try
        {
            raw = ReadBounded();
            if (raw is null)
            {
                return ReadOutcome.Loaded;
            }

            if (raw.Length > MaxFileBytes
                || raw.Length <= Magic.Length + 1
                || !raw.AsSpan(0, Magic.Length).SequenceEqual(Magic)
                || raw[Magic.Length] != FormatVersion)
            {
                return ReadOutcome.Unreadable;
            }

            opened = _protector.Unprotect(raw[(Magic.Length + 1)..]);
            secrets = Parse(opened);
            return ReadOutcome.Loaded;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return ReadOutcome.Loaded;
        }
        catch (Exception ex) when (ex is CryptographicException or InvalidDataException)
        {
            return ReadOutcome.Unreadable;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ReadOutcome.Busy;
        }
        finally
        {
            if (opened is not null)
            {
                CryptographicOperations.ZeroMemory(opened);
            }
        }
    }

    /// <summary>
    /// Reads at most <see cref="MaxFileBytes"/> + 1 bytes from one open handle (no size-then-read race), so an oversized
    /// file never costs more than that. Returns <see langword="null"/> when there is no file.
    /// </summary>
    private byte[]? ReadBounded()
    {
        if (!File.Exists(_filePath))
        {
            return null;
        }

        using var stream = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
        long hint = stream.Length;
        if (hint > MaxFileBytes)
        {
            throw new InvalidDataException("Secret file is too large.");
        }

        byte[] buffer = new byte[(int)hint + 1];
        int total = 0;
        int read;
        while (total < buffer.Length && (read = stream.Read(buffer, total, buffer.Length - total)) > 0)
        {
            total += read;
        }

        if (total == buffer.Length)
        {
            // The file grew while it was being read: another writer is busy with it.
            throw new IOException("The secret file changed while it was read.");
        }

        return buffer[..total];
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

        if (Magic.Length + 1L + sealedPayload.Length > MaxFileBytes)
        {
            // Checked before any file is touched: a file this large would read back as unreadable.
            throw new InvalidOperationException($"The secret store is limited to {MaxFileBytes} bytes on disk.");
        }

        string? directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // A fresh name created with CreateNew: an existing file or link at that path is never opened or overwritten.
        string temp = $"{_filePath}.{Guid.NewGuid():N}{TempSuffix}";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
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
        // File.Delete is a no-op for a missing file but throws when the folder is missing (fresh profile).
        if (File.Exists(_filePath))
        {
            File.Delete(_filePath);
        }

        // Best effort: temp files left behind by an interrupted write.
        string? directory = Path.GetDirectoryName(_filePath);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            return;
        }

        try
        {
            foreach (string leftover in Directory.EnumerateFiles(directory, Path.GetFileName(_filePath) + ".*" + TempSuffix))
            {
                TryDelete(leftover);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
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

            if (!result.TryAdd(name, new Secret(value)))
            {
                throw new InvalidDataException("Secret file has a repeated entry.");
            }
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
        if (length < 0 || length > maxChars * 3 || length > payload.Length - offset)
        {
            throw new InvalidDataException("Secret file has an invalid entry length.");
        }

        string value;
        try
        {
            value = StrictUtf8.GetString(payload.Slice(offset, length));
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException("Secret file has an entry that is not valid text.");
        }

        if (value.Length > maxChars)
        {
            throw new InvalidDataException("Secret file has an entry that is too long.");
        }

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
