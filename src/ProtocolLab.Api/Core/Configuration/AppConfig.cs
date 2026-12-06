using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace ProtocolLab.Api.Core.Configuration;

public sealed class AppConfig
{
    public ServerConfig Server { get; set; } = new();
    public List<InstanceConfig> Instances { get; set; } = [];

    public static AppConfig Load(string path)
    {
        var yaml = File.ReadAllText(path);
        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build();
        return deserializer.Deserialize<AppConfig>(yaml) ?? new AppConfig();
    }

    public static AppConfig DefaultDemo() => new()
    {
        Server = new ServerConfig(),
        Instances =
        [
            new InstanceConfig
            {
                Name = "demo-modbus",
                Protocol = "modbus-tcp",
                Signals =
                [
                    new SignalConfig { Id="modbus.demo.hr40001", Name="PLANT.P_ACTIVE_KW", Address="HR40001", DataType="float32", Value=1200,
                        Simulation=new SimulationConfig{Kind="sine", Min=800, Max=1600, PeriodSeconds=120},
                        Modbus=new ModbusConfig{Area="holding_register", Address=0, DataType="float32"} },
                    new SignalConfig { Id="modbus.demo.hr40003", Name="PLANT.P_REACTIVE_KVAR", Address="HR40003", DataType="float32", Value=100,
                        Simulation=new SimulationConfig{Kind="random", Min=50, Max=150, PeriodSeconds=10},
                        Modbus=new ModbusConfig{Area="holding_register", Address=2, DataType="float32"} },
                    new SignalConfig { Id="modbus.demo.hr40005", Name="PLANT.VOLTAGE_V", Address="HR40005", DataType="uint16", Value=400,
                        Simulation=new SimulationConfig{Kind="random", Min=395, Max=405, PeriodSeconds=10},
                        Modbus=new ModbusConfig{Area="holding_register", Address=4, DataType="uint16"} },
                    new SignalConfig { Id="modbus.demo.c00001", Name="BREAKER.MAIN.CLOSE_CMD", Address="C00001", DataType="bool", Value=1,
                        Simulation=new SimulationConfig{Kind="constant", Min=1, Max=1},
                        Modbus=new ModbusConfig{Area="coil", Address=0, DataType="bool"} },
                    new SignalConfig { Id="modbus.demo.di00001", Name="BREAKER.MAIN.CLOSED", Address="DI00001", DataType="bool", Value=1,
                        Simulation=new SimulationConfig{Kind="constant", Min=1, Max=1},
                        Modbus=new ModbusConfig{Area="discrete_input", Address=0, DataType="bool"} },
                ]
            },
            new InstanceConfig
            {
                Name = "demo-iec104",
                Protocol = "iec104",
                Signals =
                [
                    new SignalConfig { Id="iec104.demo.ioa10023", Name="INV01.P_ACTIVE", Address="IOA10023", DataType="M_ME_NC_1", Value=1234.5,
                        Simulation=new SimulationConfig{Kind="sine", Min=900, Max=1500, PeriodSeconds=90} },
                    new SignalConfig { Id="iec104.demo.ioa10001", Name="INV01.STATUS", Address="IOA10001", DataType="M_SP_NA_1", Value=1,
                        Simulation=new SimulationConfig{Kind="constant", Min=1, Max=1} },
                    new SignalConfig { Id="iec104.demo.ioa10030", Name="GRID.FREQ_HZ", Address="IOA10030", DataType="M_ME_NC_1", Value=50.0,
                        Simulation=new SimulationConfig{Kind="random", Min=49.9, Max=50.1, PeriodSeconds=5} },
                ]
            }
        ]
    };
}

public sealed class ServerConfig
{
    public string WebUrl { get; set; } = "http://127.0.0.1:8080";
    public ModbusServerConfig Modbus { get; set; } = new();
    public Iec104ServerConfig Iec104 { get; set; } = new();
    public Dnp3ServerConfig Dnp3 { get; set; } = new();
    public OpcUaServerConfig OpcUa { get; set; } = new();
    public MqttServerConfig Mqtt { get; set; } = new();
}

public sealed class ModbusServerConfig
{
    public bool Enabled { get; set; } = true;
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 15020;
}

public sealed class Iec104ServerConfig
{
    public bool Enabled { get; set; } = true;
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 2404;
    public int CommonAddress { get; set; } = 1;
    public int PeriodicSeconds { get; set; } = 5;
    public int K { get; set; } = 12; // max outstanding I-frames
    public int W { get; set; } = 8;  // ack after W I-frames
    public int T0Seconds { get; set; } = 30;
    public int T1Seconds { get; set; } = 15;
    public int T2Seconds { get; set; } = 10;
    public int T3Seconds { get; set; } = 20;
}

public sealed class Dnp3ServerConfig
{
    public bool Enabled { get; set; } = false;
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 20000;
    public int MasterAddress { get; set; } = 1;
    public int OutstationAddress { get; set; } = 1024;
}

public sealed class OpcUaServerConfig
{
    public bool Enabled { get; set; } = false;
    public string EndpointUrl { get; set; } = "opc.tcp://127.0.0.1:4840/protolab";
    public string ApplicationName { get; set; } = "ProtocolLab OPC UA";
    public bool AllowAnonymous { get; set; } = true;
    public string? Username { get; set; }
    public string? Password { get; set; }
}

public sealed class MqttServerConfig
{
    public bool Enabled { get; set; } = false;
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 1883;
    public string TopicPrefix { get; set; } = "protolab";
    public bool PublishChanges { get; set; } = true;
    public bool AcceptCommands { get; set; } = true;
    public string? Username { get; set; }
    public string? Password { get; set; }
}

public sealed class InstanceConfig
{
    public string Name { get; set; } = "";
    public string Protocol { get; set; } = "";
    public List<SignalConfig> Signals { get; set; } = [];
}

public sealed class SignalConfig
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Address { get; set; } = "";
    public string DataType { get; set; } = "uint16";
    public double Value { get; set; }
    public string Quality { get; set; } = "GOOD";
    public SimulationConfig Simulation { get; set; } = new();
    public ModbusConfig? Modbus { get; set; }
    public Dnp3Config? Dnp3 { get; set; }
    public OpcUaConfig? OpcUa { get; set; }
    public MqttConfig? Mqtt { get; set; }
}

public sealed class Dnp3Config
{
    public string Group { get; set; } = "analog_input";
    public ushort Index { get; set; }
    public string DataType { get; set; } = "float64";
}

public sealed class OpcUaConfig
{
    public string NodeId { get; set; } = "";
    public string DataType { get; set; } = "Double";
    public bool Writable { get; set; } = true;
}

public sealed class MqttConfig
{
    public string Topic { get; set; } = "";
    public string? CommandTopic { get; set; }
    public string DataType { get; set; } = "float64";
}

public sealed class SimulationConfig
{
    public string Kind { get; set; } = "constant";
    public double Min { get; set; }
    public double Max { get; set; } = 100;
    public double PeriodSeconds { get; set; } = 60;
    public double Step { get; set; } = 1;
}

public sealed class ModbusConfig
{
    public string Area { get; set; } = "holding_register";
    public ushort Address { get; set; }
    public string DataType { get; set; } = "uint16";
}
