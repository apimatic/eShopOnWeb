using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public DbSet<MaxioCustomerClaim> MaxioCustomerClaims => Set<MaxioCustomerClaim>();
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
        builder.Entity<MaxioCustomerClaim>(entity =>
        {
            entity.HasKey(claim => claim.UserId);
            entity.Property(claim => claim.UserId).HasMaxLength(450);
            entity.Property(claim => claim.Reference).HasMaxLength(64).IsRequired();
            entity.HasIndex(claim => claim.LastCheckedAtUtc);
            entity.HasOne<ApplicationUser>()
                .WithMany()
                .HasForeignKey(claim => claim.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<MaxioSubscriptionClaim>(entity =>
        {
            entity.HasKey(claim => new { claim.UserId, claim.ProductHandle });
            entity.Property(claim => claim.UserId).HasMaxLength(450);
            entity.Property(claim => claim.ProductHandle).HasMaxLength(255);
            entity.Property(claim => claim.Reference).HasMaxLength(64).IsRequired();
            entity.HasIndex(claim => claim.LastCheckedAtUtc);
            entity.HasOne<ApplicationUser>()
                .WithMany()
                .HasForeignKey(claim => claim.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
