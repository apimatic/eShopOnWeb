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
            entity.Property(link => link.State).HasConversion<string>().HasMaxLength(16);
        });

        builder.Entity<MaxioSubscriptionClaim>(entity =>
        {
            entity.ToTable("MaxioSubscriptionClaims");
            entity.HasKey(claim => new { claim.UserId, claim.ProductHandle });
            entity.Property(claim => claim.UserId).HasMaxLength(128);
            entity.Property(claim => claim.ProductHandle).HasMaxLength(255);
            entity.Property(claim => claim.Reference).HasMaxLength(64).IsRequired();
            entity.Property(claim => claim.State).HasConversion<string>().HasMaxLength(16);
            entity.Property(claim => claim.ProviderState).HasMaxLength(64);
            entity.Property(claim => claim.Currency).HasMaxLength(3);
            entity.HasIndex(claim => claim.Reference).IsUnique();
        });
    }
}
