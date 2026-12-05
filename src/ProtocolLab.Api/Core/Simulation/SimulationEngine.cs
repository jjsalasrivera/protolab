using ProtocolLab.Api.Core.Signals;

namespace ProtocolLab.Api.Core.Simulation;

public sealed class SimulationEngine(ISignalStore store) : ISimulationEngine
{
    public void Tick(DateTimeOffset now) => store.ApplySimulationTick(now);
}
