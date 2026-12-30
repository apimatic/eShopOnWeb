using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public AppIdentityDbContext(DbContextOptions<AppIdentityDbContext> options)
        : base(options)
    {
    }

    public DbSet<BillingCustomerClaim> BillingCustomerClaims => Set<BillingCustomerClaim>();

    public DbSet<BillingSubscriptionClaim> BillingSubscriptionClaims => Set<BillingSubscriptionClaim>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.Entity<BillingCustomerClaim>(entity =>
        {
            entity.HasKey(claim => claim.UserId);
            entity.Property(claim => claim.UserId).HasMaxLength(450);
            entity.Property(claim => claim.CustomerReference).HasMaxLength(80).IsRequired();
        });

        builder.Entity<BillingSubscriptionClaim>(entity =>
        {
            entity.HasIndex(claim => new { claim.UserId, claim.ProductHandle }).IsUnique();
            entity.Property(claim => claim.UserId).HasMaxLength(450).IsRequired();
            entity.Property(claim => claim.ProductHandle).HasMaxLength(255).IsRequired();
            entity.Property(claim => claim.SubscriptionReference).HasMaxLength(100).IsRequired();
        });

        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);
    }
}
