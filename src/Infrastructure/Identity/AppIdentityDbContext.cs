using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public DbSet<MaxioCustomerMapping> MaxioCustomerMappings => Set<MaxioCustomerMapping>();
    public DbSet<MaxioSubscriptionMapping> MaxioSubscriptionMappings => Set<MaxioSubscriptionMapping>();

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

        builder.Entity<MaxioCustomerMapping>(entity =>
        {
            entity.HasKey(mapping => mapping.UserId);
            entity.Property(mapping => mapping.UserId).HasMaxLength(450);
            entity.Property(mapping => mapping.Status).HasMaxLength(16).IsRequired();
            entity.HasIndex(mapping => mapping.CustomerId).IsUnique().HasFilter("[CustomerId] IS NOT NULL");
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(mapping => mapping.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<MaxioSubscriptionMapping>(entity =>
        {
            entity.HasKey(mapping => mapping.OperationKey);
            entity.Property(mapping => mapping.OperationKey).HasMaxLength(64);
            entity.Property(mapping => mapping.UserId).HasMaxLength(450).IsRequired();
            entity.Property(mapping => mapping.PlanHandle).HasMaxLength(255).IsRequired();
            entity.Property(mapping => mapping.AttemptReference).HasMaxLength(64).IsRequired();
            entity.Property(mapping => mapping.Status).HasMaxLength(16).IsRequired();
            entity.HasIndex(mapping => mapping.AttemptReference).IsUnique();
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(mapping => mapping.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
