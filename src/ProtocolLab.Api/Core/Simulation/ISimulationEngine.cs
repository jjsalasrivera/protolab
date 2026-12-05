namespace ProtocolLab.Api.Core.Simulation;

public interface ISimulationEngine
{
    void Tick(DateTimeOffset now);
}
