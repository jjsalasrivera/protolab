using ProtocolLab.Api.Core.Configuration;
using ProtocolLab.Api.Core.Models;
using ProtocolLab.Api.Core.Signals;

namespace ProtocolLab.Api.Tests;

public class SignalStoreTests
{
    private static AppConfig DemoConfig() => new()
    {
        Server = new ServerConfig(),
        Instances =
        [
            new InstanceConfig
            {
                Name = "test-modbus",
                Protocol = "modbus-tcp",
                Signals =
                [
                    new SignalConfig
                    {
                        Id = "m.hr0",
                        Name = "PLANT.P",
                        Address = "HR40001",
                        DataType = "float32",
                        Value = 100,
                        Simulation = new SimulationConfig { Kind = "constant", Min = 100, Max = 100 },
                        Modbus = new ModbusConfig { Area = "holding_register", Address = 0, DataType = "float32" }
                    },
                    new SignalConfig
                    {
                        Id = "m.c0",
                        Name = "BREAKER.CMD",
                        Address = "C00001",
                        DataType = "bool",
                        Value = 1,
                        Simulation = new SimulationConfig { Kind = "constant", Min = 1, Max = 1 },
                        Modbus = new ModbusConfig { Area = "coil", Address = 0, DataType = "bool" }
                    }
                ]
            },
            new InstanceConfig
            {
                Name = "test-iec104",
                Protocol = "iec104",
                Signals =
                [
                    new SignalConfig
                    {
                        Id = "i.ioa100",
                        Name = "DEV.STATUS",
                        Address = "IOA100",
                        DataType = "M_SP_NA_1",
                        Value = 1,
                        Simulation = new SimulationConfig { Kind = "constant", Min = 1, Max = 1 }
                    }
                ]
            }
        ]
    };

    [Fact]
    public void Loads_Config_Signals()
    {
        var store = new SignalStore(DemoConfig());
        Assert.Equal(3, store.GetAll().Count());
        Assert.NotNull(store.Get("m.hr0"));
        Assert.NotNull(store.Get("i.ioa100"));
    }

    [Fact]
    public void Force_SetOnce_Release_Transitions()
    {
        var store = new SignalStore(DemoConfig());

        Assert.True(store.TryForce("m.hr0", 42, "GOOD", "test"));
        var forced = store.Get("m.hr0")!;
        Assert.Equal(42, forced.Value);
        Assert.Equal(SignalOrigin.Forced, forced.Origin);

        Assert.True(store.TryRelease("m.hr0"));
        Assert.Equal(SignalOrigin.Simulation, store.Get("m.hr0")!.Origin);

        Assert.True(store.TrySetOnce("m.hr0", 7, null, "test"));
        var once = store.Get("m.hr0")!;
        Assert.Equal(7, once.Value);
        Assert.Equal(SignalOrigin.SetOnce, once.Origin);

        // one simulation tick consumes SetOnce and returns to simulation (value stays until next compute)
        store.ApplySimulationTick(DateTimeOffset.Now);
        var after = store.Get("m.hr0")!;
        Assert.Equal(SignalOrigin.Simulation, after.Origin);
        Assert.Equal(7, after.Value);

        // next tick computes the simulation profile (constant => min)
        store.ApplySimulationTick(DateTimeOffset.Now.AddSeconds(1));
        var after2 = store.Get("m.hr0")!;
        Assert.Equal(SignalOrigin.Simulation, after2.Origin);
        Assert.Equal(100, after2.Value);
    }

    [Fact]
    public void Modbus_Write_Maps_To_Signal()
    {
        var store = new SignalStore(DemoConfig());
        Assert.True(store.TryWriteFromModbus("holding_register", 0, 555, "modbus"));
        var p = store.Get("m.hr0")!;
        Assert.Equal(555, p.Value);
        Assert.Equal(SignalOrigin.WrittenByClient, p.Origin);
    }

    [Fact]
    public void Iec104_Write_Maps_To_Signal()
    {
        var store = new SignalStore(DemoConfig());
        Assert.True(store.TryWriteFromIec104(100, 0, "iec104"));
        var p = store.Get("i.ioa100")!;
        Assert.Equal(0, p.Value);
        Assert.Equal(SignalOrigin.WrittenByClient, p.Origin);
    }

