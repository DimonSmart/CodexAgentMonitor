using CodexAgentMonitor.Collector;
using CodexAgentMonitor.Simulation;
using CodexAgentMonitor.Storage;

namespace CodexAgentMonitor.Web;

public enum PlaybackStatus { Ready, Running, Paused, Completed, Resetting, Failed }

public sealed record PlaybackState(PlaybackStatus Status, SimulationSpeed Speed, SimulationScenarioKind? Scenario)
{
    public bool CanStart => Status is PlaybackStatus.Ready or PlaybackStatus.Completed or PlaybackStatus.Failed;
}

public sealed class SimulationPlayback(TelemetryIngestion ingestion, LocalTelemetryIndex index,
    ILogger<SimulationPlayback> logger) : IHostedService
{
    private sealed class Run
    {
        public Run(SimulationScenarioKind kind, SimulationSpeed speed)
        {
            Clock = new SimulationClock(speed);
            Scenario = new SimulationScenario(kind, Clock);
        }

        public SimulationClock Clock { get; }
        public SimulationScenario Scenario { get; }
        public CancellationTokenSource Stop { get; } = new();
        public Task Completion { get; set; } = Task.CompletedTask;
    }

    private readonly SemaphoreSlim commands = new(1, 1);
    private readonly object sync = new();
    private volatile PlaybackState state = new(PlaybackStatus.Ready, SimulationSpeed.X1, null);
    private Run? run;
    private bool stopping;

    public PlaybackState State => state;
    public event Action? Changed;

    public long? CurrentTime(string sessionId)
    {
        var current = run;
        if (current is null || !(sessionId == current.Scenario.PrimarySessionId ||
            sessionId.StartsWith(current.Scenario.PrimarySessionId + "-", StringComparison.Ordinal)))
            return null;
        return current.Scenario.Epoch + (long)current.Clock.CurrentElapsed.TotalMilliseconds;
    }

    public async Task<string?> StartScenarioAsync(SimulationScenarioKind scenario)
    {
        if (!Enum.IsDefined(scenario))
            throw new ArgumentOutOfRangeException(nameof(scenario));

        await commands.WaitAsync();
        try
        {
            if (stopping || !state.CanStart)
                return null;

            if (run is not null)
            {
                await run.Completion;
                run.Stop.Dispose();
            }
            var next = new Run(scenario, state.Speed);
            run = next;
            Update(current => current with { Status = PlaybackStatus.Running, Scenario = scenario });
            next.Completion = PlayAsync(next);
            return next.Scenario.PrimarySessionId;
        }
        finally
        {
            commands.Release();
        }
    }

    public async Task PauseAsync()
    {
        await commands.WaitAsync();
        try
        {
            if (stopping || state.Status != PlaybackStatus.Running || run is not { } currentRun)
                return;
            await currentRun.Clock.PauseAsync();
            Transition(PlaybackStatus.Running, PlaybackStatus.Paused);
        }
        finally
        {
            commands.Release();
        }
    }

    public async Task ResumeAsync()
    {
        await commands.WaitAsync();
        try
        {
            if (stopping || state.Status != PlaybackStatus.Paused || run is not { } currentRun)
                return;
            Transition(PlaybackStatus.Paused, PlaybackStatus.Running);
            currentRun.Clock.Resume();
        }
        finally
        {
            commands.Release();
        }
    }

    public async Task SetSpeedAsync(SimulationSpeed speed)
    {
        if (!Enum.IsDefined(speed))
            throw new ArgumentOutOfRangeException(nameof(speed));

        await commands.WaitAsync();
        try
        {
            if (stopping || state.Speed == speed)
                return;
            if (state.Status is PlaybackStatus.Running or PlaybackStatus.Paused)
                run?.Clock.SetSpeed(speed);
            Update(current => current with { Speed = speed });
        }
        finally
        {
            commands.Release();
        }
    }

    public async Task ResetAsync()
    {
        await commands.WaitAsync();
        try
        {
            if (stopping)
                return;
            Update(current => current with { Status = PlaybackStatus.Resetting, Scenario = null });
            await CancelRunAsync();
            try
            {
                await index.ClearSimulationAsync();
                Transition(PlaybackStatus.Resetting, PlaybackStatus.Ready);
            }
            catch (Exception)
            {
                logger.LogError("Unable to clear the simulation index");
                Transition(PlaybackStatus.Resetting, PlaybackStatus.Failed);
            }
        }
        finally
        {
            commands.Release();
        }
    }

    Task IHostedService.StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    async Task IHostedService.StopAsync(CancellationToken cancellationToken)
    {
        await commands.WaitAsync(cancellationToken);
        try
        {
            stopping = true;
            await CancelRunAsync();
            Update(current => current with { Status = PlaybackStatus.Ready, Scenario = null });
        }
        finally
        {
            commands.Release();
        }
    }

    private async Task CancelRunAsync()
    {
        if (run is not { } currentRun)
            return;
        await currentRun.Stop.CancelAsync();
        await currentRun.Completion;
        currentRun.Stop.Dispose();
        run = null;
    }

    private async Task PlayAsync(Run currentRun)
    {
        var outcome = PlaybackStatus.Completed;
        try
        {
            await ingestion.IngestAsync(currentRun.Scenario, currentRun.Stop.Token);
        }
        catch (OperationCanceledException) when (currentRun.Stop.IsCancellationRequested)
        {
            return;
        }
        catch (Exception)
        {
            logger.LogError("Simulation playback stopped before all events were saved");
            outcome = PlaybackStatus.Failed;
        }
        await currentRun.Clock.PauseAsync();
        Update(current => current.Status is PlaybackStatus.Running or PlaybackStatus.Paused
            ? current with { Status = outcome } : current);
    }

    private void Transition(PlaybackStatus from, PlaybackStatus to) =>
        Update(current => current.Status == from ? current with { Status = to } : current);

    private void Update(Func<PlaybackState, PlaybackState> change)
    {
        lock (sync)
        {
            var next = change(state);
            if (next == state)
                return;
            state = next;
        }
        Changed?.Invoke();
    }
}
