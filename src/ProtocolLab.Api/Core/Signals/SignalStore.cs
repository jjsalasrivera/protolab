using System.Collections.Concurrent;
using ProtocolLab.Api.Core.Configuration;
using ProtocolLab.Api.Core.Models;

namespace ProtocolLab.Api.Core.Signals;

public sealed class SignalStore : ISignalStore
{
    private readonly ConcurrentDictionary<string, SignalPoint> _signals = new();
    private readonly ConcurrentQueue<EventLogEntry> _events = new();
    private readonly object _lock = new();
    private const int MaxEvents = 500;

    public SignalStore(AppConfig config)
    {
        LoadConfig(config);
        Log("system", "CONFIG_LOADED", "config", $"instances={config.Instances.Count} signals={_signals.Count}");
    }

    private void LoadConfig(AppConfig config)
    {
        foreach (var instance in config.Instances)
        {
            foreach (var s in instance.Signals)
            {
                AddOrReplace(CreatePoint(s, instance.Protocol, instance.Name));
            }
        }
    }

    private static SignalPoint CreatePoint(SignalConfig s, string protocol, string instanceName) => new()
    {
        Id = s.Id,
        Protocol = protocol,
        Instance = instanceName,
        Name = s.Name,
        Address = s.Address,
        DataType = s.DataType,
        Value = s.Value,
        Quality = s.Quality,
        Profile = new SimulationProfile
        {
            Kind = s.Simulation.Kind,
            Min = s.Simulation.Min,
            Max = s.Simulation.Max,
            PeriodSeconds = s.Simulation.PeriodSeconds,
            Step = s.Simulation.Step
        },
        Modbus = s.Modbus == null ? null : new ModbusMapping
        {
            Area = s.Modbus.Area,
            Address = s.Modbus.Address,
            DataType = s.Modbus.DataType
        }
    };

    private void AddOrReplace(SignalPoint p) => _signals[p.Id] = p;

    public IEnumerable<SignalPoint> GetAll() => _signals.Values.OrderBy(s => s.Protocol).ThenBy(s => s.Instance).ThenBy(s => s.Address);
    public SignalPoint? Get(string id) => _signals.TryGetValue(id, out var p) ? p : null;

    public SignalPoint? FindByModbus(string area, ushort address)
        => _signals.Values.FirstOrDefault(s => s.Modbus != null &&
            string.Equals(s.Modbus.Area, area, StringComparison.OrdinalIgnoreCase) &&
            (s.Modbus.Address == address ||
             (s.Modbus.DataType.Equals("float32", StringComparison.OrdinalIgnoreCase) && s.Modbus.Address == address - 1)));

    public IEnumerable<SignalPoint> GetModbusArea(string area)
        => _signals.Values.Where(s => s.Modbus != null && string.Equals(s.Modbus.Area, area, StringComparison.OrdinalIgnoreCase))
            .OrderBy(s => s.Modbus!.Address);

    public IEnumerable<SignalPoint> GetIec104Signals()
        => _signals.Values.Where(s => string.Equals(s.Protocol, "iec104", StringComparison.OrdinalIgnoreCase))
            .OrderBy(s => s.Address);

    public bool TryForce(string id, double value, string? quality, string source)
    {
        if (!_signals.TryGetValue(id, out var p)) return false;
        lock (_lock)
        {
            p.Value = value;
            p.Quality = quality ?? "GOOD";
            p.Timestamp = DateTimeOffset.Now;
            p.Origin = SignalOrigin.Forced;
        }
        Log(source, "FORCE", id, $"value={value} quality={p.Quality}");
        return true;
    }

    public bool TrySetOnce(string id, double value, string? quality, string source)
    {
        if (!_signals.TryGetValue(id, out var p)) return false;
        lock (_lock)
        {
            p.Value = value;
            p.Quality = quality ?? "GOOD";
            p.Timestamp = DateTimeOffset.Now;
            p.Origin = SignalOrigin.SetOnce;
        }
        Log(source, "SET_ONCE", id, $"value={value} quality={p.Quality}");
        return true;
    }

    public bool TryRelease(string id)
    {
        if (!_signals.TryGetValue(id, out var p)) return false;
        lock (_lock)
        {
            p.Origin = SignalOrigin.Simulation;
            p.Timestamp = DateTimeOffset.Now;
        }
        Log("web", "RELEASE", id, "returned to simulation");
        return true;
    }

    public bool TryWriteFromModbus(string area, ushort address, double value, string source = "modbus")
    {
        var p = FindByModbus(area, address);
        if (p is null) return false;
        lock (_lock)
        {
            p.Value = value;
            p.Timestamp = DateTimeOffset.Now;
            p.Origin = SignalOrigin.WrittenByClient;
            p.Quality = "GOOD";
        }
        Log(source, "MODBUS_WRITE", p.Id, $"area={area} addr={address} value={value}");
        return true;
    }

    public bool TryWriteFromIec104(int ioa, double value, string source = "iec104")
    {
        var p = _signals.Values.FirstOrDefault(s => string.Equals(s.Protocol, "iec104", StringComparison.OrdinalIgnoreCase) && ParseIoa(s.Address) == ioa);
        if (p is null) return false;
        lock (_lock)
        {
            p.Value = value;
            p.Timestamp = DateTimeOffset.Now;
            p.Origin = SignalOrigin.WrittenByClient;
            p.Quality = "GOOD";
        }
        Log(source, "IEC104_WRITE", p.Id, $"ioa={ioa} value={value}");
        return true;
    }

