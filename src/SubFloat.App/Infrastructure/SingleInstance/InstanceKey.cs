using System.IO;
using System.Security.Cryptography;
using System.Text;
using SubFloat.Core.Settings;

namespace SubFloat.App.Infrastructure.SingleInstance;

/// <summary>
/// Name of the single-instance objects. The standard install has one fixed key; a portable or <c>--data-dir</c> launch
/// is keyed by its data folder, so two portable copies (or parallel test runs) do not block each other while two
/// launches on the same folder still do. The key carries a hash, never the path.
/// </summary>
public static class InstanceKey
{
    public const string Standard = "SubFloat";

    public static string For(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Mode == AppDataMode.Standard)
        {
            return Standard;
        }

        string folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.SettingsDirectory)).ToUpperInvariant();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(folder));
        return Standard + "-" + Convert.ToHexStringLower(hash, 0, 8);
    }
}
