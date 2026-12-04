using System.Text.Json.Serialization;

namespace ProtocolLab.Api;

public enum SignalOrigin { Simulation, Forced, WrittenByClient, SetOnce }

public sealed class SignalPoint
{
    public required string Id { get; init; }
    public required string Protocol { get; init; }
    public required string Instance { get; init; }
    public required string Name { get; init; }
    public required string Address { get; init; }
    public required string DataType { get; init; }
    public double Value { get; set; }
    public string Quality { get; set; } = "GOOD";
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.Now;
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public SignalOrigin Origin { get; set; } = SignalOrigin.Simulation;
    public required SimulationProfile Profile { get; init; }

    // Modbus mapping (optional)
    public ModbusMapping? Modbus { get; init; }
}

public sealed class SimulationProfile
{
    public required string Kind { get; init; } // constant,sine,ramp,random
    public double Min { get; init; }
    public double Max { get; init; } = 100;
    public double PeriodSeconds { get; init; } = 60;
    public double Step { get; init; } = 1;
}

public sealed class ModbusMapping
{
    public required string Area { get; init; } // coil,discrete_input,holding_register,input_register
    public required ushort Address { get; init; } // zero-based offset
    public string DataType { get; init; } = "uint16"; // bool,uint16,int16,float32
}

public sealed class EventLogEntry
{
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.Now;
    public required string Source { get; init; }
    public required string Action { get; init; }
    public required string SignalId { get; init; }
    public string? Details { get; init; }
}

public sealed record ForceRequest(double Value, string? Quality);
