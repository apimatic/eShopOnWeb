using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public AppIdentityDbContext(DbContextOptions<AppIdentityDbContext> options)
        : base(options)
    {
    }

    public DbSet<StudioClientMapping> StudioClientMappings => Set<StudioClientMapping>();
    public DbSet<StudioBooking> StudioBookings => Set<StudioBooking>();
    public DbSet<StudioCancelClaim> StudioCancelClaims => Set<StudioCancelClaim>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);
        builder.Entity<StudioClientMapping>().HasKey(m => m.UserId);
        builder.Entity<StudioBooking>().HasKey(b => b.BookingKey);
        builder.Entity<StudioCancelClaim>().HasKey(c => c.BookingKey);
    }
}
