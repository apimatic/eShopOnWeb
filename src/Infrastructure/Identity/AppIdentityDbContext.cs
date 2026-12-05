using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public AppIdentityDbContext(DbContextOptions<AppIdentityDbContext> options)
        : base(options)
    {
    }

    public DbSet<StudioClientLink> StudioClientLinks => Set<StudioClientLink>();
    public DbSet<StudioClientOwner> StudioClientOwners => Set<StudioClientOwner>();
    public DbSet<StudioBookingClaim> StudioBookingClaims => Set<StudioBookingClaim>();
    public DbSet<StudioBooking> StudioBookings => Set<StudioBooking>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);

        // Every duplicate guard for the studio feature is a primary key (refused by the in-memory provider too).
        builder.Entity<StudioClientLink>(e =>
        {
            e.HasKey(x => x.UserId);
            e.Property(x => x.UserId).HasMaxLength(450);
            e.Property(x => x.MindbodyClientId).HasMaxLength(100);
        });
        builder.Entity<StudioClientOwner>(e =>
        {
            e.HasKey(x => x.MindbodyClientId);
            e.Property(x => x.MindbodyClientId).HasMaxLength(100);
            e.Property(x => x.UserId).HasMaxLength(450);
        });
        builder.Entity<StudioBookingClaim>(e =>
        {
            e.HasKey(x => new { x.UserId, x.TargetKey });
            e.Property(x => x.UserId).HasMaxLength(450);
            e.Property(x => x.TargetKey).HasMaxLength(200);
        });
        builder.Entity<StudioBooking>(e =>
        {
            e.HasKey(x => x.BookingId);
            e.HasIndex(x => x.UserId);
            e.Property(x => x.UserId).HasMaxLength(450);
            e.Property(x => x.MindbodyClientId).HasMaxLength(100);
            e.Property(x => x.Title).HasMaxLength(300);
        });
    }
}
