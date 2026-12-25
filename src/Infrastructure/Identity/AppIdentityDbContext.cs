using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public DbSet<SubscriptionEnrollment> SubscriptionEnrollments => Set<SubscriptionEnrollment>();
    public AppIdentityDbContext(DbContextOptions<AppIdentityDbContext> options)
        : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.Entity<SubscriptionEnrollment>().HasKey(x => x.Id);
        builder.Entity<SubscriptionEnrollment>().Property(x => x.Id).HasMaxLength(64);
        builder.Entity<SubscriptionEnrollment>().Property(x => x.Reference).HasMaxLength(100).IsRequired();
        builder.Entity<SubscriptionEnrollment>().Property(x => x.UserId).HasMaxLength(450).IsRequired();
        builder.Entity<SubscriptionEnrollment>().Property(x => x.PlanHandle).HasMaxLength(255).IsRequired();
        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);
    }
}
