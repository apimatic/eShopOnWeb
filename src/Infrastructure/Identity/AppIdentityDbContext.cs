using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public AppIdentityDbContext(DbContextOptions<AppIdentityDbContext> options)
        : base(options)
    {
    }

    public DbSet<MaxioCustomerLink> MaxioCustomerLinks => Set<MaxioCustomerLink>();

    public DbSet<MaxioSubscriptionClaim> MaxioSubscriptionClaims => Set<MaxioSubscriptionClaim>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);
        builder.Entity<MaxioCustomerLink>(entity =>
        {
            entity.HasKey(link => link.UserId);
            entity.HasIndex(link => link.Reference).IsUnique();
            entity.Property(link => link.UserId).HasMaxLength(450);
            entity.Property(link => link.Reference).HasMaxLength(255).IsRequired();
            entity.Property(link => link.State).HasMaxLength(32).IsRequired();
            entity.Property(link => link.Version).IsConcurrencyToken();
        });

        builder.Entity<MaxioSubscriptionClaim>(entity =>
        {
            entity.HasKey(claim => new { claim.UserId, claim.ProductHandle });
            entity.HasIndex(claim => claim.Reference).IsUnique();
            entity.Property(claim => claim.UserId).HasMaxLength(450);
            entity.Property(claim => claim.ProductHandle).HasMaxLength(255);
            entity.Property(claim => claim.Reference).HasMaxLength(255).IsRequired();
            entity.Property(claim => claim.State).HasMaxLength(32).IsRequired();
            entity.Property(claim => claim.Version).IsConcurrencyToken();
        });
    }
}
