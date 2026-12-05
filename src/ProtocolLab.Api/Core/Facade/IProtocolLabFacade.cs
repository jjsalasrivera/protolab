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
}
