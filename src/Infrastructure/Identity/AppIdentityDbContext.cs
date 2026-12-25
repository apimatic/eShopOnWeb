using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public DbSet<MaxioCustomerMapping> MaxioCustomers => Set<MaxioCustomerMapping>();
    public DbSet<MaxioSubscriptionMapping> MaxioSubscriptions => Set<MaxioSubscriptionMapping>();

    public AppIdentityDbContext(DbContextOptions<AppIdentityDbContext> options)
        : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);
        builder.Entity<MaxioCustomerMapping>(entity =>
        {
            entity.HasKey(mapping => new { mapping.SiteSubdomain, mapping.ApplicationUserId });
            entity.Property(mapping => mapping.SiteSubdomain).HasMaxLength(255).IsRequired();
            entity.Property(mapping => mapping.ApplicationUserId).HasMaxLength(450).IsRequired();
            entity.Property(mapping => mapping.CustomerReference).HasMaxLength(255).IsRequired();
            entity.Property(mapping => mapping.Status).HasMaxLength(32).IsRequired();
        });

        builder.Entity<MaxioSubscriptionMapping>(entity =>
        {
            entity.HasKey(mapping => new { mapping.SiteSubdomain, mapping.ApplicationUserId, mapping.ProductHandle });
            entity.Property(mapping => mapping.SiteSubdomain).HasMaxLength(255).IsRequired();
            entity.Property(mapping => mapping.ApplicationUserId).HasMaxLength(450).IsRequired();
            entity.Property(mapping => mapping.ProductHandle).HasMaxLength(255).IsRequired();
            entity.Property(mapping => mapping.SubscriptionReference).HasMaxLength(255).IsRequired();
            entity.Property(mapping => mapping.Status).HasMaxLength(32).IsRequired();
        });
    }
}
