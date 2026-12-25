using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public DbSet<BillingClaim> BillingClaims => Set<BillingClaim>();
    public AppIdentityDbContext(DbContextOptions<AppIdentityDbContext> options)
        : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.Entity<BillingClaim>(entity =>
        {
            entity.HasKey(x => new { x.UserId, x.Kind, x.PlanHandle });
            entity.Property(x => x.UserId).HasMaxLength(128);
            entity.Property(x => x.Kind).HasMaxLength(20);
            entity.Property(x => x.PlanHandle).HasMaxLength(160);
            entity.Property(x => x.Reference).HasMaxLength(100).IsRequired();
        });
        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);
    }
}
