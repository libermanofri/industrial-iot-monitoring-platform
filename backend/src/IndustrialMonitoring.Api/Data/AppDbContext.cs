using IndustrialMonitoring.Api.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace IndustrialMonitoring.Api.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<TelemetryRecord> Telemetry => Set<TelemetryRecord>();
    public DbSet<Alert> Alerts => Set<Alert>();
    public DbSet<Incident> Incidents => Set<Incident>();
    public DbSet<EventLogEntry> Events => Set<EventLogEntry>();

    protected override void ConfigureConventions(ModelConfigurationBuilder builder)
    {
        // SQLite has no native date type: store UTC and restore DateTimeKind.Utc on read.
        builder.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();
        builder.Properties<DateTime?>().HaveConversion<NullableUtcDateTimeConverter>();
        // Readable enum values in the database.
        builder.Properties<AlertSeverity>().HaveConversion<string>().HaveMaxLength(16);
        builder.Properties<AlertStatus>().HaveConversion<string>().HaveMaxLength(16);
        builder.Properties<IncidentStatus>().HaveConversion<string>().HaveMaxLength(16);
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Device>(e =>
        {
            e.HasKey(d => d.Id);
            e.Property(d => d.Id).HasMaxLength(64);
        });

        b.Entity<TelemetryRecord>(e =>
        {
            e.HasIndex(t => new { t.DeviceId, t.Timestamp });
            // Last line of defence against duplicate QoS 1 deliveries.
            e.HasIndex(t => new { t.DeviceId, t.SessionId, t.Sequence }).IsUnique();
        });

        b.Entity<Alert>(e =>
        {
            e.HasIndex(a => new { a.Status, a.TriggeredAt });
            // Deduplication invariant: at most one open alert per device and alert type.
            e.HasIndex(a => new { a.DeviceId, a.AlertType }).IsUnique().HasFilter("\"Status\" <> 'Resolved'");
            e.HasOne(a => a.Incident).WithMany(i => i.Alerts).HasForeignKey(a => a.IncidentId);
        });

        b.Entity<Incident>(e => e.HasIndex(i => new { i.Status, i.StartedAt }));
        b.Entity<EventLogEntry>(e => e.HasIndex(x => x.Timestamp));
    }

    private sealed class UtcDateTimeConverter() : ValueConverter<DateTime, DateTime>(
        v => v.Kind == DateTimeKind.Utc ? v : v.ToUniversalTime(),
        v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

    private sealed class NullableUtcDateTimeConverter() : ValueConverter<DateTime?, DateTime?>(
        v => v.HasValue ? (v.Value.Kind == DateTimeKind.Utc ? v : v.Value.ToUniversalTime()) : v,
        v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);
}
