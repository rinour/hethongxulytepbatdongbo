using AsyncFileProcessing.Infrastructure.Entities;
using Microsoft.EntityFrameworkCore;

namespace AsyncFileProcessing.Infrastructure.Persistence;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<FileEntity> Files => Set<FileEntity>();
    public DbSet<JobEntity> Jobs => Set<JobEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<FileEntity>(entity =>
        {
            entity.ToTable("files");
            entity.HasKey(x => x.Id);

            entity.Property(x => x.OriginalFileName).HasMaxLength(512).IsRequired();
            entity.Property(x => x.StoredPath).HasMaxLength(1024).IsRequired();
            entity.Property(x => x.ContentType).HasMaxLength(256).IsRequired();
            entity.Property(x => x.Description).HasMaxLength(1024);
            entity.Property(x => x.CorrelationId).HasMaxLength(128).IsRequired();

            entity.HasIndex(x => x.UploadedAt);
        });

        modelBuilder.Entity<JobEntity>(entity =>
        {
            entity.ToTable("jobs");
            entity.HasKey(x => x.Id);

            entity.Property(x => x.Operation).HasConversion<string>().HasMaxLength(64).IsRequired();
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(64).IsRequired();
            entity.Property(x => x.CorrelationId).HasMaxLength(128).IsRequired();
            entity.Property(x => x.ResultPath).HasMaxLength(1024);
            entity.Property(x => x.ResultFileName).HasMaxLength(512);
            entity.Property(x => x.ResultContentType).HasMaxLength(256);
            entity.Property(x => x.ErrorMessage).HasMaxLength(2048);

            entity.HasOne(x => x.File)
                .WithMany(f => f.Jobs)
                .HasForeignKey(x => x.FileId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(x => x.Status);
            entity.HasIndex(x => x.FileId);
            entity.HasIndex(x => x.CreatedAt);
            entity.HasIndex(x => new { x.PublishedToQueue, x.Status });
        });
    }
}
