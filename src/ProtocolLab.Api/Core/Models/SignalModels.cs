using System.Text.Json.Serialization;
using ProtocolLab.Api.Core.Configuration;

namespace ProtocolLab.Api.Core.Models;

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
    public ModbusMapping? Modbus { get; init; }
    public Dnp3Mapping? Dnp3 { get; init; }
    public OpcUaMapping? OpcUa { get; init; }
    public MqttMapping? Mqtt { get; init; }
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

public sealed class Dnp3Mapping
{
    public required string Group { get; init; } // binary_input, binary_output, analog_input, analog_output, counter
    public required ushort Index { get; init; }
    public string DataType { get; init; } = "float64"; // bool,int32,float64
}

public sealed class OpcUaMapping
{
    public required string NodeId { get; init; } // e.g. ns=2;s=Plant/Power
    public string DataType { get; init; } = "Double"; // Boolean,Int32,Double,String
    public bool Writable { get; init; } = true;
}

public sealed class MqttMapping
{
    public required string Topic { get; init; } // publish topic
    public string? CommandTopic { get; init; } // optional subscribe topic for writes
    public string DataType { get; init; } = "float64";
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

public sealed record AddSignalRequest(
    string? Protocol,
    string? Instance,
    string? Id,
    string? Name,
    string? Address,
    string? DataType,
    double Value,
    string? Quality,
    SimulationConfig? Simulation,
    ModbusConfig? Modbus,
    Dnp3Config? Dnp3,
    OpcUaConfig? OpcUa,
    MqttConfig? Mqtt);

public sealed record ImportYamlRequest(string? Yaml);
public sealed record SaveConfigRequest(string? Path);
