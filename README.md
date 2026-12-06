# ProtocolLab

Local simulator for industrial protocols with a web UI to inspect and force signals in real time.

> Status: **early MVP (open source, MIT)**. Modbus TCP works today; IEC 60870-5-104 is a minimal interoperability subset that has been validated against a real IEC-104 client for basic flows (start/interrogation/command). It is **not certified and not full protocol coverage**.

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
| Modbus TCP | ✅ Working (high practical subset) | FC01/02/03/04/05/06/08/15/16/17/22/23. Coils, discrete inputs, holding/input registers. UInt16/Int16/Float32 (2 regs). Exception codes 01/02/03. |
| IEC 60870-5-104 | ✅ Working (high local-sim subset) | STARTDT/STOPDT/TESTFR, S-frame ack, interrogation (general/group best-effort)/counter, read, clock sync, test/reset. Monitored: M_SP/DP/ST/BO/ME_NA/NB/NC/ND/IT/PS incl. CP24/CP56 variants. Commands: C_SC/DC/RC/SE_NA/NB/NC/BO with select/execute + actcon/actterm; negative COT for unknown IOA/type. Periodic + spontaneous. **Not certified / not full standard.** |
| DNP3 (TCP) | ✅ Working (high practical subset) | Outstation over TCP: link/transport/app framing + CRC, Read (class 0/1/2/3 / range), CROB g12v1 (select/operate/direct op/direct op no-ack), analog outputs g41v1/v2/v4, binary/analog/counter points, enable/disable unsolicited ack, delay measure. **Not full DNP3 stack / not DNP3-certified.** |
| OPC UA | ✅ Working (high practical subset) | Embedded UA server (OPC Foundation .NET Standard): browse/read/write/subscribe (value updates), typed variables (Bool/Int/UInt/Float/Double/String), writable nodes, anonymous/no-security endpoint, local auto-cert. **No Sign/Encrypt/auth hardening, no methods/history/alarms.** |
| MQTT | ✅ Working (high local-sim subset) | Embedded MQTT broker + bridge: publish-on-change JSON (QoS1), command topics + `.../set` convention, optional username/password. Useful for local IoT/SCADA integration tests. **No TLS/retain/LWT/persistence/external-broker mode.** |

## Demo video

<!-- Add your demo GIF/video here (record after this refactor). Example: -->
![ProtocolLab demo](docs/demo.gif)

## Quick start

Requirements: .NET 10 SDK.

```bash
git clone https://github.com/jjsalasrivera/protolab.git
cd protolab
dotnet run --project src/ProtocolLab.Api -- --config config/demo.yaml
```

Then open:

- Web UI: http://127.0.0.1:8080
- Modbus TCP: `127.0.0.1:15020`
- IEC-104: `127.0.0.1:2404` (CA 1)
- DNP3 TCP: `127.0.0.1:20000` (outstation 1024, master 1)
- OPC UA: `opc.tcp://127.0.0.1:4840/protolab`
- MQTT broker: `127.0.0.1:1883` (topic prefix `protolab`)

> For connections from another machine on your LAN, use `config/all-protocols.yaml` (binds `0.0.0.0`) and allow incoming connections when macOS prompts. See "LAN / macOS firewall" below.

### Smoke tests (no external dependencies)

With ProtocolLab running, in another terminal:

```bash
python3 tools/modbus_smoke.py   # Modbus TCP: read/write and see changes in the web UI
python3 tools/iec104_smoke.py   # IEC-104: STARTDT + interrogation + command
```

### Run with Docker

```bash
docker compose up --build
```

Uses `config/docker.yaml` (binds `0.0.0.0` inside the container) and exposes Modbus/IEC-104/Web on localhost.

## Configuration (YAML)

See `config/demo.yaml` (Modbus+IEC-104), `config/all-protocols.yaml` (all protocols), `config/modbus-only.yaml`, or `config/iec104-only.yaml`. Example:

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

## LAN / macOS firewall (connecting from another computer)

By default `config/demo.yaml` binds to `127.0.0.1` (local only). For external clients (other PC with Modbus/IEC-104/DNP3/OPC UA/MQTT clients):

