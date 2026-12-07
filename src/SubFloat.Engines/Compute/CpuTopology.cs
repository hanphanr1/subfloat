using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using System.Text;

namespace SubFloat.Engines.Compute;

/// <summary>
/// Physical core count and CPU SIMD features for sizing the ASR decode thread pool. whisper.cpp scales with physical
/// cores: two threads on the SMT siblings of one core share its caches and vector units, so a 4-core/8-thread CPU decodes
/// best with four threads, not eight.
/// </summary>
/// <remarks>
/// Windows reads <c>GetLogicalProcessorInformationEx(RelationProcessorCore)</c>; Linux reads the sysfs core sibling lists.
/// When neither answers, SMT is assumed and half the logical processors (at least one) are reported. The probe runs once
/// per process and caches a single integer.
/// </remarks>
public static class CpuTopology
{
    private const int RelationProcessorCore = 0;
    private const int ErrorInsufficientBuffer = 122;
    private const int MaxInfoBytes = 1 << 20;

    private static readonly Lazy<int> Physical = new(() => Resolve(Detect(), Environment.ProcessorCount));

    /// <summary>Logical processors this process may use.</summary>
    public static int LogicalProcessorCount => Math.Max(1, Environment.ProcessorCount);

    /// <summary>Physical cores, never more than <see cref="LogicalProcessorCount"/>.</summary>
    public static int PhysicalCoreCount => Physical.Value;

    /// <summary>The detected count, capped by the usable logical processors; the SMT estimate when nothing was detected.</summary>
    public static int Resolve(int? detected, int logicalProcessors)
    {
        int logical = Math.Max(1, logicalProcessors);
        return detected is > 0 and { } cores ? Math.Min(cores, logical) : EstimatePhysicalCores(logical);
    }

    /// <summary>Assumes two hardware threads per core: half the logical processors, at least one.</summary>
    public static int EstimatePhysicalCores(int logicalProcessors) => Math.Max(1, Math.Max(1, logicalProcessors) / 2);

    /// <summary>Comma-separated SIMD features the runtime reports, strongest first (for example <c>AVX512F,AVX2,AVX,FMA,SSE4.2</c>).</summary>
    public static string DescribeSimdFeatures()
    {
        var features = new StringBuilder(48);
        Append(features, Avx512F.IsSupported, "AVX512F");
        Append(features, Avx2.IsSupported, "AVX2");
        Append(features, Avx.IsSupported, "AVX");
        Append(features, Fma.IsSupported, "FMA");
        Append(features, Sse42.IsSupported, "SSE4.2");
        Append(features, AdvSimd.IsSupported, "NEON");
        return features.Length == 0 ? "none" : features.ToString();
    }

    /// <summary>
    /// Counts <c>RelationProcessorCore</c> records in a <c>SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX</c> buffer.
    /// Returns <see langword="null"/> when the buffer is malformed.
    /// </summary>
    public static int? CountProcessorCoreRecords(ReadOnlySpan<byte> buffer)
    {
        int count = 0;
        int offset = 0;
        while (offset < buffer.Length)
        {
            if (buffer.Length - offset < 8)
            {
                return null;
            }

            int relationship = BinaryPrimitives.ReadInt32LittleEndian(buffer[offset..]);
            int size = BinaryPrimitives.ReadInt32LittleEndian(buffer[(offset + 4)..]);
            if (size < 8 || size > buffer.Length - offset)
            {
                return null;
            }

            if (relationship == RelationProcessorCore)
            {
                count++;
            }

            offset += size;
        }

        return count > 0 ? count : null;
    }

    /// <summary>
    /// Counts distinct cores from per-CPU sysfs sibling lists (<c>core_cpus_list</c> or <c>thread_siblings_list</c>,
    /// such as <c>0-1</c> or <c>0,4</c>). Returns <see langword="null"/> when no list is usable.
    /// </summary>
    public static int? CountDistinctSiblingSets(IEnumerable<string?> siblingLists)
    {
        ArgumentNullException.ThrowIfNull(siblingLists);
        var distinct = new HashSet<string>(StringComparer.Ordinal);
        foreach (string? list in siblingLists)
        {
            if (!string.IsNullOrWhiteSpace(list))
            {
                distinct.Add(list.Trim());
            }
        }

        return distinct.Count > 0 ? distinct.Count : null;
    }

    private static int? Detect()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return DetectWindows();
            }

            if (OperatingSystem.IsLinux())
            {
                return DetectLinux("/sys/devices/system/cpu");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException
            or EntryPointNotFoundException or OutOfMemoryException or ArgumentException)
        {
            // Fall back to the SMT estimate.
        }

        return null;
    }

    internal static int? DetectLinux(string cpuRoot)
    {
        if (!Directory.Exists(cpuRoot))
        {
            return null;
        }

        var lists = new List<string?>();
        foreach (string cpu in Directory.EnumerateDirectories(cpuRoot, "cpu*"))
        {
            string name = Path.GetFileName(cpu);
            if (name.Length <= 3 || !IsDigits(name.AsSpan(3)))
            {
                continue;
            }

            string topology = Path.Combine(cpu, "topology");
            string coreCpus = Path.Combine(topology, "core_cpus_list");
            string siblings = Path.Combine(topology, "thread_siblings_list");
            string? path = File.Exists(coreCpus) ? coreCpus : File.Exists(siblings) ? siblings : null;
            if (path is not null)
            {
                lists.Add(File.ReadAllText(path));
            }
        }

        return CountDistinctSiblingSets(lists);
    }

    private static int? DetectWindows()
    {
        uint length = 0;
        if (GetLogicalProcessorInformationEx(RelationProcessorCore, 0, ref length) ||
            Marshal.GetLastPInvokeError() != ErrorInsufficientBuffer || length == 0 || length > MaxInfoBytes)
        {
            return null;
        }

        nint buffer = Marshal.AllocHGlobal((int)length);
        try
        {
            if (!GetLogicalProcessorInformationEx(RelationProcessorCore, buffer, ref length) || length > MaxInfoBytes)
            {
                return null;
            }

            byte[] copy = new byte[length];
            Marshal.Copy(buffer, copy, 0, (int)length);
            return CountProcessorCoreRecords(copy);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static bool IsDigits(ReadOnlySpan<char> text)
    {
        foreach (char c in text)
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    private static void Append(StringBuilder builder, bool supported, string name)
    {
        if (!supported)
        {
            return;
        }

        if (builder.Length > 0)
        {
            builder.Append(',');
        }

        builder.Append(name);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLogicalProcessorInformationEx(int relationshipType, nint buffer, ref uint returnedLength);
}
