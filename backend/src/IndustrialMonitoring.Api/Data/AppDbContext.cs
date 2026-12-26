using IndustrialMonitoring.Api.Domain;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace IndustrialMonitoring.Api.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options) : IdentityDbContext<ApplicationUser>(options)
{
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<TelemetryRecord> Telemetry => Set<TelemetryRecord>();
    public DbSet<Alert> Alerts => Set<Alert>();
    public DbSet<Incident> Incidents => Set<Incident>();
    public DbSet<EventLogEntry> Events => Set<EventLogEntry>();
    public DbSet<MaintenanceWindow> MaintenanceWindows => Set<MaintenanceWindow>();
    public DbSet<AuditEntry> AuditLog => Set<AuditEntry>();
    public DbSet<UserSite> UserSites => Set<UserSite>();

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
        base.OnModelCreating(b); // ASP.NET Core Identity tables

        b.Entity<Device>(e => e.HasKey(d => new { d.SiteId, d.DeviceId }));

        b.Entity<TelemetryRecord>(e =>
        {
            e.HasIndex(t => new { t.SiteId, t.DeviceId, t.Timestamp });
            e.HasIndex(t => t.Timestamp); // retention
            // Last line of defence against duplicate QoS 1 deliveries.
            e.HasIndex(t => new { t.SiteId, t.DeviceId, t.SessionId, t.Sequence }).IsUnique();
        });

        b.Entity<Alert>(e =>
        {
            e.HasIndex(a => new { a.SiteId, a.Status, a.TriggeredAt });
            // Deduplication invariant: at most one open alert per site, device and alert type.
            e.HasIndex(a => new { a.SiteId, a.DeviceId, a.AlertType }).IsUnique().HasFilter("\"Status\" <> 'Resolved'");
            e.HasOne(a => a.Incident).WithMany(i => i.Alerts).HasForeignKey(a => a.IncidentId);
        });

        b.Entity<Incident>(e =>
        {
            e.HasIndex(i => new { i.SiteId, i.Status, i.StartedAt });
            e.HasIndex(i => i.CorrelationKey).IsUnique().HasFilter("\"Status\" = 'Open'");
        });

        b.Entity<EventLogEntry>(e =>
        {
            e.HasIndex(x => new { x.SiteId, x.Id });
            e.HasIndex(x => x.Timestamp);
        });

        // At most one unfinished maintenance window per device.
        b.Entity<MaintenanceWindow>(e =>
            e.HasIndex(m => new { m.SiteId, m.DeviceId }).IsUnique().HasFilter("\"EndedAt\" IS NULL"));

        b.Entity<AuditEntry>(e => e.HasIndex(a => a.Timestamp));

        b.Entity<UserSite>(e =>
        {
            e.HasKey(u => new { u.UserId, u.SiteId });
            e.HasOne<ApplicationUser>().WithMany(u => u.Sites).HasForeignKey(u => u.UserId);
        });
    }

    private sealed class UtcDateTimeConverter() : ValueConverter<DateTime, DateTime>(
        v => v.Kind == DateTimeKind.Utc ? v : v.ToUniversalTime(),
        v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

    private sealed class NullableUtcDateTimeConverter() : ValueConverter<DateTime?, DateTime?>(
        v => v.HasValue ? (v.Value.Kind == DateTimeKind.Utc ? v : v.Value.ToUniversalTime()) : v,
        v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);
}

/// <summary>Used only by `dotnet ef`, so creating a migration never starts the application.</summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite("Data Source=design-time.db").Options);
}
