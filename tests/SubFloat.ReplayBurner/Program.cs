using System.Diagnostics;
using System.Globalization;

namespace SubFloat.ReplayBurner;

/// <summary>
/// Test-only deterministic CPU contention helper for the 4-core replay proof gate.
/// Runs <c>N</c> threads (default 2) at a regulated wall-clock duty cycle (default 50% each = ~1.0 core total)
/// until stdin closes or <c>--max-seconds</c> elapses. Pure BCL, zero NuGet dependencies, never shipped in <c>src/</c>.
/// </summary>
internal static class Program
{
    private static double s_sink;

    public static int Main(string[] args)
    {
        int threads = 2;
        double duty = 0.50;
        int sleepMs = 10;
        int maxSeconds = 600;

        for (int i = 0; i < args.Length - 1; i++)
        {
            switch (args[i])
            {
                case "--threads":
                    if (int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int t))
                    {
                        threads = Math.Clamp(t, 1, 8);
                    }

                    break;
                case "--duty":
                    if (double.TryParse(args[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                    {
                        duty = Math.Clamp(d, 0.10, 0.95);
                    }

                    break;
                case "--sleep-ms":
                    if (int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int s))
                    {
                        sleepMs = Math.Clamp(s, 5, 50);
                    }

                    break;
                case "--max-seconds":
                    if (int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m))
                    {
                        maxSeconds = Math.Clamp(m, 1, 1_800);
                    }

                    break;
            }
        }

        using var stop = new ManualResetEventSlim(initialState: false);
        using var started = new CountdownEvent(threads);

        Thread[] workers = new Thread[threads];
        for (int i = 0; i < threads; i++)
        {
            int workerIndex = i;
            var thread = new Thread(() => RunWorker(workerIndex, duty, sleepMs, started, stop))
            {
                Name = $"ReplayBurner-{workerIndex}",
                IsBackground = true,
            };
            workers[i] = thread;
            thread.Start();
        }

        started.Wait(TimeSpan.FromSeconds(5));
        Console.WriteLine("READY");
        Console.Out.Flush();

        // Stop immediately when parent closes stdin (or writes a line), or when maxSeconds expires.
        var stdinWatcher = new Thread(() =>
        {
            try
            {
                _ = Console.In.ReadLine();
            }
            catch (Exception)
            {
            }
            finally
            {
                try
                {
                    stop.Set();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        })
        {
            Name = "ReplayBurner-Stdin",
            IsBackground = true,
        };
        stdinWatcher.Start();

        stop.Wait(TimeSpan.FromSeconds(maxSeconds));
        stop.Set();

        foreach (Thread worker in workers)
        {
            worker.Join(TimeSpan.FromSeconds(2));
        }

        return 0;
    }

    private static void RunWorker(int seed, double duty, int sleepMs, CountdownEvent started, ManualResetEventSlim stop)
    {
        started.Signal();
        var wall = Stopwatch.StartNew();
        double actualBusySec = 0;
        double acc = 12345.6789 + seed;

        while (!stop.IsSet)
        {
            // Duty-cycle wall-clock regulator: compensates for OS timer-tick oversleep (e.g. 15.6 ms on Windows)
            // while capping each continuous spin slice at 30 ms so threads never starve the scheduler.
            double targetBusySec = wall.Elapsed.TotalSeconds * duty;
            double sliceSec = Math.Clamp(targetBusySec - actualBusySec, 0.004, 0.030);
            double spinStart = wall.Elapsed.TotalSeconds;
            double spinEnd = spinStart + sliceSec;

            while (!stop.IsSet && wall.Elapsed.TotalSeconds < spinEnd)
            {
                for (int k = 0; k < 256; k++)
                {
                    acc = Math.Sqrt(acc + 1.0001) + (acc * 0.00001);
                }
            }

            actualBusySec += wall.Elapsed.TotalSeconds - spinStart;
            Volatile.Write(ref s_sink, acc);

            if (stop.Wait(sleepMs))
            {
                break;
            }
        }
    }
}
