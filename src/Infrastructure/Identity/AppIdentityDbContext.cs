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
            e.HasKey(x => x.UserKey);
            e.Property(x => x.UserKey).HasMaxLength(256);
            e.Property(x => x.State).HasMaxLength(16);
            e.Property(x => x.MindbodyClientId).HasMaxLength(64);
            e.Property(x => x.Version).IsConcurrencyToken();
        });
        builder.Entity<StudioBookingClaim>(e =>
        {
            e.HasKey(x => new { x.Kind, x.UserKey, x.TargetKey });
            e.Property(x => x.Kind).HasMaxLength(16);
            e.Property(x => x.UserKey).HasMaxLength(256);
            e.Property(x => x.TargetKey).HasMaxLength(128);
            e.Property(x => x.State).HasMaxLength(16);
            e.Property(x => x.MindbodyClientId).HasMaxLength(64);
            e.Property(x => x.Version).IsConcurrencyToken();
            e.HasIndex(x => new { x.Kind, x.UserKey, x.BookingId });
        });
        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);
    }
}
