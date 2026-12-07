namespace SubFloat.Bench;

/// <summary>
/// Background threads that keep CPU cores busy while the bench runs, to replay audio under the kind of contention a
/// game, a browser or a video call puts on the machine. Bench-only: the app itself never spins.
/// </summary>
internal sealed class CpuContention : IDisposable
{
    private readonly Thread[] threads;
    private volatile bool stopping;

    private CpuContention(int threadCount)
    {
        threads = new Thread[threadCount];
        for (int i = 0; i < threads.Length; i++)
        {
            threads[i] = new Thread(Spin) { IsBackground = true, Name = $"bench-cpu-load-{i}" };
            threads[i].Start();
        }
    }

    public int ThreadCount => threads.Length;

    public static CpuContention Start(int threadCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(threadCount);
        return new CpuContention(threadCount);
    }

    public void Dispose()
    {
        stopping = true;
        foreach (Thread thread in threads)
        {
            thread.Join();
        }
    }

    private void Spin()
    {
        double x = 1.0001;
        while (!stopping)
        {
            for (int i = 0; i < 100_000; i++)
            {
                x = (x * 1.000001) + 1e-9;
                if (x > 1e6)
                {
                    x = 1.0001;
                }
            }
        }

        GC.KeepAlive(x);
    }
}