    [Fact]
    public void Upsert_And_Remove_Signal()
    {
        var store = new SignalStore(DemoConfig());
        var (ok, err, signal, created) = store.UpsertSignal(new SignalConfig
        {
            Id = "m.hr10",
            Name = "NEW.TAG",
            Address = "HR40011",
            DataType = "uint16",
            Value = 1,
            Simulation = new SimulationConfig { Kind = "constant", Min = 1, Max = 1 },
            Modbus = new ModbusConfig { Area = "holding_register", Address = 10, DataType = "uint16" }
        }, "modbus-tcp", "test-modbus");

        Assert.True(ok);
        Assert.Null(err);
        Assert.True(created);
        Assert.NotNull(signal);
        Assert.NotNull(store.Get("m.hr10"));

        var (ok2, _, _, created2) = store.UpsertSignal(new SignalConfig
        {
            Id = "m.hr10",
            Name = "NEW.TAG2",
            Address = "HR40011",
            DataType = "uint16",
            Value = 2,
            Simulation = new SimulationConfig { Kind = "constant", Min = 2, Max = 2 },
            Modbus = new ModbusConfig { Area = "holding_register", Address = 10, DataType = "uint16" }
        }, "modbus-tcp", "test-modbus");
        Assert.True(ok2);
        Assert.False(created2);
        Assert.Equal("NEW.TAG2", store.Get("m.hr10")!.Name);

        Assert.True(store.RemoveSignal("m.hr10"));
        Assert.Null(store.Get("m.hr10"));
    }

    [Fact]
    public void ExportConfig_RoundTrips_Signals()
    {
        var store = new SignalStore(DemoConfig());
        var exported = store.ExportConfig(new ServerConfig());
        Assert.Equal(2, exported.Instances.Count);
        Assert.Equal(3, exported.Instances.Sum(i => i.Signals.Count));
    }

    [Fact]
    public void Dnp3_OpcUa_Mqtt_Signals_Are_Mapped_And_Writable()
    {
        var cfg = new AppConfig
        {
            Instances =
            [
                new InstanceConfig
                {
                    Name = "dnp3-inst", Protocol = "dnp3",
                    Signals =
                    [
                        new SignalConfig { Id = "dnp3.bi0", Name = "BI0", Address = "BI0", DataType = "bool", Value = 0,
                            Dnp3 = new Dnp3Config { Group = "binary_input", Index = 0, DataType = "bool" } },
                        new SignalConfig { Id = "dnp3.ao1", Name = "AO1", Address = "AO1", DataType = "float64", Value = 10,
                            Dnp3 = new Dnp3Config { Group = "analog_output", Index = 1, DataType = "float64" } }
                    ]
                },
                new InstanceConfig
                {
                    Name = "opcua-inst", Protocol = "opcua",
                    Signals =
                    [
                        new SignalConfig { Id = "opcua.power", Name = "Power", Address = "ns=2;s=Plant.Power", DataType = "Double", Value = 5,
                            OpcUa = new OpcUaConfig { NodeId = "ns=2;s=Plant.Power", DataType = "Double", Writable = true } }
                    ]
                },
                new InstanceConfig
                {
                    Name = "mqtt-inst", Protocol = "mqtt",
                    Signals =
                    [
                        new SignalConfig { Id = "mqtt.temp", Name = "Temp", Address = "protolab/temp", DataType = "float64", Value = 20,
                            Mqtt = new MqttConfig { Topic = "protolab/temp", CommandTopic = "protolab/temp/set", DataType = "float64" } }
                    ]
                }
            ]
        };

        var store = new SignalStore(cfg);

        Assert.Single(store.GetByProtocol("dnp3"), s => s.Dnp3?.Group == "binary_input");
        Assert.True(store.TryWriteFromDnp3("analog_output", 1, 33.5, "test"));
        Assert.Equal(33.5, store.GetAll().First(s => s.Id == "dnp3.ao1").Value);
        Assert.Equal(SignalOrigin.WrittenByClient, store.GetAll().First(s => s.Id == "dnp3.ao1").Origin);

        Assert.True(store.TryWriteFromOpcUa("ns=2;s=Plant.Power", 77.7, "test"));
        Assert.Equal(77.7, store.GetAll().First(s => s.Id == "opcua.power").Value);

        Assert.True(store.TryWriteFromMqtt("protolab/temp/set", "21.5", "test"));
        Assert.Equal(21.5, store.GetAll().First(s => s.Id == "mqtt.temp").Value);
    }
}