```bash
dotnet run --project src/ProtocolLab.Api -- --config config/all-protocols.yaml
```

`config/all-protocols.yaml` binds to `0.0.0.0`. On macOS, the first time you listen on ports, macOS may show a prompt like **"Do you want the application to accept incoming network connections?"** — choose **Allow**. If clients cannot connect:

- Check macOS **System Settings → Network → Firewall** (and “Options”): allow incoming connections for `dotnet` / the app, or temporarily disable firewall to test.
- Confirm both machines are on the same network and use the Mac's LAN IP (e.g. `192.168.x.x`), not `127.0.0.1`.
- Verify ports are listening: `lsof -nP -iTCP -sTCP:LISTEN | grep dotnet`.
- Corporate/VPN networks may block ports (2404/20000/4840/1883/15020); test on the same subnet first.

Security note: this is a local test simulator with no auth/TLS by default (MQTT auth optional). Do not expose it to untrusted networks.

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
    Modbus/ModbusTcpServer.cs         # Modbus TCP server
    Iec104/Iec104Server.cs            # IEC-104 server
    Dnp3/Dnp3Server.cs                # DNP3 TCP outstation (minimal)
    OpcUa/OpcUaServer.cs              # OPC UA server
    Mqtt/MqttBridgeService.cs         # MQTT broker + signal bridge
  wwwroot/index.html                  # local web UI
```

Key idea: **`SignalStore` is the single source of truth**. Protocol servers read/write signals through it, the simulation engine updates it, and the web UI observes/controls it through the facade.

## API

- `GET /api/health`
- `GET /api/config` (summary)
- `GET /api/config/export` (YAML, canonical runtime config)
- `POST /api/config/import` body: `{ "yaml": "..." }` (replace runtime signals)
- `POST /api/config/save` body: `{ "path": "config/local.yaml" }` (optional path)
- `GET /api/signals`
- `POST /api/signals` (add signal at runtime)
- `DELETE /api/signals/{id}`
- `GET /api/events`
- `POST /api/signals/{id}/force` body: `{ "value": 123.4 }`
- `POST /api/signals/{id}/set` body: `{ "value": 123.4 }`
- `POST /api/signals/{id}/release`

## Free vs Pro (planned)

**Free (MIT, this repo):** the local simulator core — Modbus TCP subset, IEC-104 minimal subset, web UI (viewer/force/set/release), YAML config, simulation profiles, Docker, smoke scripts, and source code.

**Pro (planned, paid):** convenience packs on top of the free core — ready-to-use scenarios/templates, fault-injection/replay packs, CI examples, and guided setup material. The free core is intended to remain usable on its own.

## Roadmap

- [x] Local web UI (signal viewer + force/set/release + events)
- [x] In-memory simulation engine
- [x] Real Modbus TCP (basic subset)
- [x] Minimal IEC-104 server (interoperability subset, validated with a real client for basic flows)
- [x] Demo GIF in README
- [x] Docker + smoke test scripts (Modbus & IEC-104)
- [x] Example configs (demo / Modbus-only / IEC-104-only)
- [x] Release workflow (publish binaries on tag)
- [x] Scenario management: add signal in web + export/import YAML + save to disk
- [x] Automated tests (core store) + CI test step
- [ ] Harden IEC-104 further (S-frame/w/k/t timers, SQ, timestamps, select/execute)
- [ ] More protocol coverage (OPC UA / DNP3) based on real demand

## Contributing / feedback

Issues and real-world use cases are welcome:
- Bug reports / feature requests: https://github.com/jjsalasrivera/protolab/issues
- When reporting IEC-104/Modbus interop, include: client name/version, config YAML, steps, and the observed vs expected behavior.

If you test it with a Modbus/IEC-104 client, please report what worked and what didn't (even "worked with client X" is useful).

## Disclaimer

For local testing and integration development only. IEC-104 support is a minimal subset and not certified. Use at your own risk in lab environments.

## License

MIT — see [LICENSE](LICENSE).
