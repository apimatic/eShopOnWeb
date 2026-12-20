using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.Infrastructure.Data.Config;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Persistence for the userId -> Maxio subscription mapping. Kept separate from the catalog
/// and identity contexts so its schema and migration history evolve independently.
/// </summary>
public class SubscriptionContext : DbContext
{
#pragma warning disable CS8618 // Required by Entity Framework
    public SubscriptionContext(DbContextOptions<SubscriptionContext> options) : base(options) { }
#pragma warning restore CS8618

    public DbSet<UserSubscription> UserSubscriptions { get; set; }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        UserSubscriptionConfiguration.Configure(builder.Entity<UserSubscription>());
    }
}
