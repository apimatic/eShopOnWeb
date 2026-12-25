using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

// These rows are durable dispatch guards, not a copy of Maxio's billing data.
public sealed class BillingContext : DbContext
{
    public BillingContext(DbContextOptions<BillingContext> options) : base(options) { }
    public DbSet<CustomerAttempt> CustomerAttempts => Set<CustomerAttempt>();
    public DbSet<SubscriptionAttempt> SubscriptionAttempts => Set<SubscriptionAttempt>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<CustomerAttempt>().HasKey(x => x.UserId);
        modelBuilder.Entity<CustomerAttempt>().Property(x => x.UserId).HasMaxLength(128);
        modelBuilder.Entity<CustomerAttempt>().Property(x => x.Reference).HasMaxLength(128).IsRequired();
        modelBuilder.Entity<SubscriptionAttempt>().HasKey(x => new { x.UserId, x.ProductHandle });
        modelBuilder.Entity<SubscriptionAttempt>().Property(x => x.UserId).HasMaxLength(128);
        modelBuilder.Entity<SubscriptionAttempt>().Property(x => x.ProductHandle).HasMaxLength(128);
        modelBuilder.Entity<SubscriptionAttempt>().Property(x => x.Reference).HasMaxLength(128).IsRequired();
    }
}

public sealed class CustomerAttempt
{
    public string UserId { get; set; } = "";
    public string Reference { get; set; } = "";
}

public sealed class SubscriptionAttempt
{
    public string UserId { get; set; } = "";
    public string ProductHandle { get; set; } = "";
    public string Reference { get; set; } = "";
}
