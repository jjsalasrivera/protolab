using ProtocolLab.Api.Core.Configuration;

namespace ProtocolLab.Api.Core.Models;

public sealed class AddSignalRequest
{
    public string? Id { get; set; }
    public string? Protocol { get; set; }
    public string? Instance { get; set; }
    public string? Name { get; set; }
    public string? Address { get; set; }
    public string? DataType { get; set; }
    public double Value { get; set; }
    public string? Quality { get; set; }
    public SimulationConfig? Simulation { get; set; }
    public ModbusConfig? Modbus { get; set; }
}

public sealed class ImportYamlRequest
{
    public string? Yaml { get; set; }
}

public sealed class SaveConfigRequest
{
    public string? Path { get; set; }
}
