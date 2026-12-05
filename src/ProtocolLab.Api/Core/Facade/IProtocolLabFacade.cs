using ProtocolLab.Api.Core.Configuration;
using ProtocolLab.Api.Core.Models;

namespace ProtocolLab.Api.Core.Facade;

public interface IProtocolLabFacade
{
    object GetHealth();
    object GetConfigSummary();
    IEnumerable<SignalPoint> GetSignals();
    IEnumerable<EventLogEntry> GetEvents();
    SignalPoint? ForceSignal(string id, double value, string? quality);
    SignalPoint? SetSignalOnce(string id, double value, string? quality);
    SignalPoint? ReleaseSignal(string id);

    (bool Ok, string? Error, SignalPoint? Signal, bool Created) UpsertSignal(AddSignalRequest request);
    (bool Ok, string? Error) RemoveSignal(string id);
    (bool Ok, string? Error, object? Result) ImportYaml(string yaml);
    string ExportYaml();
    (bool Ok, string? Error, string? Path) SaveConfig(string? path);
}
