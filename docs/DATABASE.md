# Database

One SQLite file per installation (`/data/industrial-monitoring-v2.db` in the `backend-data` volume), WAL mode, EF Core 10 migrations.

## Schema

| Table | Key / unique constraint | Content |
|---|---|---|
| `Devices` | (SiteId, DeviceId) | Latest trusted values, quality per metric, session and sequence, counters |
| `Telemetry` | unique (SiteId, DeviceId, SessionId, Sequence) | Every sample: valid metrics, rejected metrics; 24 h |
| `Alerts` | unique (SiteId, DeviceId, AlertType) while not resolved | Alert lifecycle, recovery progress; never deleted |
| `Incidents` | unique CorrelationKey while open; the key starts with the site ID | Correlated alerts |
| `Events` | | Operational history; SiteId is null for platform-wide events; 7 days |
| `MaintenanceWindows` | unique (SiteId, DeviceId) while not ended | Planned work |
| `AuditLog` | | Security history; 90 days |
| `AspNet*`, `UserSites` | | ASP.NET Core Identity and the sites of each user |

Dates are stored in UTC, enums as text.

## Startup

`Data/DatabaseInitializer.cs` runs before any message is consumed:

1. An existing file is opened **read-only** and inspected. If it has tables but no migration history (version 1 or another program), contains a migration this build does not know, or is not a SQLite file, the backend stops with instructions. The file is not changed.
2. Pending migrations are applied.
3. The three accounts are created if they are missing.
4. Device states, open alerts and active maintenance are restored. Devices stay offline until fresh telemetry arrives.

Connections use `synchronous=NORMAL`, the recommended setting for WAL. Waiting for the disk on every commit took about 30 ms per sample. The trade-off: a power failure can lose the last commits, an application crash cannot.

## Migrations

| Migration | Change |
|---|---|
| `InitialV2` | Complete schema of version 2 |
| `ObservedRecovery` | `Alerts.PendingMetricsJson` added (metrics that still have to prove a valid value), `Devices.RecoveredSampleCount` renamed to `OutOfOrderSampleCount`, `Devices.PreviousSessionId` removed. Runs in one transaction and keeps all data |

## Changing the schema

```bash
cd backend
dotnet tool restore
cd src/IndustrialMonitoring.Api
dotnet ef migrations add DescribeTheChange -o Data/Migrations
```

Without a local .NET SDK, run the same commands in the SDK image:

```bash
docker run --rm -it -u "$(id -u):$(id -g)" -e HOME=/tmp -v "$PWD/backend:/src" -w /src mcr.microsoft.com/dotnet/sdk:10.0 bash
```

Review the generated code, commit the migration together with the updated `AppDbContextModelSnapshot.cs`, and rebuild. The next start applies it. The unit test `Migrations_match_the_model` fails when a migration was forgotten. Never edit a migration that has already been applied somewhere.

If a process is killed in the middle of a migration, EF Core can leave a row in `__EFMigrationsLock`, and the next start waits for it. Delete that row, or start with a fresh volume.

## Version 1

Version 2 starts with an empty database and does not read or convert data of version 1. Both have their own Compose project, volumes and ports:

| | Version 1 | Version 2 |
|---|---|---|
| Git revision | `d66f097` | current |
| Compose project | `industrial-iot-monitoring-platform` | `industrial-iot-monitoring-platform-v2` |
| Ports | 3100, 3101, 8080, 9091, 9094 | 3443, 3444 |

To run version 1, use a separate working copy, so that its configuration files are the ones it was built with:

```bash
git worktree add ../iiot-v1 d66f097
cd ../iiot-v1 && docker compose up -d
```

Do not manage version 1 with `docker compose -p` from this directory, because Compose would read the version 2 file. Address its containers directly:

```bash
docker stop  $(docker ps -q  --filter label=com.docker.compose.project=industrial-iot-monitoring-platform)
docker start $(docker ps -aq --filter label=com.docker.compose.project=industrial-iot-monitoring-platform)
```
