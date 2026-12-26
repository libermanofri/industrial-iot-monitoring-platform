# Telemetry quality

Three questions are answered separately for every measurement:

| Question | Values | Example |
|---|---|---|
| Is the value **valid**? | `Good`, `Invalid`, `Missing` | A battery at 150 % is `Invalid` |
| Is it **fresh**? | `Live`, `Stale`, `Missing` | A valid value from 30 s ago is `Good` and `Stale` |
| Is it **dangerous**? | alert rules | 42 °C is `Good`, `Live` and raises a Critical alert |

## Validity

Limits describe what the sensor can physically report, not what is safe. They are defined in `Processing/TelemetryQuality.cs`.

| Device type | Metric | Valid range |
|---|---|---|
| ups | inputVoltage, outputVoltage | 0 – 300 V |
| | batteryPercentage | 0 – 100 % |
| | loadPercentage | 0 – 150 % |
| | runtimeRemainingMinutes | 0 – 2880 min |
| | statusCode | 0 – 3 |
| generator | fuelLevel | 0 – 100 % |
| | engineTemperature | −40 – 150 °C |
| | outputVoltage | 0 – 300 V |
| | operatingHours | 0 – 200 000 h |
| | stateCode | 0 – 4 |
| hvac | ambientTemperature | −40 – 85 °C |
| | humidity | 0 – 100 % |
| | temperatureSetpoint | 5 – 40 °C |
| | faultCode | 0 – 2 |
| electrical_panel | voltage | 0 – 300 V |
| | current | 0 – 250 A |
| | powerWatts | 0 – 60 000 W |
| | frequency | 0 – 70 Hz |
| ip_camera | latencyMs | 0 – 10 000 ms |
| | fps | 0 – 120 |
| environmental_sensor | temperature | −40 – 85 °C |
| | humidity | 0 – 100 % |

Flags must be booleans, and state labels must be one of the documented values. A rejected value gets one of three reasons: `out_of_range`, `wrong_type` or `unknown_metric`.

**What happens to an invalid value**

* The last good value and its time stay in place. The API returns the rejected value, the reason and the time next to them.
* It is stored in the history separately (`rejected`), so charts show a gap instead of a false spike.
* It is withdrawn from Prometheus, and the overview shows “—”.
* It raises `MeasurementInvalid` (Warning), which clears with good data of the same metric, see below.
* **It never decides about equipment alerts.** A rule whose input is invalid or missing is skipped: the alert is neither raised nor resolved, and a running recovery timer starts again. An empty battery cannot look repaired because its sensor broke.

**When an invalid metric has recovered**

Silence is not recovery. The alert remembers which metrics were invalid (`Alerts/MeasurementRecovery.cs`) and follows each of them separately:

* A metric recovers after valid values for the whole recovery delay (5 s). A sample without it, another invalid value or an outage starts its delay again.
* The alert resolves when every affected metric has recovered. Metrics that were never invalid play no role, so a field a device does not send is `Missing`, but not a fault.
* In the API, `quality.<metric>.unresolved` is true while the last received value was invalid, also when newer samples omit the metric. The *Devices* page shows such a metric even if it never had a valid value: *No valid value*, with the rejected value, reason and time below.
* **Unknown metric names** have no definition of a valid value. All of them share one entry, which recovers when samples no longer contain unknown names. The stored state is therefore bounded by the metrics in the table above plus one.
* A metric that was invalid and is never sent again keeps its alert open. That is intended: nobody has shown that the sensor works. Acknowledge the alert, or restore the reading.

A message whose *envelope* is wrong (unknown site, wrong gateway or device type, timestamp in the future, not JSON) is rejected completely and counted in `industrial_telemetry_errors_total{reason}`.

## Sequence numbers

The gateway numbers the samples of each device within a session; a restart begins a new session. For each site and device the backend keeps one cursor: the active session, its last sequence number and the source time of the newest sample.

| Observation | Treatment |
|---|---|
| Next number | Normal |
| Number skipped | One *gap*, plus the number of *missing samples* |
| Same number again | *Duplicate*: ignored, counted |
| Older number that was never stored | Stored as history, counted as *late* and *out of order*; the gap count stays |
| Other session, measured **after** the newest known sample | Gateway restart: becomes the active session, no gap |
| Other session, measured **before** the newest known sample | Delayed packet of an older session: stored as history, never moves the cursor |

**Why the source time decides.** Session IDs are random, so an unfamiliar ID can belong to a new session or to any earlier one. A restarted gateway always measures later than its predecessor. This needs no list of former sessions, works for any number of restarts, and the cursor is stored with the device, so it also works after a backend restart. Limit: it relies on the gateway clock. If a clock that ran ahead is corrected during a restart, the new samples count as history until they pass the newest known time, for 30 s at most, because timestamps further in the future are rejected. A clock that is more than 10 s behind makes every sample late, with or without a restart.

*Out of order* counts samples of the active session that were seen for the first time after a later one. It does not claim that a lost sample was recovered: if the first sample the backend ever sees is number 55 and 54 follows, nothing had been counted as missing.

