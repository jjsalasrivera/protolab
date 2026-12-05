# ProtocolLab

Local simulator for industrial protocols with a web UI to inspect and force signals in real time.

> Status: **technical MVP / commercial validation in progress**. Modbus TCP works today; IEC 60870-5-104 is a minimal interoperability subset.

## What it does

- Runs locally (no cloud, no telemetry)
- Web UI at `http://127.0.0.1:8080` to:
  - view live signal values, quality, origin, and timestamp
  - manually **Force / Set once / Release** any signal
  - inspect an event log (writes, commands, connections)
- In-memory simulation profiles: `constant`, `sine`, `ramp`, `random`
- YAML-based configuration (`config/demo.yaml`)

### Supported protocols

| Protocol | Status | Notes |
|---|---|---|
| Modbus TCP | ✅ Working (subset) | FC01/02/03/04/05/06/15/16. Holding/input registers, coils, discrete inputs. Float32 (2 registers) supported. |
| IEC 60870-5-104 | ⚠️ Minimal subset | TCP server with STARTDT/STOPDT/TESTFR, general interrogation (C_IC_NA_1), periodic monitored data (M_SP_NA_1, M_DP_NA_1, M_ME_NC_1), basic commands (C_SC_NA_1, C_DC_NA_1, C_SE_NC_1) and clock sync (C_CS_NA_1). **Not a full/certified implementation.** |

## Demo video

<!-- Add your demo GIF/video here (record after this refactor). Example: -->
<!-- ![ProtocolLab demo](docs/demo.gif) -->
_Demo video/GIF: coming soon (place `docs/demo.gif` or `docs/demo.mp4` and uncomment the line above)._

## Quick start

Requirements: .NET 10 SDK.

```bash
cd protolab
dotnet run --project src/ProtocolLab.Api -- --config config/demo.yaml
```

Then open:

- Web UI: http://127.0.0.1:8080
- Modbus TCP: `127.0.0.1:15020` (port 15020 by default to avoid admin privileges; 502 is configurable)
- IEC-104: `127.0.0.1:2404` (common address 1)

### Modbus smoke test (no dependencies)

In another terminal:

```bash
python3 tools/modbus_smoke.py
```

The script reads registers/coils, writes values, and you can watch the changes live in the web UI.

## Configuration (YAML)

See `config/demo.yaml`. Example:

```yaml
server:
  webUrl: "http://127.0.0.1:8080"
  modbus:
    enabled: true
    host: "127.0.0.1"
    port: 15020
  iec104:
    enabled: true
    host: "127.0.0.1"
    port: 2404
    commonAddress: 1
    periodicSeconds: 5

instances:
  - name: demo-modbus
    protocol: modbus-tcp
    signals:
      - id: modbus.demo.hr40001
        name: PLANT.P_ACTIVE_KW
        address: "HR40001"
        dataType: float32
        value: 1200
        simulation: { kind: sine, min: 800, max: 1600, periodSeconds: 120 }
        modbus: { area: holding_register, address: 0, dataType: float32 }
```

## Architecture (refactored for maintainability)

The code is organized by responsibility and protocol, using interfaces and a facade:

```text
src/ProtocolLab.Api/
  Program.cs                          # composition root / DI / minimal API endpoints
  Core/
    Configuration/AppConfig.cs        # YAML config + defaults
    Models/SignalModels.cs            # signal/event/domain models
    Signals/ISignalStore.cs           # signal store contract
    Signals/SignalStore.cs            # in-memory store (single source of truth)
    Simulation/ISimulationEngine.cs   # simulation contract
    Simulation/SimulationEngine.cs    # simulation tick engine
    Simulation/SimulationWorker.cs    # background worker
    Facade/IProtocolLabFacade.cs      # facade contract for the API/UI
    Facade/ProtocolLabFacade.cs       # orchestrates store/config for endpoints
  Protocols/
    Modbus/IModbusTcpServer.cs
    Modbus/ModbusTcpServer.cs         # Modbus TCP protocol server
    Iec104/IIec104Server.cs
    Iec104/Iec104Server.cs            # IEC-104 protocol server
  wwwroot/index.html                  # local web UI
```

Key idea: **`SignalStore` is the single source of truth**. Protocol servers read/write signals through it, the simulation engine updates it, and the web UI observes/controls it through the facade.

## API

- `GET /api/health`
- `GET /api/config`
- `GET /api/signals`
- `GET /api/events`
- `POST /api/signals/{id}/force` body: `{ "value": 123.4 }`
- `POST /api/signals/{id}/set` body: `{ "value": 123.4 }`
- `POST /api/signals/{id}/release`

## Roadmap

- [x] Local web UI (signal viewer + force/set/release + events)
- [x] In-memory simulation engine
- [x] Real Modbus TCP (basic subset)
- [x] Minimal IEC-104 server (interoperability subset)
- [ ] Validate IEC-104 with real clients (QTester104/lib60870/OpenMUC) and harden (S-frame/w/k/t timers, SQ, timestamps, select/execute)
- [ ] Record demo GIF/video for README
- [ ] CI build + release packaging
- [ ] Extended protocol coverage / Pro features

## Disclaimer

For local testing and integration development only. IEC-104 support is a minimal subset and not certified. Use at your own risk in lab environments.
