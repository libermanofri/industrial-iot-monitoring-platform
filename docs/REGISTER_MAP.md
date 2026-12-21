# Modbus TCP Register Map

All simulated devices sit behind **one Modbus TCP endpoint**, `device-simulator:1502`, which is internal to the Docker network. Each device has its own **unit ID**, the way RS-485 field devices behind a Modbus TCP gateway would.

* Function code **0x04 Read Input Registers** is used for all telemetry (read-only measurements).
* Addresses are **0-based protocol addresses**. The "Ref" column shows conventional 3xxxx notation.
* Values are integers: `raw = round(value × scale)`, so the gateway decodes `value = raw / scale`.
* `int16` uses two's complement. `uint32` spans two registers in **big-endian word order** (high word first).
* `bool` is 0 or 1. Enum registers have their decoded label added by the gateway (e.g. `stateCode: 2` becomes `state: "running"`).
* Sources: `simulator/app/registers.py` (device side) and `gateway/app/device_profiles.py` (gateway side).

## Unit 1: `ups01` (UPS, 20 kVA)

| Addr | Ref | Name | Type | Scale | Unit | Notes |
|---|---|---|---|---|---|---|
| 0 | 30001 | inputVoltage | uint16 | 10 | V | Follows the distribution panel voltage |
| 1 | 30002 | outputVoltage | uint16 | 10 | V | 230 V while inverter output is available |
| 2 | 30003 | batteryPercentage | uint16 | 10 | % | State of charge |
| 3 | 30004 | loadPercentage | uint16 | 10 | % | IT load / UPS capacity |
| 4 | 30005 | runtimeRemainingMinutes | uint16 | 1 | min | Estimated backup time at current load |
| 5 | 30006 | onBattery | bool | | | 1 = inverter running from battery |
| 6 | 30007 | mainsAvailable | bool | | | Utility mains present |
| 7 | 30008 | statusCode | uint16 | | | 0 normal, 1 on battery, 2 battery low (<20 %), 3 output off |

## Unit 2: `generator01` (Diesel standby generator)

| Addr | Ref | Name | Type | Scale | Unit | Notes |
|---|---|---|---|---|---|---|
| 0 | 30001 | running | bool | | | Engine running (running or cooldown) |
| 1 | 30002 | fuelLevel | uint16 | 10 | % | |
| 2 | 30003 | engineTemperature | int16 | 10 | °C | |
| 3 | 30004 | outputVoltage | uint16 | 10 | V | |
| 4–5 | 30005–6 | operatingHours | uint32 | 10 | h | Demo-accelerated: 1 s running = 1 min |
| 6 | 30007 | startFailure | bool | | | Latched until reset |
| 7 | 30008 | stateCode | uint16 | | | 0 standby, 1 cranking, 2 running, 3 failed, 4 cooldown |

## Unit 3: `hvac01` (CRAC unit, server room)

| Addr | Ref | Name | Type | Scale | Unit | Notes |
|---|---|---|---|---|---|---|
| 0 | 30001 | ambientTemperature | int16 | 10 | °C | Return-air temperature |
| 1 | 30002 | humidity | uint16 | 10 | % RH | |
| 2 | 30003 | coolingActive | bool | | | Unit powered and not faulted |
| 3 | 30004 | compressorRunning | bool | | | Thermostat cycling (setpoint ± 1 °C) |
| 4 | 30005 | temperatureSetpoint | int16 | 10 | °C | 22.0 °C |
| 5 | 30006 | faultCode | uint16 | | | 0 none, 1 compressor fault, 2 no power |

## Unit 4: `panel01` (Main distribution panel, downstream of the ATS)

| Addr | Ref | Name | Type | Scale | Unit | Notes |
|---|---|---|---|---|---|---|
| 0 | 30001 | voltage | uint16 | 10 | V | Mains, or generator after transfer |
| 1 | 30002 | current | uint16 | 10 | A | |
| 2–3 | 30003–4 | powerWatts | uint32 | 1 | W | Rated 20 kW |
| 4 | 30005 | mainsAvailable | bool | | | Utility supply present |
| 5 | 30006 | overload | bool | | | > 20 kW for ≥ 2 s |
| 6 | 30007 | frequency | uint16 | 100 | Hz | |

## Unit 5: `camera01` (IP camera health, synthetic registers)

| Addr | Ref | Name | Type | Scale | Unit | Notes |
|---|---|---|---|---|---|---|
| 0 | 30001 | online | bool | | | Powered from the UPS output |
| 1 | 30002 | latencyMs | uint16 | 1 | ms | |
| 2 | 30003 | streamActive | bool | | | |
| 3 | 30004 | fps | uint16 | 10 | fps | |

## Unit 6: `sensor01` (Environmental sensor, cold aisle)

| Addr | Ref | Name | Type | Scale | Unit | Notes |
|---|---|---|---|---|---|---|
| 0 | 30001 | temperature | int16 | 10 | °C | Follows room temperature with ~5 s lag, +0.8 °C |
| 1 | 30002 | humidity | uint16 | 10 | % RH | |
| 2 | 30003 | available | bool | | | Sensor self-diagnostic OK |

## Reading a register yourself

```bash
docker compose exec iot-gateway python -c "
from pymodbus.client import ModbusTcpClient
c = ModbusTcpClient('device-simulator', port=1502); c.connect()
print(c.read_input_registers(0, count=8, device_id=1).registers)   # ups01
"
# e.g. [2306, 2301, 1000, 446, 40, 0, 1, 0] -> 230.6 V in, 230.1 V out, 100.0 %, 44.6 % load, 40 min ...
```
