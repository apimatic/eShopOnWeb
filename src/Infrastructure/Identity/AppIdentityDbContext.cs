using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public DbSet<MaxioCustomerLink> MaxioCustomerLinks => Set<MaxioCustomerLink>();
    public DbSet<MaxioSubscriptionEnrollment> MaxioSubscriptionEnrollments => Set<MaxioSubscriptionEnrollment>();

    public AppIdentityDbContext(DbContextOptions<AppIdentityDbContext> options)
        : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);

        builder.Entity<MaxioCustomerLink>(entity =>
        {
            entity.HasKey(link => link.UserId);
            entity.Property(link => link.UserId).HasMaxLength(450);
            entity.Property(link => link.Reference).IsRequired();
            entity.HasIndex(link => link.Reference).IsUnique();
        });

        builder.Entity<MaxioSubscriptionEnrollment>(entity =>
        {
            entity.HasKey(enrollment => enrollment.UserId);
            entity.Property(enrollment => enrollment.UserId).HasMaxLength(450);
            entity.Property(enrollment => enrollment.ProductHandle).IsRequired();
            entity.Property(enrollment => enrollment.Reference).IsRequired();
            entity.HasIndex(enrollment => enrollment.Reference).IsUnique();
        });
    }
}
