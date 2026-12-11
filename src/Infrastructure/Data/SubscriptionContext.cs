using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data;

public class SubscriptionContext : DbContext
{
    public SubscriptionContext(DbContextOptions<SubscriptionContext> options) : base(options) { }

    public DbSet<UserSubscription> UserSubscriptions { get; set; } = null!;

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.Entity<UserSubscription>(e =>
        {
            e.HasKey(s => new { s.UserId, s.PlanHandle });
            e.Property(s => s.UserId).HasMaxLength(450);
            e.Property(s => s.PlanHandle).HasMaxLength(200);
            e.Property(s => s.SubscriptionReference).HasMaxLength(700).IsRequired();
            e.Property(s => s.Status).HasMaxLength(30).IsRequired();
        });
    }
}
