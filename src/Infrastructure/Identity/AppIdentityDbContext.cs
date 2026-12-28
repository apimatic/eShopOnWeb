using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public AppIdentityDbContext(DbContextOptions<AppIdentityDbContext> options)
        : base(options)
    {
    }

    public DbSet<MaxioCustomerMapping> MaxioCustomerMappings => Set<MaxioCustomerMapping>();

    public DbSet<MaxioSubscriptionClaim> MaxioSubscriptionClaims => Set<MaxioSubscriptionClaim>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);

        builder.Entity<MaxioCustomerMapping>(entity =>
        {
            entity.ToTable("MaxioCustomerMappings");
            entity.HasKey(mapping => mapping.UserId);
            entity.Property(mapping => mapping.UserId).HasMaxLength(450).IsRequired();
            entity.Property(mapping => mapping.CustomerReference).HasMaxLength(80).IsRequired();
            entity.Property(mapping => mapping.Status).HasMaxLength(32).IsRequired();
            entity.HasIndex(mapping => mapping.CustomerReference).IsUnique();
            entity.HasOne<ApplicationUser>()
                .WithMany()
                .HasForeignKey(mapping => mapping.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<MaxioSubscriptionClaim>(entity =>
        {
            entity.ToTable("MaxioSubscriptionClaims");
            entity.HasKey(claim => claim.ClaimId);
            entity.Property(claim => claim.ClaimId).HasMaxLength(64).IsRequired();
            entity.Property(claim => claim.UserId).HasMaxLength(450).IsRequired();
            entity.Property(claim => claim.PlanHandle).HasMaxLength(100).IsRequired();
            entity.Property(claim => claim.SubscriptionReference).HasMaxLength(80).IsRequired();
            entity.Property(claim => claim.Status).HasMaxLength(32).IsRequired();
            entity.Property(claim => claim.PlanName).HasMaxLength(255);
            entity.Property(claim => claim.IntervalUnit).HasMaxLength(32);
            entity.Property(claim => claim.SubscriptionState).HasMaxLength(64);
            entity.HasIndex(claim => claim.SubscriptionReference).IsUnique();
            entity.HasOne<ApplicationUser>()
                .WithMany()
                .HasForeignKey(claim => claim.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
