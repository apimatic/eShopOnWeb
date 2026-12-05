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
        builder.Entity<StudioClient>().HasKey(c => c.UserName);
        builder.Entity<StudioBooking>().HasKey(b => new { b.UserName, b.Kind, b.ReferenceKey });
        builder.Entity<StudioBooking>().HasIndex(b => new { b.UserName, b.Kind, b.BookingId });
    }
}
