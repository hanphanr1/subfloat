using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Whisper.net;

namespace SubFloat.Engines.Compute;

/// <summary>Provides the current runtime + GPU driver fingerprint used to invalidate cached probe results.</summary>
public interface IRuntimeFingerprintProvider
{
    string GetFingerprint();
}

/// <summary>Structured inputs hashed into a <see cref="ComputeRuntimeFingerprint"/>.</summary>
public sealed record RuntimeFingerprintInputs(
    string AppVersion,
    string WhisperAssemblyVersion,
    string OsDescription,
    string VulkanRuntimeStamp,
    string GpuDriverStamp);

/// <summary>Computes a deterministic, opaque fingerprint string from runtime and GPU driver metadata.</summary>
public static class ComputeRuntimeFingerprint
{
    public const string FormatPrefix = "v1:";

    /// <summary>
    /// Hashes all fields with SHA-256 (length-prefixed UTF-8) and returns <c>v1:&lt;32 lowercase hex chars&gt;</c>.
    /// Raw file paths, driver descriptions, and OS details never appear in the returned fingerprint.
    /// </summary>
    public static string Compute(RuntimeFingerprintInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);

        var sb = new StringBuilder(256);
        AppendField(sb, inputs.AppVersion);
        AppendField(sb, inputs.WhisperAssemblyVersion);
        AppendField(sb, inputs.OsDescription);
        AppendField(sb, inputs.VulkanRuntimeStamp);
        AppendField(sb, inputs.GpuDriverStamp);

        byte[] payload = Encoding.UTF8.GetBytes(sb.ToString());
        byte[] hash = SHA256.HashData(payload);
        string hex = Convert.ToHexStringLower(hash.AsSpan(0, 16));
        return FormatPrefix + hex;
    }

    private static void AppendField(StringBuilder sb, string? value)
    {
        string normalized = value ?? string.Empty;
        sb.Append(normalized.Length.ToString(CultureInfo.InvariantCulture));
        sb.Append(':');
        sb.Append(normalized);
        sb.Append('\n');
    }
}

/// <summary>
/// Collects runtime, Whisper.net, Vulkan binary, and Windows Vulkan loader/driver metadata and hashes it into
/// an opaque fingerprint. Read-only and bounded; never throws on missing drivers or restricted registry access.
/// </summary>
public sealed class RuntimeFingerprintProvider : IRuntimeFingerprintProvider
{
    private readonly string _baseDirectory;
    private readonly Func<string>? _driverStampOverride;

    public RuntimeFingerprintProvider(string? baseDirectory = null, Func<string>? driverStampOverride = null)
    {
        _baseDirectory = string.IsNullOrWhiteSpace(baseDirectory)
            ? AppContext.BaseDirectory
            : baseDirectory;
        _driverStampOverride = driverStampOverride;
    }

    public string GetFingerprint()
    {
        var inputs = new RuntimeFingerprintInputs(
            AppVersion: GetAssemblyVersion(typeof(RuntimeFingerprintProvider).Assembly),
            WhisperAssemblyVersion: GetAssemblyVersion(typeof(WhisperFactory).Assembly),
            OsDescription: string.Create(
                CultureInfo.InvariantCulture,
                $"{Environment.OSVersion.Platform}|{Environment.OSVersion.Version}|{RuntimeInformation.ProcessArchitecture}"),
            VulkanRuntimeStamp: VulkanRuntimeLocator.ComputeRuntimeStamp(_baseDirectory),
            GpuDriverStamp: _driverStampOverride is not null ? _driverStampOverride() : CollectDriverStamp());

        return ComputeRuntimeFingerprint.Compute(inputs);
    }

    private static string GetAssemblyVersion(Assembly assembly)
    {
        string? informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            return informational.Trim();
        }

