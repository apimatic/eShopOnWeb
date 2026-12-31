using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public AppIdentityDbContext(DbContextOptions<AppIdentityDbContext> options)
        : base(options)
    {
    }

    public DbSet<MaxioCustomerClaim> MaxioCustomerClaims => Set<MaxioCustomerClaim>();

    public DbSet<MaxioSubscriptionClaim> MaxioSubscriptionClaims => Set<MaxioSubscriptionClaim>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);

        builder.Entity<MaxioCustomerClaim>(entity =>
        {
            entity.HasKey(claim => claim.UserId);
            entity.Property(claim => claim.CustomerReference).HasMaxLength(100).IsRequired();
            entity.HasIndex(claim => claim.CustomerReference).IsUnique();
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(claim => claim.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<MaxioSubscriptionClaim>(entity =>
        {
            entity.HasKey(claim => claim.SubscriptionReference);
            entity.Property(claim => claim.ProductHandle).HasMaxLength(200).IsRequired();
            entity.Property(claim => claim.SubscriptionReference).HasMaxLength(100).IsRequired();
            entity.HasIndex(claim => claim.UserId);
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(claim => claim.UserId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