    public static int ParseIoa(string address)
    {
        var digits = new string(address.Where(char.IsDigit).ToArray());
        return int.TryParse(digits, out var v) ? v : 0;
    }

    public void ApplySimulationTick(DateTimeOffset now)
    {
        lock (_lock)
        {
            foreach (var p in _signals.Values)
            {
                if (p.Origin == SignalOrigin.Forced || p.Origin == SignalOrigin.WrittenByClient) continue;
                if (p.Origin == SignalOrigin.SetOnce)
                {
                    p.Origin = SignalOrigin.Simulation;
                    continue;
                }
                p.Value = Compute(p.Profile, now, p.Value);
                p.Timestamp = now;
                p.Quality = "GOOD";
                p.Origin = SignalOrigin.Simulation;
            }
        }
    }

    private static double Compute(SimulationProfile profile, DateTimeOffset now, double current)
    {
        var t = now.ToUnixTimeMilliseconds() / 1000.0;
        return profile.Kind switch
        {
            "constant" => profile.Min,
            "sine" => profile.Min + ((profile.Max - profile.Min) / 2.0) * (1 + Math.Sin(2 * Math.PI * t / Math.Max(1, profile.PeriodSeconds))),
            "ramp" => profile.Min + ((t * profile.Step) % Math.Max(1, (profile.Max - profile.Min))),
            "random" => Math.Clamp(current + (Random.Shared.NextDouble() - 0.5) * Math.Max(1, (profile.Max - profile.Min)) * 0.05, profile.Min, profile.Max),
            _ => current
        };
    }

    public (bool Ok, string? Error, SignalPoint? Signal, bool Created) UpsertSignal(SignalConfig config, string protocol, string instanceName)
    {
        if (string.IsNullOrWhiteSpace(config.Id)) return (false, "id is required", null, false);
        if (string.IsNullOrWhiteSpace(protocol)) return (false, "protocol is required", null, false);
        if (string.IsNullOrWhiteSpace(instanceName)) return (false, "instance is required", null, false);

        if (string.Equals(protocol, "modbus-tcp", StringComparison.OrdinalIgnoreCase))
        {
            if (config.Modbus is null) return (false, "modbus mapping is required for modbus-tcp signals", null, false);
            if (string.IsNullOrWhiteSpace(config.Modbus.Area)) return (false, "modbus.area is required", null, false);
        }

        var point = CreatePoint(config, protocol, instanceName);
        bool created;
        lock (_lock)
        {
            created = !_signals.ContainsKey(point.Id);
            _signals[point.Id] = point;
        }
        Log("web", created ? "SIGNAL_ADDED" : "SIGNAL_UPDATED", point.Id, $"{protocol} {point.Address}");
        return (true, null, point, created);
    }

    public bool RemoveSignal(string id)
    {
        var ok = _signals.TryRemove(id, out var removed);
        if (ok && removed != null) Log("web", "SIGNAL_REMOVED", id, removed.Name);
        return ok;
    }

    public void ReplaceAll(AppConfig config)
    {
        lock (_lock)
        {
            _signals.Clear();
            LoadConfig(config);
        }
        Log("web", "CONFIG_IMPORTED", "config", $"instances={config.Instances.Count} signals={_signals.Count}");
    }

    public AppConfig ExportConfig(ServerConfig server)
    {
        var groups = _signals.Values
            .GroupBy(s => new { s.Protocol, s.Instance })
            .OrderBy(g => g.Key.Protocol).ThenBy(g => g.Key.Instance);

        return new AppConfig
        {
            Server = server,
            Instances = groups.Select(g => new InstanceConfig
            {
                Name = g.Key.Instance,
                Protocol = g.Key.Protocol,
                Signals = g.OrderBy(s => s.Address).ThenBy(s => s.Id).Select(s => new SignalConfig
                {
                    Id = s.Id,
                    Name = s.Name,
                    Address = s.Address,
                    DataType = s.DataType,
                    Value = s.Value,
                    Quality = s.Quality,
                    Simulation = new SimulationConfig
                    {
                        Kind = s.Profile.Kind,
                        Min = s.Profile.Min,
                        Max = s.Profile.Max,
                        PeriodSeconds = s.Profile.PeriodSeconds,
                        Step = s.Profile.Step
                    },
                    Modbus = s.Modbus == null ? null : new ModbusConfig
                    {
                        Area = s.Modbus.Area,
                        Address = s.Modbus.Address,
                        DataType = s.Modbus.DataType
                    }
                }).ToList()
            }).ToList()
        };
    }

    public void Log(string source, string action, string signalId, string? details = null)
    {
        _events.Enqueue(new EventLogEntry { Source = source, Action = action, SignalId = signalId, Details = details });
        while (_events.Count > MaxEvents && _events.TryDequeue(out _)) { }
    }

    public IEnumerable<EventLogEntry> GetEvents() => _events.Reverse().Take(100);
}
