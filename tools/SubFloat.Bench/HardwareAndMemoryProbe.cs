using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using SubFloat.Engines.Compute;

namespace SubFloat.Bench;

internal readonly record struct MemorySnapshot(
    double RssMb,
    double PeakRssMb,
    double ManagedHeapMb);

internal static class HardwareAndMemoryProbe
{
    private const double BytesPerMiB = 1024.0 * 1024.0;

    public static BenchEnvironment CaptureEnvironment()
    {
        (string cpuModel, int? physicalCores) = ReadCpuInfo();
        return new BenchEnvironment(
            TimestampUtc: DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            CpuModel: cpuModel,
            LogicalCores: Environment.ProcessorCount,
            // Windows has no /proc/cpuinfo: fall back to the topology the ASR thread budget uses.
            PhysicalCores: physicalCores ?? CpuTopology.PhysicalCoreCount,
            OsDescription: RuntimeInformation.OSDescription.Trim(),
            Architecture: RuntimeInformation.ProcessArchitecture.ToString(),
            Runtime: RuntimeInformation.FrameworkDescription.Trim());
    }

    public static MemorySnapshot CaptureMemory(bool forceGc = false)
    {
        if (forceGc)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        double managedMb = RoundMb(GC.GetTotalMemory(forceFullCollection: false) / BytesPerMiB);
        if (OperatingSystem.IsLinux() && TryReadLinuxProcStatus(out double rssMb, out double hwmMb))
        {
            return new MemorySnapshot(RoundMb(rssMb), RoundMb(Math.Max(rssMb, hwmMb)), managedMb);
        }

        using var process = Process.GetCurrentProcess();
        process.Refresh();
        double wsMb = process.WorkingSet64 / BytesPerMiB;
        double peakWsMb = process.PeakWorkingSet64 > 0 ? process.PeakWorkingSet64 / BytesPerMiB : wsMb;
        return new MemorySnapshot(RoundMb(wsMb), RoundMb(Math.Max(wsMb, peakWsMb)), managedMb);
    }

    private static (string CpuModel, int? PhysicalCores) ReadCpuInfo()
    {
        if (OperatingSystem.IsLinux())
        {
            try
            {
                if (File.Exists("/proc/cpuinfo"))
                {
                    string? modelName = null;
                    int? cpuCores = null;
                    var socketCorePairs = new HashSet<(int Socket, int Core)>();
                    int currentSocket = -1;
                    int currentCore = -1;

                    foreach (string line in File.ReadLines("/proc/cpuinfo"))
                    {
                        if (string.IsNullOrWhiteSpace(line))
                        {
                            if (currentSocket >= 0 && currentCore >= 0)
                            {
                                socketCorePairs.Add((currentSocket, currentCore));
                            }

                            currentSocket = -1;
                            currentCore = -1;
                            continue;
                        }

                        int colon = line.IndexOf(':', StringComparison.Ordinal);
                        if (colon <= 0)
                        {
                            continue;
                        }

                        ReadOnlySpan<char> key = line.AsSpan(0, colon).Trim();
                        string value = line[(colon + 1)..].Trim();
                        if (modelName is null
                            && (key.Equals("model name", StringComparison.OrdinalIgnoreCase)
                                || key.Equals("Hardware", StringComparison.OrdinalIgnoreCase)))
                        {
                            modelName = value;
                        }
                        else if (cpuCores is null
                            && key.Equals("cpu cores", StringComparison.OrdinalIgnoreCase)
                            && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedCores)
                            && parsedCores > 0)
                        {
                            cpuCores = parsedCores;
                        }
                        else if (key.Equals("physical id", StringComparison.OrdinalIgnoreCase)
                            && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int socket))
                        {
                            currentSocket = socket;
                        }
                        else if (key.Equals("core id", StringComparison.OrdinalIgnoreCase)
                            && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int core))
                        {
                            currentCore = core;
                        }
                    }

                    if (currentSocket >= 0 && currentCore >= 0)
                    {
                        socketCorePairs.Add((currentSocket, currentCore));
                    }

                    int? physical = socketCorePairs.Count > 0 ? socketCorePairs.Count : cpuCores;
                    if (!string.IsNullOrWhiteSpace(modelName))
                    {
                        return (modelName, physical);
                    }
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
        else if (OperatingSystem.IsWindows())
        {
            string? procId = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER");
            if (!string.IsNullOrWhiteSpace(procId))
            {
                return (procId.Trim(), null);
            }
        }

        return ($"{RuntimeInformation.ProcessArchitecture} CPU", null);
    }

    private static bool TryReadLinuxProcStatus(out double rssMb, out double hwmMb)
    {
        rssMb = 0;
        hwmMb = 0;
        bool hasRss = false;
        bool hasHwm = false;

        try
        {
            foreach (string line in File.ReadLines("/proc/self/status"))
            {
                if (!hasRss && line.StartsWith("VmRSS:", StringComparison.Ordinal))
                {
                    if (TryParseProcKilobytes(line["VmRSS:".Length..], out double kb))
                    {
                        rssMb = kb / 1024.0;
                        hasRss = true;
                    }
                }
                else if (!hasHwm && line.StartsWith("VmHWM:", StringComparison.Ordinal))
                {
                    if (TryParseProcKilobytes(line["VmHWM:".Length..], out double kb))
                    {
                        hwmMb = kb / 1024.0;
                        hasHwm = true;
                    }
                }

                if (hasRss && hasHwm)
                {
                    break;
                }
            }
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }

        if (!hasHwm && hasRss)
        {
            hwmMb = rssMb;
        }

        return hasRss;
    }

    private static bool TryParseProcKilobytes(string remainder, out double kilobytes)
    {
        string trimmed = remainder.Trim();
        int space = trimmed.IndexOf(' ', StringComparison.Ordinal);
        string number = space > 0 ? trimmed[..space] : trimmed;
        return double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out kilobytes);
    }

    private static double RoundMb(double value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
}
