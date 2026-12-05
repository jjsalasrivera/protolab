using ProtocolLab.Api.Core.Configuration;
using ProtocolLab.Api.Core.Models;

namespace ProtocolLab.Api.Core.Signals;

public interface ISignalStore
{
    IEnumerable<SignalPoint> GetAll();
    SignalPoint? Get(string id);
    bool TryForce(string id, double value, string? quality, string source);
    bool TrySetOnce(string id, double value, string? quality, string source);
    bool TryRelease(string id);
    bool TryWriteFromModbus(string area, ushort address, double value, string source = "modbus");
    bool TryWriteFromIec104(int ioa, double value, string source = "iec104");
    SignalPoint? FindByModbus(string area, ushort address);
    IEnumerable<SignalPoint> GetModbusArea(string area);
    IEnumerable<SignalPoint> GetIec104Signals();
    IEnumerable<EventLogEntry> GetEvents();
    void Log(string source, string action, string signalId, string? details = null);
    void ApplySimulationTick(DateTimeOffset now);

    (bool Ok, string? Error, SignalPoint? Signal, bool Created) UpsertSignal(SignalConfig config, string protocol, string instanceName);
    bool RemoveSignal(string id);
    void ReplaceAll(AppConfig config);
    AppConfig ExportConfig(ServerConfig server);
}
