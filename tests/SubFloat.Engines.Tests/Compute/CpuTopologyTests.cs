using System.Buffers.Binary;
using SubFloat.Engines.Compute;
using Xunit;

namespace SubFloat.Engines.Tests.Compute;

public sealed class CpuTopologyTests
{
    [Theory]
    [InlineData(4, 8, 4)]
    [InlineData(8, 4, 4)]
    [InlineData(null, 8, 4)]
    [InlineData(null, 1, 1)]
    [InlineData(0, 6, 3)]
    [InlineData(-2, 3, 1)]
    public void Resolve_caps_detected_cores_and_estimates_smt_when_unknown(int? detected, int logical, int expected)
        => Assert.Equal(expected, CpuTopology.Resolve(detected, logical));

    [Fact]
    public void Counts_processor_core_records_and_skips_other_relations()
    {
        byte[] buffer = [.. Record(0, 48), .. Record(2, 80), .. Record(0, 48), .. Record(0, 48), .. Record(0, 48)];

        Assert.Equal(4, CpuTopology.CountProcessorCoreRecords(buffer));
    }

    [Theory]
    [InlineData(new byte[] { 0, 0, 0 })]
    [InlineData(new byte[] { 0, 0, 0, 0, 4, 0, 0, 0 })]
    [InlineData(new byte[] { 0, 0, 0, 0, 200, 0, 0, 0 })]
    [InlineData(new byte[] { 2, 0, 0, 0, 8, 0, 0, 0 })]
    public void Malformed_or_empty_processor_records_are_unknown(byte[] buffer)
        => Assert.Null(CpuTopology.CountProcessorCoreRecords(buffer));

    [Fact]
    public void Counts_distinct_sibling_sets()
    {
        Assert.Equal(4, CpuTopology.CountDistinctSiblingSets(["0,4", "1,5", "2,6", "3,7", "0,4\n", "1,5", "2,6", "3,7"]));
        Assert.Equal(2, CpuTopology.CountDistinctSiblingSets(["0-1", "0-1", "2-3", "2-3"]));
        Assert.Null(CpuTopology.CountDistinctSiblingSets(["", null, "  "]));
    }

    [Fact]
    public void Reads_linux_sysfs_layout()
    {
        string root = Path.Combine(Path.GetTempPath(), "subfloat-cpu-" + Guid.NewGuid().ToString("N"));
        try
        {
            WriteCpu(root, "cpu0", "core_cpus_list", "0-1");
            WriteCpu(root, "cpu1", "core_cpus_list", "0-1");
            WriteCpu(root, "cpu2", "thread_siblings_list", "2-3");
            WriteCpu(root, "cpu3", "thread_siblings_list", "2-3");
            Directory.CreateDirectory(Path.Combine(root, "cpufreq"));
            WriteCpu(root, "cpuidle", "core_cpus_list", "9");

            Assert.Equal(2, CpuTopology.DetectLinux(root));
            Assert.Null(CpuTopology.DetectLinux(Path.Combine(root, "missing")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Live_probe_reports_a_sane_count_and_features()
    {
        Assert.InRange(CpuTopology.PhysicalCoreCount, 1, CpuTopology.LogicalProcessorCount);
        Assert.False(string.IsNullOrWhiteSpace(CpuTopology.DescribeSimdFeatures()));
    }

    private static byte[] Record(int relationship, int size)
    {
        byte[] record = new byte[size];
        BinaryPrimitives.WriteInt32LittleEndian(record, relationship);
        BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(4), size);
        return record;
    }

    private static void WriteCpu(string root, string cpu, string file, string content)
    {
        string topology = Path.Combine(root, cpu, "topology");
        Directory.CreateDirectory(topology);
        File.WriteAllText(Path.Combine(topology, file), content);
    }
}
