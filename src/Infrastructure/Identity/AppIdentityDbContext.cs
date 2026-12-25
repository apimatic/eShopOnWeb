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
        claim.HasKey(c => c.Id);
        claim.Property(c => c.Id).HasMaxLength(450).ValueGeneratedNever();
        claim.Property(c => c.AttemptId).ValueGeneratedNever();
        claim.Property(c => c.UserId).HasMaxLength(450).IsRequired();
        claim.Property(c => c.Kind).HasMaxLength(32).IsRequired();
        claim.Property(c => c.Reference).HasMaxLength(256).IsRequired();
        claim.Property(c => c.ProductHandle).HasMaxLength(256);
        claim.Property(c => c.CollectionMethod).HasMaxLength(32);
        claim.Property(c => c.State).HasMaxLength(32).IsRequired();
        claim.HasIndex(c => new { c.State, c.LastReconciledAt, c.CreatedAt });
    }
}
