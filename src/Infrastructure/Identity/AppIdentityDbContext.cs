using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public DbSet<MaxioSubscriptionEnrollment> MaxioSubscriptionEnrollments => Set<MaxioSubscriptionEnrollment>();

    public AppIdentityDbContext(DbContextOptions<AppIdentityDbContext> options)
        : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.Entity<MaxioSubscriptionEnrollment>(entity =>
        {
            entity.ToTable("MaxioSubscriptionEnrollments");
            entity.HasKey(enrollment => new { enrollment.UserId, enrollment.ProductHandle });
            entity.Property(enrollment => enrollment.UserId).HasMaxLength(450);
            entity.Property(enrollment => enrollment.ProductHandle).HasMaxLength(255);
            entity.Property(enrollment => enrollment.SubscriptionReference).HasMaxLength(450).IsRequired();
            entity.Property(enrollment => enrollment.State).HasMaxLength(32).IsRequired();
            entity.Property(enrollment => enrollment.LeaseToken).IsConcurrencyToken();
            entity.HasOne<ApplicationUser>()
                .WithMany()
                .HasForeignKey(enrollment => enrollment.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });
        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);
    }
}
