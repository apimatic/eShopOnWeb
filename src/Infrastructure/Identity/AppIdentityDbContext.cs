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
        builder.Entity<StudioClient>(e =>
        {
            e.HasKey(c => c.UserId);
            e.Property(c => c.UserId).HasMaxLength(450);
            e.Property(c => c.State).HasMaxLength(20);
            e.Property(c => c.MindbodyClientId).HasMaxLength(100);
            e.Property(c => c.Email).HasMaxLength(256);
            e.Property(c => c.FirstName).HasMaxLength(100);
            e.Property(c => c.LastName).HasMaxLength(100);
        });
        builder.Entity<StudioBooking>(e =>
        {
            e.HasKey(b => b.ClaimKey);
            e.Property(b => b.ClaimKey).HasMaxLength(450);
            e.Property(b => b.Kind).HasMaxLength(20);
            e.Property(b => b.UserId).HasMaxLength(450);
            e.Property(b => b.State).HasMaxLength(20).IsConcurrencyToken();
            e.HasIndex(b => b.BookingId).IsUnique();
            e.HasIndex(b => new { b.UserId, b.Kind });
        });
        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);
    }
}
