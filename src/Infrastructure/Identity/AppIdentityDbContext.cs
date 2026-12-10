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
    public DbSet<StudioBooking> StudioBookings => Set<StudioBooking>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);

        builder.Entity<StudioClientLink>(e =>
        {
            e.HasKey(x => x.UserId);
            e.Property(x => x.UserId).HasMaxLength(450);
            e.Property(x => x.State).HasMaxLength(20);
            e.Property(x => x.NewId).HasMaxLength(64);
            e.Property(x => x.MindbodyClientId).HasMaxLength(64);
        });

        builder.Entity<StudioBooking>(e =>
        {
            e.HasKey(x => new { x.UserId, x.Kind, x.TargetKey });
            e.Property(x => x.UserId).HasMaxLength(450);
            e.Property(x => x.Kind).HasMaxLength(20);
            e.Property(x => x.TargetKey).HasMaxLength(100);
            e.Property(x => x.State).HasMaxLength(20);
            e.Property(x => x.MindbodyClientId).HasMaxLength(64);
            e.Property(x => x.Version).IsConcurrencyToken();
            e.HasIndex(x => x.BookingId).IsUnique();
        });
    }
}
