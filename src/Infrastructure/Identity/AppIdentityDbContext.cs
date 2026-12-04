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
    public DbSet<StudioClaim> StudioClaims => Set<StudioClaim>();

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
            e.Property(c => c.State).HasMaxLength(16);
            e.Property(c => c.MindbodyClientId).HasMaxLength(64);
        });
        builder.Entity<StudioClaim>(e =>
        {
            e.HasKey(c => c.Key);
            e.Property(c => c.Key).HasMaxLength(400);
            e.Property(c => c.Kind).HasMaxLength(32);
            e.Property(c => c.UserName).HasMaxLength(256);
            e.Property(c => c.State).HasMaxLength(16);
            e.Property(c => c.BookingId).HasMaxLength(64);
            e.HasIndex(c => new { c.UserName, c.Kind, c.BookingId });
        });
    }
}
