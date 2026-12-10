using Microsoft.EntityFrameworkCore;

namespace SensorData;

public sealed class IotDbContext : DbContext
{
    public IotDbContext(DbContextOptions<IotDbContext> options) : base(options)
    {
    }

    public DbSet<SensorEntity> Sensors => Set<SensorEntity>();
    public DbSet<SensorReadingEntity> SensorReadings => Set<SensorReadingEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SensorEntity>(entity =>
        {
            entity.ToTable("sensors");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasMaxLength(64).IsRequired();
            entity.Property(x => x.Name).HasMaxLength(120).IsRequired();
            entity.Property(x => x.Type).HasMaxLength(50).IsRequired();
            entity.Property(x => x.Unit).HasMaxLength(20).IsRequired();
            entity.Property(x => x.Location).HasMaxLength(120).IsRequired();
            entity.Property(x => x.AlertThreshold).IsRequired();
            entity.Property(x => x.CreatedAt).IsRequired();
            entity.Property(x => x.UpdatedAt).IsRequired();
        });

        modelBuilder.Entity<SensorReadingEntity>(entity =>
        {
            entity.ToTable("sensor_readings");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.SensorId).HasMaxLength(64).IsRequired();
            entity.Property(x => x.MeasuredAt).IsRequired();
            entity.Property(x => x.Value).IsRequired();
            entity.Property(x => x.AlertThreshold).IsRequired();
            entity.Property(x => x.AlertStatus).HasMaxLength(20).IsRequired();
            entity.Property(x => x.IsAlert).IsRequired();
            entity.Property(x => x.CorrelationId).HasMaxLength(64).IsRequired();
            entity.Property(x => x.ProcessedAt).IsRequired();

            entity.HasIndex(x => new { x.SensorId, x.MeasuredAt })
                .IsDescending(false, true);

            entity.HasIndex(x => new { x.IsAlert, x.ProcessedAt })
                .IsDescending(false, true);

            entity.HasOne(x => x.Sensor)
                .WithMany(s => s.Readings)
                .HasForeignKey(x => x.SensorId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}
