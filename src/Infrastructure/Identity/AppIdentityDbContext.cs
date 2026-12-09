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
    public DbSet<StudioBooking> StudioBookings => Set<StudioBooking>();
    public DbSet<StudioCancelClaim> StudioCancelClaims => Set<StudioCancelClaim>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.Entity<StudioClientLink>().HasKey(e => e.UserId);
        builder.Entity<StudioClientLink>().Property(e => e.UserId).HasMaxLength(450);
        builder.Entity<StudioBookingClaim>().HasKey(e => e.Key);
        builder.Entity<StudioBookingClaim>().Property(e => e.Key).HasMaxLength(450);
        builder.Entity<StudioBooking>().HasKey(e => new { e.Kind, e.BookingId });
        builder.Entity<StudioBooking>().Property(e => e.Kind).HasMaxLength(20);
        builder.Entity<StudioBooking>().HasIndex(e => e.OwnerUserId);
        builder.Entity<StudioCancelClaim>().HasKey(e => new { e.Kind, e.BookingId });
        builder.Entity<StudioCancelClaim>().Property(e => e.Kind).HasMaxLength(20);
        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);
    }
}
