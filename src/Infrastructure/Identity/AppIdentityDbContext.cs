using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public AppIdentityDbContext(DbContextOptions<AppIdentityDbContext> options)
        : base(options)
    {
    }

    public DbSet<StudioClient> StudioClients => Set<StudioClient>();
    public DbSet<StudioBooking> StudioBookings => Set<StudioBooking>();
    public DbSet<StudioCancelClaim> StudioCancelClaims => Set<StudioCancelClaim>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);
        builder.Entity<StudioClient>(e => { e.HasKey(x => x.UserId); e.Property(x => x.UserId).HasMaxLength(450); e.Property(x => x.MindbodyClientId).HasMaxLength(64); e.Property(x => x.State).HasMaxLength(16); });
        builder.Entity<StudioBooking>(e => { e.HasKey(x => x.BookingKey); e.Property(x => x.BookingKey).HasMaxLength(300); e.Property(x => x.UserId).HasMaxLength(450); e.Property(x => x.Kind).HasMaxLength(16); e.Property(x => x.State).HasMaxLength(16); e.HasIndex(x => new { x.UserId, x.Kind, x.ProviderBookingId }); });
        builder.Entity<StudioCancelClaim>(e => { e.HasKey(x => x.BookingKey); e.Property(x => x.BookingKey).HasMaxLength(300); e.Property(x => x.State).HasMaxLength(16); });
    }
}
