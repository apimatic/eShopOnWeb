using System;
using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.Infrastructure.Data;

public class UserSubscriptionRecord
{
    public int Id { get; set; }
    public string UserIdentifier { get; set; } = string.Empty;
    public int MaxioCustomerId { get; set; }
    public int MaxioSubscriptionId { get; set; }
    public string PlanHandle { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string? MaxioReference { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public class SubscriptionDbContext : DbContext
{
    public SubscriptionDbContext(DbContextOptions<SubscriptionDbContext> options)
        : base(options)
    {
    }

    public DbSet<UserSubscriptionRecord> UserSubscriptions => Set<UserSubscriptionRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<UserSubscriptionRecord>(entity =>
        {
            entity.ToTable("UserSubscriptions");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.UserIdentifier).HasMaxLength(320).IsRequired();
            entity.Property(e => e.PlanHandle).HasMaxLength(200).IsRequired();
            entity.Property(e => e.State).HasMaxLength(64).IsRequired();
            entity.Property(e => e.MaxioReference).HasMaxLength(320);
            entity.HasIndex(e => new { e.UserIdentifier, e.MaxioSubscriptionId }).IsUnique();
            entity.HasIndex(e => new { e.UserIdentifier, e.PlanHandle });
        });
    }
}
