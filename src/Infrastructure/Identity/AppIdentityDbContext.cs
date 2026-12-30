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
            entity.HasKey(claim => new { claim.UserId, claim.Kind, claim.PlanHandle });
            entity.Property(claim => claim.UserId).HasMaxLength(450);
            entity.Property(claim => claim.PlanHandle).HasMaxLength(200);
            entity.Property(claim => claim.Reference).IsRequired();
            entity.Property(claim => claim.Version).IsConcurrencyToken();
        });
        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);
    }
}
