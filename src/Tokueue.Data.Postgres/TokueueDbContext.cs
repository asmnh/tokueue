using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Tokueue.Core;

namespace Tokueue.Data.Postgres;

public sealed class TokueueDbContext(DbContextOptions<TokueueDbContext> options) : DbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<ApiKey> ApiKeys => Set<ApiKey>();
    public DbSet<DatabaseInitialization> DatabaseInitializations => Set<DatabaseInitialization>();
    public DbSet<RoutingOverride> RoutingOverrides => Set<RoutingOverride>();
    public DbSet<Submission> Submissions => Set<Submission>();
    public DbSet<CallbackDelivery> CallbackDeliveries => Set<CallbackDelivery>();

    public DbSet<StatusAdmission> StatusAdmissions => Set<StatusAdmission>();
    public DbSet<StatusExecution> StatusExecutions => Set<StatusExecution>();
    public DbSet<StatusLoad> StatusLoads => Set<StatusLoad>();
    public DbSet<StatusSlots> StatusSlotSamples => Set<StatusSlots>();
    public DbSet<StatusCoverage> StatusCoverage => Set<StatusCoverage>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        builder.Entity<Account>(entity =>
        {
            entity.HasIndex(account => new { account.Issuer, account.Subject }).IsUnique();
            entity.HasMany(account => account.Keys).WithMany().UsingEntity("AccountKeys");
        });
        builder.Entity<ApiKey>(entity =>
        {
            entity.Property(key => key.Verifier).HasMaxLength(64);
            entity.HasIndex(key => key.Verifier).IsUnique();
        });

        builder.Entity<DatabaseInitialization>().Property(initialization => initialization.Id).ValueGeneratedNever();
        builder.Entity<RoutingOverride>().HasKey(setting => setting.Key);

        builder.Entity<StatusAdmission>(entity =>
        {
            entity.HasKey(item => item.SubmissionId);
            entity.HasIndex(item => item.AcceptedAt);
            entity.Property(item => item.Outcome).HasConversion<string>();
        });
        builder.Entity<StatusExecution>(entity =>
        {
            entity.HasIndex(item => item.AssignedAt);
            entity.HasIndex(item => new { item.Rig, item.DispatchedAt }).HasFilter("\"DispatchedAt\" IS NOT NULL");
            entity.HasIndex(item => new { item.ModelGroup, item.Mode, item.LatencyClass, item.DispatchedAt });
            entity.Property(item => item.Mode).HasConversion<string>();
            entity.Property(item => item.LatencyClass).HasConversion<string>();
        });
        builder.Entity<StatusLoad>().HasIndex(item => item.ObservedAt);
        builder.Entity<StatusSlots>().HasKey(item => new { item.ObservedAt, item.Rig });
        builder.Entity<StatusCoverage>().Property(item => item.Id).ValueGeneratedNever();

        builder.Entity<Submission>(entity =>
        {
            entity.ToTable(table => table.HasCheckConstraint("CK_Submissions_PayloadByMode",
                """("Mode" = 'Synchronous' AND "RequestBody" IS NULL AND "Outcome" IS NULL AND "PromptCacheKey" IS NULL) OR ("Mode" = 'Asynchronous' AND "RequestBody" IS NOT NULL)"""));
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
            entity.HasIndex(submission => new { submission.Status, submission.Mode, submission.ModelGroup, submission.ExpectedLatency });
        });

        builder.Entity<CallbackDelivery>(entity =>
        {
            entity.Property(delivery => delivery.Status).HasConversion<string>();
            entity.HasOne<Submission>().WithOne(submission => submission.Callback).HasForeignKey<CallbackDelivery>(delivery => delivery.SubmissionId);
            entity.HasIndex(delivery => new { delivery.Status, delivery.NextAttemptAt });
        });
    }
}
