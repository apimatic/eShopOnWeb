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
        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);
        builder.Entity<StudioClientLink>(b =>
        {
            b.HasKey(x => x.UserId);
            b.Property(x => x.UserId).HasMaxLength(450);
            b.Property(x => x.State).HasMaxLength(20).IsRequired();
            b.Property(x => x.Version).IsConcurrencyToken();
            b.Property(x => x.MindbodyClientId).HasMaxLength(100);
        });
        builder.Entity<StudioBookingClaim>(b =>
        {
            b.HasKey(x => x.Key);
            b.Property(x => x.Key).HasMaxLength(300);
            b.Property(x => x.OwnerUserId).HasMaxLength(450).IsRequired();
            b.Property(x => x.Kind).HasMaxLength(30).IsRequired();
            b.Property(x => x.State).HasMaxLength(20).IsRequired();
            b.Property(x => x.Version).IsConcurrencyToken();
            b.Property(x => x.BookingId).HasMaxLength(100);
            b.HasIndex(x => new { x.OwnerUserId, x.Kind, x.BookingId });
        });
    }
}
