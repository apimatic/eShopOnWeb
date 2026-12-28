using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public DbSet<MaxioCustomerLink> MaxioCustomerLinks => Set<MaxioCustomerLink>();
    public DbSet<MaxioSubscriptionAttempt> MaxioSubscriptionAttempts => Set<MaxioSubscriptionAttempt>();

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
            entity.Property(link => link.Status).HasMaxLength(32).IsRequired();
            entity.Property(link => link.ConcurrencyStamp).IsConcurrencyToken();
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(link => link.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<MaxioSubscriptionAttempt>(entity =>
        {
            entity.HasKey(attempt => new { attempt.UserId, attempt.IdempotencyKeyHash });
            entity.Property(attempt => attempt.UserId).HasMaxLength(450);
            entity.Property(attempt => attempt.IdempotencyKeyHash).HasMaxLength(64);
            entity.Property(attempt => attempt.ProductHandle).HasMaxLength(255).IsRequired();
            entity.Property(attempt => attempt.SubscriptionReference).HasMaxLength(96).IsRequired();
            entity.Property(attempt => attempt.Status).HasMaxLength(32).IsRequired();
            entity.Property(attempt => attempt.ConcurrencyStamp).IsConcurrencyToken();
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(attempt => attempt.UserId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
