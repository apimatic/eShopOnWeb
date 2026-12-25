using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public AppIdentityDbContext(DbContextOptions<AppIdentityDbContext> options)
        : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.Entity<BillingClaim>(claim =>
        {
            claim.ToTable("BillingClaims");
            claim.HasKey(row => row.Reference);
            claim.Property(row => row.Reference).HasMaxLength(80);
            claim.Property(row => row.OwnerScope).HasMaxLength(64).IsRequired();
            claim.Property(row => row.PlanHandle).HasMaxLength(255);
            claim.Property(row => row.ProviderId).IsConcurrencyToken();
            claim.HasIndex(row => row.OwnerScope);
        });
    }
}
