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
            e.HasKey(c => c.AppUserId);
            e.Property(c => c.AppUserId).HasMaxLength(450);
            e.Property(c => c.State).HasMaxLength(20);
            e.Property(c => c.Version).IsConcurrencyToken();
        });
        builder.Entity<StudioBooking>(e =>
        {
            e.HasKey(b => new { b.AppUserId, b.Kind, b.TargetKey });
            e.Property(b => b.AppUserId).HasMaxLength(450);
            e.Property(b => b.Kind).HasMaxLength(20);
            e.Property(b => b.TargetKey).HasMaxLength(200);
            e.Property(b => b.State).HasMaxLength(20);
            e.Property(b => b.Version).IsConcurrencyToken();
            e.HasIndex(b => b.Id).IsUnique();
        });
        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);
    }
}
