using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public AppIdentityDbContext(DbContextOptions<AppIdentityDbContext> options)
        : base(options)
    {
    }

    public DbSet<BillingEnrollment> BillingEnrollments => Set<BillingEnrollment>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.Entity<BillingEnrollment>(entity =>
        {
            entity.HasKey(enrollment => enrollment.Reference);
            entity.Property(enrollment => enrollment.Reference).HasMaxLength(80).ValueGeneratedNever();
        });
    }
}
