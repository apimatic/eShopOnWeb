using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public AppIdentityDbContext(DbContextOptions<AppIdentityDbContext> options)
        : base(options)
    {
    }

    public DbSet<MaxioSubscriptionSignup> MaxioSubscriptionSignups => Set<MaxioSubscriptionSignup>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);

        builder.Entity<MaxioSubscriptionSignup>(entity =>
        {
            entity.ToTable("MaxioSubscriptionSignups");
            entity.HasKey(signup => signup.Id);
            entity.Property(signup => signup.UserId).HasMaxLength(450).IsRequired();
            entity.Property(signup => signup.ProductHandle).HasMaxLength(255).IsRequired();
            entity.Property(signup => signup.SubscriptionReference).HasMaxLength(64).IsRequired();
            entity.Property(signup => signup.UniquenessToken).HasMaxLength(64).IsRequired();
            entity.HasIndex(signup => new { signup.UserId, signup.ProductHandle }).IsUnique();
            entity.HasIndex(signup => signup.SubscriptionReference).IsUnique();
            entity.HasOne(signup => signup.User)
                .WithMany()
                .HasForeignKey(signup => signup.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
