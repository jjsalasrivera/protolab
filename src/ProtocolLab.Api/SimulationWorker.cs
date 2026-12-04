namespace ProtocolLab.Api;

public sealed class SimulationWorker(SignalStore store, ILogger<SimulationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Simulation worker started");
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            store.ApplySimulationTick(DateTimeOffset.Now);
        }
    }
}
