using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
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
            entity.Property(link => link.Reference).HasMaxLength(100).IsRequired();
            entity.Property(link => link.Version).IsConcurrencyToken();
        });

        builder.Entity<MaxioSubscriptionClaim>(entity =>
        {
            entity.HasKey(claim => claim.ClaimId);
            entity.Property(claim => claim.ClaimId).HasMaxLength(64);
            entity.Property(claim => claim.UserId).HasMaxLength(450).IsRequired();
            entity.Property(claim => claim.ProductHandle).HasMaxLength(255).IsRequired();
            entity.Property(claim => claim.Reference).HasMaxLength(100).IsRequired();
            entity.Property(claim => claim.Version).IsConcurrencyToken();
        });
    }
}
