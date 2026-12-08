using System.Diagnostics;

namespace CodexAgentMonitor.Simulation;

public enum SimulationSpeed { X1 = 1, X5 = 5, X10 = 10, X50 = 50 }

public sealed class SimulationClock(SimulationSpeed speed)
{
    private readonly object sync = new();
    private readonly SemaphoreSlim delivery = new(1, 1);
    private TaskCompletionSource changed = NewSignal();
    private long anchor = Stopwatch.GetTimestamp();
    private TimeSpan elapsed;
    private int multiplier = Multiplier(speed);
    private bool paused;

    public TimeSpan CurrentElapsed { get { lock (sync) return Elapsed(); } }

    public async Task PauseAsync()
    {
        SetPaused(true);
        await delivery.WaitAsync();
        delivery.Release();
    }

    public void Resume() => SetPaused(false);

    public void SetSpeed(SimulationSpeed value)
    {
        var nextMultiplier = Multiplier(value);
        lock (sync)
        {
            elapsed = Elapsed();
            anchor = Stopwatch.GetTimestamp();
            multiplier = nextMultiplier;
            SignalChange();
        }
    }

    internal async ValueTask<IDisposable> WaitToDeliverAsync(TimeSpan due, CancellationToken token)
    {
        while (true)
        {
            Task signal;
            TimeSpan delay;
            bool isPaused;
            lock (sync)
            {
                signal = changed.Task;
                isPaused = paused;
                delay = (due - Elapsed()) / multiplier;
            }

            if (isPaused)
            {
                await signal.WaitAsync(token);
                continue;
            }

            if (delay > TimeSpan.Zero)
            {
                try
                {
                    await signal.WaitAsync(delay, token);
                }
                catch (TimeoutException)
                {
                }
                continue;
            }

            await delivery.WaitAsync(token);
            lock (sync)
            {
                if (!paused)
                    return new Delivery(delivery);
            }
            delivery.Release();
        }
    }

    private void SetPaused(bool value)
    {
        lock (sync)
        {
            if (paused == value)
                return;
            elapsed = Elapsed();
            anchor = Stopwatch.GetTimestamp();
            paused = value;
            SignalChange();
        }
    }

    private TimeSpan Elapsed() => paused ? elapsed : elapsed + Stopwatch.GetElapsedTime(anchor) * multiplier;

    private void SignalChange()
    {
        changed.SetResult();
        changed = NewSignal();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static int Multiplier(SimulationSpeed value) => Enum.IsDefined(value)
        ? (int)value : throw new ArgumentOutOfRangeException(nameof(value));

    private sealed class Delivery(SemaphoreSlim semaphore) : IDisposable
    {
        public void Dispose() => semaphore.Release();
    }
}
