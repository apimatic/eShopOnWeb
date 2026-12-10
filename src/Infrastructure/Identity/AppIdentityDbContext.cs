using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public AppIdentityDbContext(DbContextOptions<AppIdentityDbContext> options)
        : base(options)
    {
    }

    public DbSet<StudioClientLink> StudioClientLinks => Set<StudioClientLink>();
    public DbSet<StudioBookingClaim> StudioBookingClaims => Set<StudioBookingClaim>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.Entity<StudioClientLink>(e =>
        {
            e.HasKey(x => x.UserName);
            e.Property(x => x.UserName).HasMaxLength(256);
            e.Property(x => x.Status).HasMaxLength(20).IsConcurrencyToken();
            e.Property(x => x.MindbodyClientId).HasMaxLength(64);
        });
        builder.Entity<StudioBookingClaim>(e =>
        {
            e.HasKey(x => new { x.UserName, x.Kind, x.Reference });
            e.Property(x => x.UserName).HasMaxLength(256);
            e.Property(x => x.Kind).HasMaxLength(20);
            e.Property(x => x.Reference).HasMaxLength(100);
            e.Property(x => x.Status).HasMaxLength(20).IsConcurrencyToken();
        });
        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);
    }
}
