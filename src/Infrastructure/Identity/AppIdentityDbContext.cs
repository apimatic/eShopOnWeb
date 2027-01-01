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
        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);
        builder.Entity<MaxioSubscriptionEnrollment>(entity =>
        {
            entity.ToTable("MaxioSubscriptionEnrollments");
            entity.HasKey(enrollment => enrollment.Key);
            entity.Property(enrollment => enrollment.Key).HasMaxLength(64);
            entity.Property(enrollment => enrollment.UserId).HasMaxLength(450).IsRequired();
            entity.Property(enrollment => enrollment.ProductHandle).HasMaxLength(128).IsRequired();
            entity.Property(enrollment => enrollment.SubscriptionReference).HasMaxLength(128).IsRequired();
            entity.Property(enrollment => enrollment.Status).HasMaxLength(16).IsRequired();
            entity.HasIndex(enrollment => enrollment.SubscriptionReference).IsUnique();
            entity.Property(enrollment => enrollment.LastAttemptAt).IsConcurrencyToken();
            entity.HasOne<ApplicationUser>()
                .WithMany()
                .HasForeignKey(enrollment => enrollment.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
