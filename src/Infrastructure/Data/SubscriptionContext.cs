using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Store for the Maxio subscription integration's duplicate-prevention claims.
/// The claim rows are saved BEFORE the corresponding Maxio write so a second concurrent
/// caller is refused by the primary key before it can reach the provider. Registered in
/// <see cref="Dependencies.ConfigureServices"/> alongside the other contexts; runs on the
/// InMemory provider when UseOnlyInMemoryDatabase=true (claims then live for one run) and
/// on SQL Server otherwise (a migration for this context is required in that deployment).
/// </summary>
public class SubscriptionContext : DbContext
{
#pragma warning disable CS8618 // Required by Entity Framework
    public SubscriptionContext(DbContextOptions<SubscriptionContext> options) : base(options) { }

    public DbSet<MaxioCustomerClaim> MaxioCustomerClaims { get; set; }
    public DbSet<MaxioSubscriptionClaim> MaxioSubscriptionClaims { get; set; }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<MaxioCustomerClaim>(entity =>
        {
            entity.ToTable("MaxioCustomerClaims");
            entity.HasKey(claim => claim.ClaimKey);
            entity.Property(claim => claim.ClaimKey).HasMaxLength(200);
            entity.Property(claim => claim.MaxioCustomerId);
            entity.Property(claim => claim.CreatedAtUtc);
        });

        builder.Entity<MaxioSubscriptionClaim>(entity =>
        {
            entity.ToTable("MaxioSubscriptionClaims");
            entity.HasKey(claim => claim.ClaimKey);
            entity.Property(claim => claim.ClaimKey).HasMaxLength(200);
            entity.Property(claim => claim.MaxioSubscriptionId);
            entity.Property(claim => claim.SubscriptionState).HasMaxLength(50);
            entity.Property(claim => claim.CreatedAtUtc);
        });
    }
}