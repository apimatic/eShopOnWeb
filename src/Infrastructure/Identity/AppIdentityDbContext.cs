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
        builder.Entity<BillingWriteClaim>().HasKey(x => x.Id);
        builder.Entity<BillingWriteClaim>().Property(x => x.Id).HasMaxLength(128);
        builder.Entity<BillingWriteClaim>().Property(x => x.Status).HasMaxLength(16).IsRequired();
        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);
    }
}
