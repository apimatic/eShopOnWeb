using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public AppIdentityDbContext(DbContextOptions<AppIdentityDbContext> options)
        : base(options)
    {
    }

    public DbSet<BillingClaim> BillingClaims => Set<BillingClaim>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        var claim = builder.Entity<BillingClaim>();
        claim.HasKey(c => c.Reference);
        claim.Property(c => c.Reference).HasMaxLength(64);
        claim.Property(c => c.Site).HasMaxLength(64);
        claim.Property(c => c.ProviderId).IsConcurrencyToken();
        claim.Property(c => c.CheckAfter).IsConcurrencyToken();
        claim.HasIndex(c => new { c.Site, c.ProviderId, c.CheckAfter });
    }
}
