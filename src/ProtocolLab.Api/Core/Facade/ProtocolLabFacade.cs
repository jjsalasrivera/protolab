using ProtocolLab.Api.Core.Configuration;
using ProtocolLab.Api.Core.Models;
using ProtocolLab.Api.Core.Signals;

namespace ProtocolLab.Api.Core.Facade;

public sealed class ProtocolLabFacade(AppConfig config, ISignalStore store, string configPath) : IProtocolLabFacade
{
    public object GetHealth() => new
    {
        ok = true,
        name = "ProtocolLab",
        version = "0.4.0-dev",
        config = configPath,
        modbus = new { enabled = config.Server.Modbus.Enabled, host = config.Server.Modbus.Host, port = config.Server.Modbus.Port },
        iec104 = new { enabled = config.Server.Iec104.Enabled, host = config.Server.Iec104.Host, port = config.Server.Iec104.Port, commonAddress = config.Server.Iec104.CommonAddress }
    };

    public object GetConfigSummary() => new
    {
        server = config.Server,
        instances = config.Instances.Select(i => new { i.Name, i.Protocol, signalCount = i.Signals.Count })
    };

    public IEnumerable<SignalPoint> GetSignals() => store.GetAll();
    public IEnumerable<EventLogEntry> GetEvents() => store.GetEvents();

    public SignalPoint? ForceSignal(string id, double value, string? quality)
        => store.TryForce(id, value, quality, "web") ? store.Get(id) : null;

    public SignalPoint? SetSignalOnce(string id, double value, string? quality)
        => store.TrySetOnce(id, value, quality, "web") ? store.Get(id) : null;

    public SignalPoint? ReleaseSignal(string id)
        => store.TryRelease(id) ? store.Get(id) : null;
}
