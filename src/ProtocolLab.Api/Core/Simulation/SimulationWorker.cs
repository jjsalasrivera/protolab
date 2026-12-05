using ProtocolLab.Api.Core.Simulation;

namespace ProtocolLab.Api.Core.Simulation;

public sealed class SimulationWorker(ISimulationEngine simulation, ILogger<SimulationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Simulation worker started");
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            simulation.Tick(DateTimeOffset.Now);
        }
    }
}