        return assembly.GetName().Version?.ToString() ?? "0.0.0.0";
    }

    private static string CollectDriverStamp()
    {
        if (!OperatingSystem.IsWindows())
        {
            return "non-windows";
        }

        var parts = new List<string>(8);

        try
        {
            string vulkanLoader = Path.Combine(Environment.SystemDirectory, "vulkan-1.dll");
            if (File.Exists(vulkanLoader))
            {
                var fileInfo = new FileInfo(vulkanLoader);
                FileVersionInfo versionInfo = FileVersionInfo.GetVersionInfo(vulkanLoader);
                parts.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"vk-loader:{versionInfo.FileVersion ?? string.Empty}:{fileInfo.Length}:{fileInfo.LastWriteTimeUtc.Ticks}"));
            }
            else
            {
                parts.Add("vk-loader:missing");
            }
        }
        catch (Exception)
        {
            parts.Add("vk-loader:unreadable");
        }

        string? icdEnv = Environment.GetEnvironmentVariable("VK_ICD_FILENAMES");
        string? driverFilesEnv = Environment.GetEnvironmentVariable("VK_DRIVER_FILES");
        if (!string.IsNullOrEmpty(icdEnv))
        {
            parts.Add("vk-icd-env:" + icdEnv);
        }

        if (!string.IsNullOrEmpty(driverFilesEnv))
        {
            parts.Add("vk-driver-env:" + driverFilesEnv);
        }

        WindowsRegistryDriverProbe.AppendDriverEntries(parts);

        return parts.Count > 0 ? string.Join('|', parts) : "none";
    }

    /// <summary>
    /// Minimal read-only Windows registry reader over <c>advapi32.dll</c> to detect Vulkan ICD and display driver updates
    /// without adding extra NuGet dependencies to <c>SubFloat.Engines</c>.
    /// </summary>
    private static class WindowsRegistryDriverProbe
    {
        private static readonly nint HkeyLocalMachine = unchecked((int)0x80000002);
        private const uint KeyRead = 0x20019;
        private const int ErrorSuccess = 0;
        private const int ErrorNoMoreItems = 259;
        private const int MaxAdapterSlots = 8;
        private const int MaxIcdValues = 32;

        public static void AppendDriverEntries(List<string> destination)
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            try
            {
                AppendVulkanIcdDrivers(destination);
            }
            catch (Exception)
            {
            }

            try
            {
                AppendDisplayAdapterDrivers(destination);
            }
            catch (Exception)
            {
            }
        }

        private static void AppendVulkanIcdDrivers(List<string> destination)
        {
            if (RegOpenKeyExW(HkeyLocalMachine, @"SOFTWARE\Khronos\Vulkan\Drivers", 0, KeyRead, out nint key) != ErrorSuccess)
            {
                return;
            }

            try
            {
                var names = new List<string>();
                char[] nameBuffer = new char[512];
                for (uint index = 0; index < MaxIcdValues; index++)
                {
                    uint nameLen = (uint)nameBuffer.Length;
                    int status = RegEnumValueW(key, index, nameBuffer, ref nameLen, 0, out _, 0, 0);
                    if (status == ErrorNoMoreItems)
                    {
                        break;
                    }

                    if (status == ErrorSuccess && nameLen > 0)
                    {
                        names.Add(new string(nameBuffer, 0, (int)nameLen));
                    }
                }

                names.Sort(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < names.Count; i++)
                {
                    string icdPath = names[i];
                    long stamp = 0;
                    try
                    {
                        if (File.Exists(icdPath))
                        {
                            stamp = File.GetLastWriteTimeUtc(icdPath).Ticks;
                        }
                    }
                    catch (Exception)
                    {
                    }

                    destination.Add(string.Create(CultureInfo.InvariantCulture, $"icd:{icdPath}:{stamp}"));
                }
            }
            finally
            {
                _ = RegCloseKey(key);
            }
        }

        private static void AppendDisplayAdapterDrivers(List<string> destination)
        {
            const string DisplayClassBase = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
            for (int slot = 0; slot < MaxAdapterSlots; slot++)
            {
                string subKey = string.Create(CultureInfo.InvariantCulture, $"{DisplayClassBase}\\{slot:D4}");
                if (RegOpenKeyExW(HkeyLocalMachine, subKey, 0, KeyRead, out nint key) != ErrorSuccess)
                {
                    continue;
                }

                try
                {
                    string? driverVersion = ReadRegistryString(key, "DriverVersion");
                    string? driverDate = ReadRegistryString(key, "DriverDate");
                    if (!string.IsNullOrEmpty(driverVersion) || !string.IsNullOrEmpty(driverDate))
                    {
                        destination.Add(string.Create(CultureInfo.InvariantCulture, $"gpu{slot}:{driverVersion ?? string.Empty}:{driverDate ?? string.Empty}"));
                    }
                }
                finally
                {
                    _ = RegCloseKey(key);
                }
            }
        }

        private static string? ReadRegistryString(nint key, string valueName)
        {
            uint dataBytes = 512;
            byte[] buffer = new byte[dataBytes];
            int status = RegQueryValueExW(key, valueName, 0, out uint valueType, buffer, ref dataBytes);
            // REG_SZ (1) or REG_EXPAND_SZ (2)
            if (status != ErrorSuccess || (valueType != 1 && valueType != 2) || dataBytes < 2)
            {
                return null;
            }

            int byteCount = (int)Math.Min(dataBytes, (uint)buffer.Length);
            string decoded = Encoding.Unicode.GetString(buffer, 0, byteCount);
            int nul = decoded.IndexOf('\0');
            return nul >= 0 ? decoded[..nul] : decoded;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int RegOpenKeyExW(
            nint hKey,
            string lpSubKey,
            uint ulOptions,
            uint samDesired,
            out nint phkResult);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int RegEnumValueW(
            nint hKey,
            uint dwIndex,
            [Out] char[] lpValueName,
            ref uint lpcchValueName,
            nint lpReserved,
            out uint lpType,
            nint lpData,
            nint lpcbData);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int RegQueryValueExW(
            nint hKey,
            string lpValueName,
            nint lpReserved,
            out uint lpType,
            [Out] byte[] lpData,
            ref uint lpcbData);

        [DllImport("advapi32.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int RegCloseKey(nint hKey);
    }
}
