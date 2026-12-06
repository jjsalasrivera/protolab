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
    bool TryWriteModbusCoil(ushort address, bool value, string source = "modbus");
    bool TryWriteModbusRegister(ushort address, ushort rawValue, string source = "modbus");
    bool TryWriteModbusFloat32(ushort address, float value, string source = "modbus");
    SignalPoint? FindModbusSignal(string area, ushort address);
    bool TryWriteFromIec104(int ioa, double value, string source = "iec104");
    bool TryWriteFromDnp3(string group, ushort index, double value, string source = "dnp3");
    bool TryWriteFromOpcUa(string nodeId, double value, string source = "opcua");
    bool TryWriteFromMqtt(string topic, string payload, string source = "mqtt");
    bool TryWriteByAddress(string protocol, string address, double value, string source);
    SignalPoint? FindByModbus(string area, ushort address);
    IEnumerable<SignalPoint> GetModbusArea(string area);
    IEnumerable<SignalPoint> GetIec104Signals();
    IEnumerable<SignalPoint> GetByProtocol(string protocol);
    IEnumerable<EventLogEntry> GetEvents();
    void Log(string source, string action, string signalId, string? details = null);
    void ApplySimulationTick(DateTimeOffset now);

    (bool Ok, string? Error, SignalPoint? Signal, bool Created) UpsertSignal(SignalConfig config, string protocol, string instanceName);
    bool RemoveSignal(string id);
    void ReplaceAll(AppConfig config);
    AppConfig ExportConfig(ServerConfig server);
}
