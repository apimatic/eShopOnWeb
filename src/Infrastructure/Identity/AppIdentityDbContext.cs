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

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);

        builder.Entity<StudioClient>(e =>
        {
            e.HasKey(c => c.UserName);
            e.Property(c => c.UserName).HasMaxLength(256);
            e.Property(c => c.MindbodyClientId).HasMaxLength(64);
            e.Property(c => c.State).HasMaxLength(16);
            e.Property(c => c.Version).IsConcurrencyToken();
        });

        builder.Entity<StudioBooking>(e =>
        {
            e.HasKey(b => b.ClaimKey);
            e.Property(b => b.ClaimKey).HasMaxLength(450);
            e.Property(b => b.BookingId).HasMaxLength(32);
            e.HasIndex(b => b.BookingId).IsUnique();
            e.Property(b => b.UserName).HasMaxLength(256);
            e.Property(b => b.Kind).HasMaxLength(16);
            e.Property(b => b.MindbodyClientId).HasMaxLength(64);
            e.Property(b => b.State).HasMaxLength(16);
            e.Property(b => b.Version).IsConcurrencyToken();
        });
    }
}
