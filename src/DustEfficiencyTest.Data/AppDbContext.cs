using DustEfficiencyTest.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace DustEfficiencyTest.Data;

public sealed class AppDbContext : DbContext
{
    public DbSet<PlcConfigEntity> PlcConfigs => Set<PlcConfigEntity>();
    public DbSet<TestSessionEntity> TestSessions => Set<TestSessionEntity>();
    public DbSet<MeasurementPointEntity> MeasurementPoints => Set<MeasurementPointEntity>();
    public DbSet<ReportExportEntity> ReportExports => Set<ReportExportEntity>();

    public AppDbContext(DbContextOptions<AppDbContext> options)
        : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<PlcConfigEntity>(entity =>
        {
            entity.ToTable("PlcConfigs");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.IpAddress).HasMaxLength(64).IsRequired();
            entity.Property(e => e.TriggerAddress).HasMaxLength(32).IsRequired();
            entity.Property(e => e.CycleCountAddress).HasMaxLength(32).IsRequired();
            entity.Property(e => e.DistanceAddress).HasMaxLength(32).IsRequired();
            entity.Property(e => e.PressureAddress).HasMaxLength(32).IsRequired();
            entity.Property(e => e.VoltageAddress).HasMaxLength(32).IsRequired();
            entity.Property(e => e.CurrentAddress).HasMaxLength(32).IsRequired();
            entity.Property(e => e.PowerAddress).HasMaxLength(32).IsRequired();
            entity.Property(e => e.ScaleAddress).HasMaxLength(32).IsRequired();
            entity.Property(e => e.StartPositionAddress).HasMaxLength(32).IsRequired();
            entity.Property(e => e.EndPositionAddress).HasMaxLength(32).IsRequired();
            entity.Property(e => e.DustWeightAddress).HasMaxLength(32).IsRequired();
            entity.Property(e => e.BinEmptyWeightAddress).HasMaxLength(32).IsRequired();
            entity.Property(e => e.BinAfterWeightAddress).HasMaxLength(32).IsRequired();
            entity.Property(e => e.ScalePortName).HasMaxLength(32).IsRequired();
            entity.Property(e => e.ReportOutputDirectory).HasMaxLength(500).IsRequired();
            entity.Property(e => e.ReportTemplateFileName).HasMaxLength(255).IsRequired();
        });

        modelBuilder.Entity<TestSessionEntity>(entity =>
        {
            entity.ToTable("TestSessions");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.SessionName).HasMaxLength(128).IsRequired();
            entity.Property(e => e.PlcIp).HasMaxLength(64).IsRequired();
            entity.Property(e => e.CycleCountAddress).HasMaxLength(32).IsRequired();
            entity.Property(e => e.ScaleAddress).HasMaxLength(32).IsRequired();
            entity.Property(e => e.StartPositionAddress).HasMaxLength(32).IsRequired();
            entity.Property(e => e.EndPositionAddress).HasMaxLength(32).IsRequired();
            entity.HasIndex(e => e.StartTime);
        });

        modelBuilder.Entity<ReportExportEntity>(entity =>
        {
            entity.ToTable("ReportExports");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.SessionName).HasMaxLength(128).IsRequired();
            entity.Property(e => e.FilePath).HasMaxLength(500).IsRequired();
            entity.Property(e => e.Format).HasMaxLength(16).IsRequired();
            entity.Property(e => e.TestNumber).HasMaxLength(256).IsRequired();
            entity.HasIndex(e => e.TestSessionId);
        });

        modelBuilder.Entity<MeasurementPointEntity>(entity =>
        {
            entity.ToTable("MeasurementPoints");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.TestSessionId, e.SampleIndex });
            entity.HasOne(e => e.TestSession)
                  .WithMany(s => s.Points)
                  .HasForeignKey(e => e.TestSessionId)
                  .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
