using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public DbSet<BillingWriteClaim> BillingWriteClaims => Set<BillingWriteClaim>();

    public AppIdentityDbContext(DbContextOptions<AppIdentityDbContext> options)
        : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.Entity<BillingWriteClaim>(claim =>
        {
            claim.HasKey(e => e.Key);
            claim.Property(e => e.Key).HasMaxLength(64).IsUnicode(false);
        });
    }
}
