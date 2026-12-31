using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public DbSet<MaxioCustomerLink> MaxioCustomerLinks => Set<MaxioCustomerLink>();
    public DbSet<MaxioSubscriptionClaim> MaxioSubscriptionClaims => Set<MaxioSubscriptionClaim>();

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
            entity.ToTable("MaxioCustomerLinks");
            entity.HasKey(link => link.UserId);
            entity.Property(link => link.UserId).HasMaxLength(450);
            entity.Property(link => link.CustomerReference).HasMaxLength(64).IsRequired();
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(link => link.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<MaxioSubscriptionClaim>(entity =>
        {
            entity.ToTable("MaxioSubscriptionClaims");
            // The deterministic provider reference is the claim key. A composite key made from
            // Identity's 450-character user ID and a plan handle exceeds SQL Server's key limit.
            entity.HasKey(claim => claim.SubscriptionReference);
            entity.Property(claim => claim.SubscriptionReference).HasMaxLength(64);
            entity.Property(claim => claim.UserId).HasMaxLength(450);
            entity.Property(claim => claim.ProductHandle).HasMaxLength(255);
            entity.Property(claim => claim.SubscriptionReference).IsRequired();
            entity.HasIndex(claim => claim.UserId);
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(claim => claim.UserId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