A gap is an observation at the moment of arrival, not proof of network loss. The sample can still arrive, the gateway may have skipped it, the broker queue may have overflowed, or the backend rejected the message. A unique index on (site, device, session, sequence) is the final protection against duplicates.

## Freshness

A valid sample can be recent, late but newer than anything known, or older than something known:

| Sample | Stored as history | Last known value and its time | Live value, online status, Prometheus | Alert rules |
|---|---|---|---|---|
| Newest, at most 10 s old on arrival | yes | updated | yes | evaluated |
| Newest, but older than 10 s on arrival (late) | yes | updated | no | not evaluated |
| Older than the newest known sample | yes | unchanged | no | not evaluated |

* **Last known value**: the newest valid value, whatever its age. The API returns it with `lastSeenAt`; while `metricsAreLive` is false, the UI marks it as not current.
* **Live trusted value**: the device is online, the latest sample was recent on arrival and the metric is `Good`. A late sample may advance the last known values before the device goes offline. During that interval the API reports `Stale`, `metricsAreLive` is false and the site overview omits those values. A site with stale readings cannot be Healthy.
* **Device freshness** depends on recent samples only. Late samples can neither bring a device online nor keep it online.
* A device without a recent sample for 10 s is offline and raises `TelemetryMissing`.
* After connecting to the broker, the backend waits 20 s before it reports missing data or an offline gateway: until then, silence says nothing about the sites, and their health is *Unknown*.
* *Connected* means that the broker has granted every subscription, not only that the connection is open.

## Recovery needs observation

An alert resolves after its condition was *observed* clear for 5 s. Elapsed time alone proves nothing, so a pending recovery starts again when

* the device goes offline, or a new sample arrives after more than 10 s without a recent one (checked on arrival too, in case the periodic monitor did not run),
* the backend restarts,
* a rule cannot decide, because its input is invalid or missing,
* for `GatewayOffline`: the broker connection is lost, or the gateway drops again.

An interruption changes nothing else: the alert stays open with its severity, acknowledgement and incident.

## Fault simulation

Each fault is created in the layer where it would occur in reality. The backend contains no code that produces a result.

| Scenario | Layer | Effect | Duration |
|---|---|---|---|
| `sensor-out-of-range` | Simulator, measurement path (the physical model is unaffected) | One impossible but representable register value per sample | 120 s |
| `duplicate-telemetry` | Gateway | Every message is published twice, with the same session and sequence | 60 s |
| `delayed-telemetry` | Gateway | Messages are held for 15 s; original timestamps and order are kept | 60 s |
| `missing-samples` | Gateway | Every third sequence number is not published | 60 s |

All faults act on one device, are deterministic, end by themselves and are cleared by `reset`. A command carries an ID, the site and a time; commands for another site, older than 60 s, or seen before are not applied. The state messages of simulator and gateway list the recent commands with their result, which is how the dashboard distinguishes *sent* from *applied*.

## Metrics

| Metric | Type | Meaning |
|---|---|---|
| `industrial_telemetry_messages_total{site_id,device_type}` | counter | Accepted samples |
| `industrial_telemetry_errors_total{site_id,reason}` | counter | Rejected messages |
| `industrial_telemetry_duplicates_total{site_id}` | counter | Ignored repetitions |
| `industrial_telemetry_late_total{site_id}` | counter | Stored as history only |
| `industrial_invalid_measurements_total{site_id,device_id,reason}` | counter | Values that failed validation |
| `industrial_telemetry_sequence_gaps_total{site_id,device_id}` | counter | Observed gaps |
| `industrial_telemetry_missing_samples_total{site_id,device_id}` | counter | Sequence numbers in those gaps |
| `industrial_modbus_poll_duration_seconds{site_id,device_type}` | histogram | Modbus read, measured by the gateway (`pollDurationMs`, optional) |
| `industrial_telemetry_sample_age_seconds{site_id}` | histogram | Device read until receipt by the backend |
| `industrial_ingestion_queue_depth` | gauge | Messages waiting (capacity 10 000) |
| `industrial_ingestion_queue_wait_seconds` | histogram | Time in that queue |
| `industrial_telemetry_ingestion_duration_seconds` | histogram | Validation, storage and alert rules for one sample |
| `industrial_database_write_duration_seconds` | histogram | SQLite commit of one sample |
| `industrial_mqtt_connected` | gauge | 1 while connected **and** all required subscriptions are active |
| `industrial_device_online`, `industrial_gateway_online`, `industrial_device_maintenance` | gauge | 0 or 1 |

**Sample age is not network latency.** It includes gateway processing, buffering and the difference between two clocks. If the gateway clock is ahead, the age would be negative and is reported as 0.

The *Telemetry Health* page shows averages and maxima of the last 60 s and lifetime counters, limited to the sites of the user. Grafana shows percentiles over 5-minute windows. Labels are limited to configured sites and devices and to fixed categories; session and command IDs are never used.
