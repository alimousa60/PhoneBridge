using Microsoft.EntityFrameworkCore;
using SignalServer.Domain;

namespace SignalServer.Data;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<Device> Devices => Set<Device>();
    public DbSet<TrustedDevice> TrustedDevices => Set<TrustedDevice>();
    public DbSet<PairingCode> PairingCodes => Set<PairingCode>();
    public DbSet<PairingRequest> PairingRequests => Set<PairingRequest>();
    public DbSet<Session> Sessions => Set<Session>();
    public DbSet<ActivityLog> ActivityLogs => Set<ActivityLog>();
    public DbSet<SecurityLog> SecurityLogs => Set<SecurityLog>();
    public DbSet<Notification> Notifications => Set<Notification>();

    protected override void OnModelCreating(ModelBuilder mb)
    {
        mb.Entity<Device>(e =>
        {
            e.HasKey(x => x.DeviceId);
            e.Property(x => x.DeviceId).HasMaxLength(64);
            e.Property(x => x.DeviceName).HasMaxLength(128);
            e.Property(x => x.Platform).HasMaxLength(32);
            e.Property(x => x.Role).HasMaxLength(16);
            e.Property(x => x.LastIp).HasMaxLength(64);
        });

        mb.Entity<TrustedDevice>(e =>
        {
            e.HasKey(x => x.Id);
            // Unique ordered pair (deviceIdA < deviceIdB) prevents duplicate trust rows.
            e.HasIndex(x => new { x.DeviceIdA, x.DeviceIdB }).IsUnique();
            e.HasOne<Device>().WithMany().HasForeignKey(x => x.DeviceIdA)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Device>().WithMany().HasForeignKey(x => x.DeviceIdB)
                .OnDelete(DeleteBehavior.Restrict);
        });

        mb.Entity<PairingCode>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.ExpiresAt);
            e.HasIndex(x => x.CodeHash);
            // One *active* (unused) code per creator device.
            e.HasIndex(x => x.DeviceId).IsUnique().HasFilter("used = 0");
            e.HasOne<Device>().WithMany().HasForeignKey(x => x.DeviceId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        mb.Entity<PairingRequest>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.CodeId);
            e.HasIndex(x => x.DeviceId);
            e.HasOne<PairingCode>().WithMany().HasForeignKey(x => x.CodeId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Device>().WithMany().HasForeignKey(x => x.DeviceId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        mb.Entity<Session>(e =>
        {
            e.HasKey(x => x.SessionId);
            e.HasIndex(x => x.StartedAt);
            e.HasOne<Device>().WithMany().HasForeignKey(x => x.DesktopId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Device>().WithMany().HasForeignKey(x => x.PhoneId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        mb.Entity<ActivityLog>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.SessionId);
            e.HasOne<Session>().WithMany().HasForeignKey(x => x.SessionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        mb.Entity<SecurityLog>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.At);
        });

        mb.Entity<Notification>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.DeviceId, x.Read });
            e.HasOne<Device>().WithMany().HasForeignKey(x => x.DeviceId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}
