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
            entity.HasKey(link => link.UserId);
            entity.Property(link => link.UserId).HasMaxLength(450);
            entity.Property(link => link.Reference).HasMaxLength(256).IsRequired();
            entity.Property(link => link.Revision).IsConcurrencyToken();
            entity.Property(link => link.State).HasMaxLength(16).IsRequired();
            entity.HasIndex(link => link.Reference).IsUnique();
            entity.HasOne<ApplicationUser>()
                .WithMany()
                .HasForeignKey(link => link.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<MaxioSubscriptionClaim>(entity =>
        {
            entity.HasKey(claim => claim.Reference);
            entity.Property(claim => claim.UserId).HasMaxLength(450);
            entity.Property(claim => claim.ProductHandle).HasMaxLength(255);
            entity.Property(claim => claim.Reference).HasMaxLength(256).IsRequired();
            entity.Property(claim => claim.Revision).IsConcurrencyToken();
            entity.Property(claim => claim.State).HasMaxLength(16).IsRequired();
            entity.HasIndex(claim => claim.UserId);
            entity.HasOne<ApplicationUser>()
                .WithMany()
                .HasForeignKey(claim => claim.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
