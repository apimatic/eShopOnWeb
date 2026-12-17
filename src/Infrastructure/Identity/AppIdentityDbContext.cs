using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public AppIdentityDbContext(DbContextOptions<AppIdentityDbContext> options)
        : base(options)
    {
    }

    public DbSet<MaxioCustomerLink> MaxioCustomerLinks { get; set; } = null!;
    public DbSet<MaxioSubscriptionClaim> MaxioSubscriptionClaims { get; set; } = null!;

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);
        builder.Entity<MaxioCustomerLink>(entity =>
        {
            entity.HasKey(e => e.Reference);
            entity.Property(e => e.Reference).HasMaxLength(256);
            entity.Property(e => e.UserId).HasMaxLength(256).IsRequired();
            entity.HasIndex(e => e.UserId);
        });

        builder.Entity<MaxioSubscriptionClaim>(entity =>
        {
            entity.HasKey(e => e.UserId);
            entity.Property(e => e.UserId).HasMaxLength(256);
            entity.Property(e => e.Reference).HasMaxLength(256).IsRequired();
            entity.Property(e => e.ProductHandle).HasMaxLength(256).IsRequired();
            entity.Property(e => e.ProductName).HasMaxLength(512);
            entity.Property(e => e.SubscriptionState).HasMaxLength(64);
            entity.Property(e => e.IntervalUnit).HasMaxLength(64);
            entity.Property(e => e.Currency).HasMaxLength(16);
        });
    }
}
