using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public DbSet<SubscriptionEnrollment> SubscriptionEnrollments => Set<SubscriptionEnrollment>();
    public AppIdentityDbContext(DbContextOptions<AppIdentityDbContext> options)
        : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.Entity<SubscriptionEnrollment>(entity =>
        {
            entity.HasKey(x => new { x.Site, x.UserId, x.ProductHandle });
            entity.Property(x => x.Site).HasMaxLength(200);
            entity.Property(x => x.UserId).HasMaxLength(100);
            entity.Property(x => x.ProductHandle).HasMaxLength(100);
            entity.Property(x => x.Reference).HasMaxLength(64).IsRequired();
            entity.Property(x => x.UniquenessToken).HasMaxLength(64).IsRequired();
        });
        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);
    }
}
