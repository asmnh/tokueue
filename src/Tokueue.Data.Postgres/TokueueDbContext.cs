using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Tokueue.Core;

namespace Tokueue.Data.Postgres;

public sealed class TokueueDbContext(DbContextOptions<TokueueDbContext> options) : DbContext(options)
{
    public DbSet<ApiKey> ApiKeys => Set<ApiKey>();
    public DbSet<DatabaseInitialization> DatabaseInitializations => Set<DatabaseInitialization>();
    public DbSet<RoutingOverride> RoutingOverrides => Set<RoutingOverride>();
    public DbSet<Submission> Submissions => Set<Submission>();
    public DbSet<DispatchAttempt> DispatchAttempts => Set<DispatchAttempt>();
    public DbSet<CallbackDelivery> CallbackDeliveries => Set<CallbackDelivery>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        builder.Entity<ApiKey>(entity =>
        {
            entity.Property(key => key.Verifier).HasMaxLength(64);
            entity.HasIndex(key => key.Verifier).IsUnique();
        });

        builder.Entity<DatabaseInitialization>().Property(initialization => initialization.Id).ValueGeneratedNever();
        builder.Entity<RoutingOverride>().HasKey(setting => setting.Key);

        builder.Entity<Submission>(entity =>
        {
            entity.Property(submission => submission.Mode).HasConversion<string>();
            entity.Property(submission => submission.Status).HasConversion<string>();
            entity.Property(submission => submission.ExpectedLatency).HasConversion<string>();
            entity.PrimitiveCollection(submission => submission.RequiredCapabilities)
                .HasColumnType("text[]")
                .ElementType().HasConversion(new ValueConverter<Capability, string>(
                    capability => capability.Value, value => Capability.Parse(value)));
            entity.Property(submission => submission.InterruptedRetries).HasDefaultValue(0);
            entity.Property(submission => submission.Outcome).HasColumnType("jsonb");
            entity.HasOne<ApiKey>().WithMany().HasForeignKey(submission => submission.ApiKeyId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(submission => new { submission.Status, submission.NextAttemptAt });
        });

        builder.Entity<DispatchAttempt>(entity =>
        {
            entity.Property(attempt => attempt.Status).HasConversion<string>();
            entity.Property(attempt => attempt.Outcome).HasColumnType("jsonb");
            entity.HasOne<Submission>().WithMany().HasForeignKey(attempt => attempt.SubmissionId);
        });

        builder.Entity<CallbackDelivery>(entity =>
        {
            entity.Property(delivery => delivery.Status).HasConversion<string>();
            entity.HasOne<Submission>().WithOne(submission => submission.Callback).HasForeignKey<CallbackDelivery>(delivery => delivery.SubmissionId);
            entity.HasIndex(delivery => new { delivery.Status, delivery.NextAttemptAt });
        });
    }
}
