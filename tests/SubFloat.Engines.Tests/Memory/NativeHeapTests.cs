using System.Runtime.InteropServices;
using SubFloat.Engines.Memory;
using Xunit;

namespace SubFloat.Engines.Tests.Memory;

public sealed class NativeHeapTests
{
    private const int BlockBytes = 4 * 1024 * 1024;
    private const int Blocks = 48;

    [Fact]
    public void Calls_are_idempotent_and_never_throw()
    {
        NativeHeap.ConfigureForModels();
        NativeHeap.ConfigureForModels();
        NativeHeap.Trim();
        NativeHeap.ReleaseAfterUnload();
    }

    [Fact]
    public void Freed_decode_sized_buffers_leave_the_resident_set_on_linux()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        NativeHeap.ConfigureForModels();
        // Whisper frees and reallocates its decode state per decode; the first large free is what used to raise
        // glibc's mmap threshold, and small allocations that outlive the state pin the freed space in the heap.
        Touch(Marshal.AllocHGlobal(2 * BlockBytes), 2 * BlockBytes, free: true);

        var blocks = new nint[Blocks];
        var pins = new nint[Blocks];
        for (int index = 0; index < Blocks; index++)
        {
            blocks[index] = Marshal.AllocHGlobal(BlockBytes);
            Touch(blocks[index], BlockBytes, free: false);
            pins[index] = Marshal.AllocHGlobal(64);
        }

        long peak = ResidentBytes();
        foreach (nint block in blocks)
        {
            Marshal.FreeHGlobal(block);
        }

        long after = ResidentBytes();
        foreach (nint pin in pins)
        {
            Marshal.FreeHGlobal(pin);
        }

        long released = peak - after;
        Assert.True(released >= Blocks * (long)BlockBytes * 3 / 4,
            $"Only {released / (1024 * 1024)} MiB of {Blocks * BlockBytes / (1024 * 1024)} MiB left the resident set on free.");
    }

    private static void Touch(nint block, int bytes, bool free)
    {
        var page = new byte[64 * 1024];
        Array.Fill(page, (byte)1);
        for (int offset = 0; offset < bytes; offset += page.Length)
        {
            Marshal.Copy(page, 0, block + offset, page.Length);
        }

        if (free)
        {
            Marshal.FreeHGlobal(block);
        }
    }

    private static long ResidentBytes()
    {
        foreach (string line in File.ReadLines("/proc/self/status"))
        {
            if (line.StartsWith("VmRSS:", StringComparison.Ordinal))
            {
                return long.Parse(line.AsSpan(6).Trim().TrimEnd("kB").Trim(), provider: null) * 1024;
            }
        }

        throw new InvalidOperationException("VmRSS is missing.");
    }
}
