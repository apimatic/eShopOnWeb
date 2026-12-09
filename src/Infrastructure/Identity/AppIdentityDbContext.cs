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
            e.HasKey(c => c.Username);
            e.Property(c => c.Username).HasMaxLength(256);
            e.Property(c => c.NewId).HasMaxLength(64).IsRequired();
            e.Property(c => c.MindbodyClientId).HasMaxLength(64);
            e.Property(c => c.State).HasMaxLength(16).IsRequired();
            e.Property(c => c.Version).IsConcurrencyToken();
            e.HasIndex(c => c.NewId).IsUnique();
        });
        builder.Entity<StudioBooking>(e =>
        {
            e.HasKey(b => new { b.Kind, b.Username, b.TargetKey });
            e.Property(b => b.Kind).HasMaxLength(16);
            e.Property(b => b.Username).HasMaxLength(256);
            e.Property(b => b.TargetKey).HasMaxLength(128);
            e.Property(b => b.MindbodyClientId).HasMaxLength(64).IsRequired();
            e.Property(b => b.State).HasMaxLength(16).IsRequired();
            e.Property(b => b.CreatedBy).HasMaxLength(256);
            e.Property(b => b.Version).IsConcurrencyToken();
            e.HasIndex(b => new { b.Kind, b.BookingId });
        });
        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);
    }
}
