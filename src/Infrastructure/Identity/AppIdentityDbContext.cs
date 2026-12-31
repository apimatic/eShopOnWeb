using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public AppIdentityDbContext(DbContextOptions<AppIdentityDbContext> options)
        : base(options)
    {
    }

    public DbSet<BillingReservation> BillingReservations => Set<BillingReservation>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.Entity<BillingReservation>().Property(reservation => reservation.Id).HasMaxLength(64);
        builder.Entity<BillingReservation>().Property(reservation => reservation.Reference).HasMaxLength(128);
    }
}
