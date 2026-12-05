# ProtocolLab (MVP en construcción)

Laboratorio local para simular protocolos industriales (Modbus TCP ahora, IEC-104 siguiente), ver señales en tiempo real y forzar valores desde una web local.

> Estado: **MVP técnico en construcción**. La validación comercial está en curso (Gumroad beta).

## Qué hay ahora (Slice 2/3)

- API local ASP.NET Core (.NET 10)
- UI web local en `http://127.0.0.1:8080`
- Visor de señales con actualización cada 1 s
- Acciones manuales: **Forzar / Set una vez / Liberar**
- Log de eventos
- Simulación en memoria (constante/seno/rampa/random)
- **Modbus TCP real** (subset): FC01/02/03/04/05/06/15/16
- Mapa Modbus <-> señales del visor
- Configuración por YAML (`config/demo.yaml`)

**IEC-104 (subset mínimo):** servidor TCP con STARTDT/TESTFR, interrogación general (C_IC_NA_1), envío periódico/espontáneo de M_SP_NA_1/M_DP_NA_1/M_ME_NC_1 y comandos básicos (C_SC_NA_1/C_DC_NA_1/C_SE_NC_1) + clock sync. No es implementación completa de norma.

## Demo rápida

Requisitos: .NET 10 SDK (preview/estable según tu entorno).

```bash
cd protolab
DOTNET_ROOT=/usr/local/share/dotnet PATH=$DOTNET_ROOT:$PATH \
  dotnet run --project src/ProtocolLab.Api -- --config config/demo.yaml
```

Abrir: http://127.0.0.1:8080

Modbus TCP: `127.0.0.1:15020` (puerto 15020 por defecto para no requerir permisos de administrador; 502 se puede configurar).

## Smoke test Modbus (sin dependencias)

En otra terminal:

```bash
cd protolab
python3 tools/modbus_smoke.py
```

El script lee registros, escribe un valor por Modbus y muestra el resultado. Luego puedes forzar un valor desde la web y volver a leerlo por Modbus.

## Configuración

Archivo: `config/demo.yaml`

```yaml
server:
  webUrl: "http://127.0.0.1:8080"
  modbus:
    enabled: true
    host: "127.0.0.1"
    port: 15020
```

Se puede indicar por:

- `--config config/demo.yaml`
- `PROTOCOLLAB_CONFIG=config/demo.yaml`
- o `config/demo.yaml` en el directorio actual (auto-detectado)

Overrides por entorno:

- `PROTOCOLLAB_URL`
- `PROTOCOLLAB_MODBUS_HOST`
- `PROTOCOLLAB_MODBUS_PORT`

## API

- `GET /api/health`
- `GET /api/config`
- `GET /api/signals`
- `GET /api/events`
- `POST /api/signals/{id}/force` body: `{ "value": 123.4, "quality": "GOOD" }`
- `POST /api/signals/{id}/set` body: `{ "value": 123.4, "quality": "GOOD" }`
- `POST /api/signals/{id}/release`

## Mapa Modbus demo

| Señal | Dirección | Tipo | Modbus |
|---|---|---|---|
| PLANT.P_ACTIVE_KW | HR40001 | float32 | holding register 0 (2 words) |
| PLANT.P_REACTIVE_KVAR | HR40003 | float32 | holding register 2 (2 words) |
| PLANT.VOLTAGE_V | HR40005 | uint16 | holding register 4 |
| BREAKER.MAIN.CLOSE_CMD | C00001 | bool | coil 0 |
| BREAKER.MAIN.CLOSED | DI00001 | bool | discrete input 0 |

## Roadmap inmediato

1. [x] Visor web + forzado/liberación
2. [x] Modbus TCP real (subset)
3. [x] Config YAML
4. [ ] Semántica configurable de escritura (sticky/simulation/last-write-wins)
5. [ ] Docker/paquete demo pulido
6. [ ] IEC-104 server básico (subconjunto)
7. [ ] Escenarios YAML / replay CSV
8. [ ] Binarios release

## Seguridad

- Por defecto escucha en `127.0.0.1`.
- No exponer a Internet.
- Sin autenticación en MVP: usar solo en entorno local de confianza.
- Herramienta de pruebas; no certificada para producción.

## Licencia

Pendiente de publicación del repositorio. Propuesta: MIT para el núcleo, licencia comercial para el pack Pro/escenarios avanzados.
