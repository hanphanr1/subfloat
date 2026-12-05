using System.Runtime.Versioning;
using SubFloat.App.Infrastructure.SingleInstance;
using Xunit;

namespace SubFloat.App.Tests.Infrastructure;

/// <summary>Real named kernel objects; Windows only.</summary>
[SupportedOSPlatform("windows")]
public sealed class NamedInstanceGateWindowsTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private static string UniqueKey() => "SubFloat-test-" + Guid.NewGuid().ToString("N")[..16];

    /// <summary>Mutex ownership is per thread, so a second instance must live on another thread (as it would in another process).</summary>
    private static T OnOtherThread<T>(Func<T> action)
    {
        T result = default!;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = action();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.Start();
        Assert.True(thread.Join(Bound), "the second instance did not finish in time");
        if (error is not null)
        {
            throw new InvalidOperationException("second instance failed", error);
        }

        return result;
    }

    [Fact]
    public void The_first_instance_is_primary()
    {
        using var first = new NamedInstanceGate(UniqueKey());

        Assert.True(first.IsPrimary);
    }

    [Fact]
    public void A_second_instance_signals_the_first_and_is_not_primary()
    {
        string key = UniqueKey();
        using var first = new NamedInstanceGate(key);
        using var activated = new ManualResetEventSlim();
        first.ActivationRequested += (_, _) => activated.Set();

        (bool secondIsPrimary, bool signalled) = OnOtherThread(() =>
        {
            using var second = new NamedInstanceGate(key);
            return (second.IsPrimary, second.SignalPrimary());
        });

        Assert.False(secondIsPrimary);
        Assert.True(signalled);
        Assert.True(activated.Wait(Bound, TestContext.Current.CancellationToken), "the first instance was not activated");
    }

    [Fact]
    public void After_the_first_instance_exits_a_new_one_becomes_primary()
    {
        string key = UniqueKey();
        new NamedInstanceGate(key).Dispose();

        bool primary = OnOtherThread(() =>
        {
            using var next = new NamedInstanceGate(key);
            return next.IsPrimary;
        });

        Assert.True(primary);
    }

    [Fact]
    public void Every_signal_raises_one_activation()
    {
        string key = UniqueKey();
        using var first = new NamedInstanceGate(key);
        using var twice = new CountdownEvent(2);
        first.ActivationRequested += (_, _) => twice.Signal();

        OnOtherThread(() =>
        {
            using var second = new NamedInstanceGate(key);
            second.SignalPrimary();
            return 0;
        });
        Assert.True(SpinWait.SpinUntil(() => twice.CurrentCount == 1, Bound));
        OnOtherThread(() =>
        {
            using var third = new NamedInstanceGate(key);
            third.SignalPrimary();
            return 0;
        });

        Assert.True(twice.Wait(Bound, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void The_primary_does_not_signal_itself()
    {
        using var first = new NamedInstanceGate(UniqueKey());

        Assert.False(first.SignalPrimary());
    }

    [Fact]
    public void Dispose_stops_activation_and_can_be_repeated()
    {
        string key = UniqueKey();
        var first = new NamedInstanceGate(key);
        int raised = 0;
        first.ActivationRequested += (_, _) => Interlocked.Increment(ref raised);

        first.Dispose();
        first.Dispose();

        Assert.Equal(0, Volatile.Read(ref raised));
    }
}
