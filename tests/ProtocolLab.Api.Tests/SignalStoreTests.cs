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
}
